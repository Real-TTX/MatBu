using System.Net;
using System.Text;
using System.Text.Json;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Tests.Engine;
using MatBu.Tests.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests;

/// <summary>Commands that never get anywhere end: one the Secondary does not know, and one it takes again and again without a word.</summary>
public sealed class SecondaryCommandTests : IDisposable
{
    private const string Token = "secondary-test-token";
    private const string OtherToken = "token-of-another-site";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-commands-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("\"WriteDeduplicated\"")]
    [InlineData("4711")]
    public async Task A_command_of_a_newer_primary_is_answered_as_failed(string kind)
    {
        var primary = new NewerPrimary(kind);
        var variables = new Dictionary<string, string?> { ["MATBU_INSTANCE_ROLE"] = "Secondary", ["MATBU_PRIMARY_ENDPOINT"] = "http://primary.test", ["MATBU_INSTANCE_TOKEN"] = Token };
        using var secondary = MatBuHost.Create(_root, variables, primary);
        var worker = secondary.GetRequiredService<SecondaryConnectionWorker>();
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", "Secondary");
        try
        {
            await worker.StartAsync(CancellationToken.None);
            var completion = await primary.Completion.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.False(completion.Success);
            Assert.Contains("kennt den Befehl", completion.Error);
            Assert.Contains(kind.Trim('"'), completion.Error);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", null);
        }
    }

    [Fact]
    public void A_secondary_says_what_it_can_do_and_loses_that_when_an_older_version_takes_its_place()
    {
        using var primary = Primary(out var store, out var commands);

        commands.LeaseNext(Token, "0.9.1", MatBuCapabilities.All);
        var secondary = store.Query(data => data.Instances.Single(item => item.Id == 2));
        Assert.Equal("0.9.1", secondary.Version);
        MatBuCapabilities.Require(secondary, MatBuCapabilities.Repository);

        commands.LeaseNext(Token);
        secondary = store.Query(data => data.Instances.Single(item => item.Id == 2));
        Assert.False(MatBuCapabilities.Has(secondary, MatBuCapabilities.Repository));
        Assert.Contains("zu alt", Assert.Throws<RepositoryException>(() => MatBuCapabilities.Require(secondary, MatBuCapabilities.Repository)).Message);
    }

    [Fact]
    public void A_secondary_that_has_not_called_yet_is_not_called_too_old()
    {
        using var primary = Primary(out var store, out var commands);
        MatBuInstance Secondary() => store.Query(data => data.Instances.Single(item => item.Id == 2));
        string Refusal() => Assert.Throws<RepositoryException>(() => MatBuCapabilities.Require(Secondary(), MatBuCapabilities.ProxmoxReceiver)).Message;

        Assert.True(MatBuCapabilities.IsAwaited(Secondary()));
        Assert.Contains("noch nicht gemeldet", Refusal());
        Assert.DoesNotContain("zu alt", Refusal());

        // One that calls and says nothing about itself really is an old one.
        commands.LeaseNext(Token);
        Assert.False(MatBuCapabilities.IsAwaited(Secondary()));
        Assert.Contains("zu alt", Refusal());

        commands.LeaseNext(Token, "0.9.1", MatBuCapabilities.All);
        Assert.Null(MatBuCapabilities.FindObstacle(Secondary(), MatBuCapabilities.ProxmoxReceiver));
        Assert.False(MatBuCapabilities.IsAwaited(store.Query(data => data.Instances.Single(item => item.Role == InstanceRole.Primary))));
    }

    [Fact]
    public async Task A_test_that_no_secondary_fetched_is_no_contact()
    {
        using var primary = Primary(out var store, out _);
        store.Update(data => data.Instances.Single(item => item.Id == 2).ProtectedToken = "");
        var secondary = store.Query(data => data.Instances.Single(item => item.Id == 2));

        var result = await ActivatorUtilities.CreateInstance<SecondaryGatewayClient>(primary).TestObjectAsync(secondary, new BackupObject { Kind = ObjectKind.LocalFolder, Location = _root }, null, CancellationToken.None);

        Assert.False(result.Success);
        secondary = store.Query(data => data.Instances.Single(item => item.Id == 2));
        Assert.Equal((InstanceStatus.Offline, null), (secondary.Status, secondary.LastSeenDate));
        Assert.True(MatBuCapabilities.IsAwaited(secondary));
    }

    [Fact]
    public async Task Only_a_change_of_the_connection_is_written_to_the_log()
    {
        var line = new Line();
        var log = new CapturingLogger();
        var variables = new Dictionary<string, string?> { ["MATBU_INSTANCE_ROLE"] = "Secondary", ["MATBU_PRIMARY_ENDPOINT"] = "http://primary.test", ["MATBU_INSTANCE_TOKEN"] = Token };
        using var secondary = MatBuHost.Create(_root, variables, line);
        foreach (var (name, value) in variables) Environment.SetEnvironmentVariable(name, value);
        var worker = ActivatorUtilities.CreateInstance<SecondaryConnectionWorker>(secondary, new Logger<SecondaryConnectionWorker>(log));
        worker.PollPause = worker.RetryPause = TimeSpan.FromMilliseconds(5);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            foreach (var isUp in new[] { true, false, true })
            {
                line.IsUp = isUp;
                var from = line.Requests;
                for (var end = DateTime.UtcNow.AddSeconds(20); line.Requests < from + 5; await Task.Delay(5)) Assert.True(DateTime.UtcNow < end, "It does not ask any more.");
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            foreach (var name in variables.Keys) Environment.SetEnvironmentVariable(name, null);
        }

        var lines = log.Lines.Where(item => item.StartsWith("Information: Connected") || item.StartsWith("Warning:")).Select(item => item.Split(' ')[1]).ToList();
        Assert.Equal(["Connected", "No", "Connected"], lines);
    }

    [Fact]
    public void A_command_taken_five_times_without_a_report_has_failed()
    {
        using var primary = Primary(out var store, out var commands);
        var id = commands.Queue(2, SecondaryCommandKind.ObjectTest, "transfer", new { });

        for (var lease = 1; lease <= 5; lease++)
        {
            Assert.Equal(id, commands.LeaseNext(Token)?.Id);
            Assert.Null(commands.LeaseNext(Token));
            Silence(store, id);
        }

        Assert.Null(commands.LeaseNext(Token));
        var command = commands.Get(id)!;
        Assert.Equal("Failed", command.State);
        Assert.Contains("fünfmal", command.Error);
    }

    [Fact]
    public void A_report_starts_the_count_again()
    {
        using var primary = Primary(out var store, out var commands);
        var id = commands.Queue(2, SecondaryCommandKind.ObjectTest, "transfer", new { });

        for (var lease = 1; lease <= 12; lease++)
        {
            Assert.Equal(id, commands.LeaseNext(Token)?.Id);
            if (lease % 4 == 0) commands.UpdateProgress(Token, id, new SecondaryCommandProgress(1, 2, 0, null));
            Silence(store, id);
        }

        Assert.Equal("Running", commands.Get(id)!.State);
    }

    [Fact]
    public void What_another_secondary_says_about_a_command_changes_nothing()
    {
        using var primary = Primary(out var store, out var commands);
        store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 3, Name = "Standort C", Role = InstanceRole.Secondary, Enabled = true });
            store.SetInstanceToken(data, 3, OtherToken);
            data.TransferJobs.Add(new TransferJob { Id = 7, TransferId = "transfer", State = "Running" });
        });
        var id = commands.Queue(2, SecondaryCommandKind.CreateRepositorySnapshot, "transfer", new { });
        Assert.Null(commands.LeaseNext(OtherToken));
        Assert.Equal(id, commands.LeaseNext(Token)?.Id);

        Assert.False(commands.UpdateProgress(OtherToken, id, new SecondaryCommandProgress(100, 100, 0, "erfunden")));
        Assert.False(commands.Complete(OtherToken, id, true, "{}", ""));
        Assert.Equal(("Running", 0L, ""), (commands.Get(id)!.State, commands.Get(id)!.BytesTransferred, commands.Get(id)!.ResultJson));
        Assert.Equal(0, store.FindJob(7)!.BytesTransferred);

        Assert.True(commands.UpdateProgress(Token, id, new SecondaryCommandProgress(5, 10, 0, "a.txt")));
        Assert.True(commands.Complete(Token, id, true, "{}", ""));
        Assert.Equal(("Completed", 5L), (commands.Get(id)!.State, commands.Get(id)!.BytesTransferred));
    }

    private static void Silence(PersistentStore store, long id) => store.UpdateCommand(id, command => command.UpdateDate = DateTimeOffset.UtcNow.AddSeconds(-31));

    private ServiceProvider Primary(out PersistentStore store, out SecondaryCommandService commands)
    {
        var services = MatBuHost.Create(_root);
        var data = store = services.GetRequiredService<PersistentStore>();
        store.Update(current =>
        {
            current.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true });
            data.SetInstanceToken(current, 2, Token);
        });
        commands = services.GetRequiredService<SecondaryCommandService>();
        return services;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>A Primary without work that can be cut off.</summary>
    private sealed class Line : HttpMessageHandler
    {
        private int _requests;
        public volatile bool IsUp = true;
        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return IsUp ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)) : Task.FromException<HttpResponseMessage>(new HttpRequestException("No route to host"));
        }
    }

    /// <summary>Hands out one command until it is answered.</summary>
    private sealed class NewerPrimary(string kind) : HttpMessageHandler
    {
        public TaskCompletionSource<SecondaryCommandCompletion> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/secondary/poll")
                return Completion.Task.IsCompleted
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"id":5,"kind":{{kind}},"transferId":"t","payloadJson":"{}"}""", Encoding.UTF8, "application/json") };
            Assert.Equal("/api/secondary/commands/5/complete", request.RequestUri.AbsolutePath);
            Completion.TrySetResult(JsonSerializer.Deserialize<SecondaryCommandCompletion>(await request.Content!.ReadAsStringAsync(cancellationToken), new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
