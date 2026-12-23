using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MatBu.Models;
using MatBu.Services;
using MatPlatform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Engine;

/// <summary>What is reported, and when: one message for each failure that is final, and one when a site is away for long.</summary>
public sealed class NotificationDispatcherTests : IDisposable
{
    private readonly BackupRig _rig = new(BackupMethod.Deduplicated);
    private readonly Webhook _webhook = new();
    private readonly NotificationDispatcher _dispatcher;

    public NotificationDispatcherTests()
    {
        var settings = ActivatorUtilities.CreateInstance<NotificationSettingsStore>(_rig.Get<IServiceProvider>());
        settings.Save(new NotificationSettings { WebhookEnabled = true, WebhookUrl = "http://hook.test/", NotifyOnSuccess = true, NotifyOnFailure = true });
        _dispatcher = new NotificationDispatcher(_rig.Store, settings, new NotificationService(_webhook, new MailServer(new MatSmtpSettings())), _rig.Get<SecondaryCommandService>(), NullLogger<NotificationDispatcher>.Instance);
        _rig.Write("a.txt", "eins"u8.ToArray());
    }

    private async Task<string[]> DispatchAsync()
    {
        _webhook.Sent.Clear();
        await _dispatcher.DispatchAsync(CancellationToken.None);
        return [.. _webhook.Sent];
    }

    private async Task FailAsync()
    {
        // The target folder is a file.
        if (Directory.Exists(_rig.Target.Location)) Directory.Delete(_rig.Target.Location, recursive: true);
        await File.WriteAllTextAsync(_rig.Target.Location, "");
        Assert.Equal("Fehler", (await _rig.RunAsync()).State);
        File.Delete(_rig.Target.Location);
    }

    [Fact]
    public async Task A_failure_is_reported_when_no_attempt_is_left_and_again_when_a_later_start_fails_too()
    {
        _rig.Store.UpdateTask(_rig.Task.Id, task => task.MaxRetryAttempts = 2);

        await FailAsync();
        Assert.Equal(BackupScheduler.RetryWaitingState, _rig.Store.Read().Tasks.Single().State);
        Assert.Empty(await DispatchAsync());

        await FailAsync();
        Assert.Equal("Fehler", _rig.Store.Read().Tasks.Single().State);
        Assert.Equal(["JobFailed"], await DispatchAsync());
        Assert.Empty(await DispatchAsync());

        // The next day it goes on with the same run, with all its attempts.
        _rig.Store.UpdateTask(_rig.Task.Id, task => task.State = "Geplant");
        await FailAsync();
        Assert.Empty(await DispatchAsync());
        await FailAsync();
        Assert.Equal(["JobFailed"], await DispatchAsync());
        Assert.Single(_rig.Store.Read().TransferJobs);

        await FailAsync();
        Assert.Empty(await DispatchAsync());
        Directory.CreateDirectory(_rig.Target.Location);
        await _rig.RunSuccessfullyAsync();
        Assert.Equal(["JobSucceeded"], await DispatchAsync());
        Assert.Empty(await DispatchAsync());
    }

    /// <summary>Run 5 waits for a site that is out of contact.</summary>
    private async Task LetWaitAsync(int minutes)
    {
        var away = DateTimeOffset.UtcNow.AddMinutes(-minutes);
        _rig.Store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true, LastSeenDate = away });
            _rig.Store.SetInstanceToken(data, 2, "secondary-test-token");
            data.TransferJobs.Add(new TransferJob { Id = 5, TaskId = 3, State = "Queued", Phase = JobPhase.WaitingFor("Standort B"), SourceInstanceId = 2, TargetInstanceId = 1, UpdateDate = away });
        });
        _rig.Get<SecondaryCommandService>().AwayAfter = TimeSpan.Zero;
        // Notifications have been on for longer than that.
        var path = Directory.EnumerateFiles(_rig.DataPath, "notifications.json", SearchOption.AllDirectories).Single();
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        settings["activationDate"] = DateTimeOffset.UtcNow.AddDays(-1);
        await File.WriteAllTextAsync(path, settings.ToJsonString());
    }

    [Fact]
    public async Task A_site_that_is_away_for_an_hour_is_reported_once_each_time()
    {
        await LetWaitAsync(minutes: 50);

        Assert.Empty(await DispatchAsync());
        _rig.Store.UpdateJob(5, job => job.UpdateDate = DateTimeOffset.UtcNow.AddMinutes(-61));
        Assert.Equal(["JobWaiting"], await DispatchAsync());
        Assert.Contains("Standort B ist seit", _webhook.LastError);
        Assert.Contains("nicht erreichbar", _webhook.LastError);
        Assert.Contains("geht von selbst weiter", _webhook.LastError);
        Assert.Equal("Queued", _rig.Store.FindJob(5)!.State);
        Assert.Empty(await DispatchAsync());

        // It was back in between, and is away again since then.
        _rig.Store.Update(data => data.NotificationDeliveries.Single().CreateDate = DateTimeOffset.UtcNow.AddHours(-5));
        Assert.Equal(["JobWaiting"], await DispatchAsync());
        Assert.Empty(await DispatchAsync());
    }

    /// <summary>When the line of the Primary itself was down, no message got out either. The run may have to wait for its turn after that.</summary>
    [Fact]
    public async Task What_could_not_be_reported_in_time_is_not_reported_when_the_site_is_back()
    {
        await LetWaitAsync(minutes: 61);
        _webhook.Answer = HttpStatusCode.BadGateway;
        Assert.Equal(["JobWaiting"], await DispatchAsync());
        _rig.Store.Update(data => data.NotificationDeliveries.Single().NextAttemptDate = DateTimeOffset.UtcNow);

        var commands = _rig.Get<SecondaryCommandService>();
        commands.AwayAfter = TimeSpan.FromMinutes(1);
        commands.LeaseNext("secondary-test-token");

        Assert.Empty(await DispatchAsync());
        Assert.Empty(_rig.Store.Read().NotificationDeliveries);
    }

    public void Dispose() => _rig.Dispose();

    private sealed class Webhook : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Sent { get; } = [];
        public string LastError { get; private set; } = "";
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
            Sent.Add(body.GetProperty("eventType").GetString()!);
            LastError = body.GetProperty("job").GetProperty("error").GetString()!;
            return new HttpResponseMessage(Answer);
        }
    }
}
