using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Engine;

/// <summary>The worker of a Secondary whose Primary is played by the test: it hands out what the test gives it and writes down what the Secondary says.</summary>
internal sealed class LoneSecondary : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly Dictionary<string, string?> _variables = new() { ["MATBU_INSTANCE_ROLE"] = "Secondary", ["MATBU_PRIMARY_ENDPOINT"] = "http://primary.test", ["MATBU_INSTANCE_TOKEN"] = "secondary-test-token" };

    public LoneSecondary(Action<SecondaryConnectionWorker>? prepare = null)
    {
        _services = MatBuHost.Create(Path.Combine(Root, "data"), _variables, Primary, new TransferSettings { SecondaryHeartbeatSeconds = 2 });
        foreach (var (name, value) in _variables) Environment.SetEnvironmentVariable(name, value);
        Worker = ActivatorUtilities.CreateInstance<SecondaryConnectionWorker>(_services, new Logger<SecondaryConnectionWorker>(Log));
        Worker.PollPause = Worker.RetryPause = TimeSpan.FromMilliseconds(5);
        prepare?.Invoke(Worker);
        Worker.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "matbu-lone-" + Guid.NewGuid().ToString("N"));
    public PlayedPrimary Primary { get; } = new();
    public CapturingLogger Log { get; } = new();
    public SecondaryConnectionWorker Worker { get; }

    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); !condition(); await Task.Delay(10)) Assert.True(DateTime.UtcNow < end, what);
    }

    public async ValueTask DisposeAsync()
    {
        try { await Worker.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token); }
        finally
        {
            foreach (var name in _variables.Keys) Environment.SetEnvironmentVariable(name, null);
            await _services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }
}

internal sealed class PlayedPrimary : HttpMessageHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly ConcurrentQueue<SecondaryCommandEnvelope> _commands = [];
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SecondaryCommandCompletion>> _completions = [];
    private long _id;
    private int _polls;

    public int Polls => Volatile.Read(ref _polls);
    public ConcurrentQueue<(long Id, SecondaryCommandProgress Progress)> Reports { get; } = [];
    /// <summary>Answers a request instead of this Primary; null = as usual.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>> Instead { get; set; } = (_, _) => Task.FromResult<HttpResponseMessage?>(null);
    /// <summary>What the Secondary is told when it reports progress of a command; null = go on.</summary>
    public Func<long, object?> Stop { get; set; } = _ => null;

    public long Give(SecondaryCommandKind kind, object payload, string? transferId = null)
    {
        var command = new SecondaryCommandEnvelope(Interlocked.Increment(ref _id), kind, transferId ?? Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(payload));
        Give(command);
        return command.Id;
    }

    public void Give(SecondaryCommandEnvelope command) => _commands.Enqueue(command);

    public Task<SecondaryCommandCompletion> CompletionOf(long id) => Completed(id).Task.WaitAsync(TimeSpan.FromSeconds(60));
    public bool IsCompleted(long id) => Completed(id).Task.IsCompleted;
    private TaskCompletionSource<SecondaryCommandCompletion> Completed(long id) => _completions.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (await Instead(request, cancellationToken) is { } other) return other;
        var path = request.RequestUri!.AbsolutePath.Split('/');
        if (path[^1] == "poll")
        {
            Interlocked.Increment(ref _polls);
            return _commands.TryDequeue(out var command) ? Answer(HttpStatusCode.OK, command) : new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (path[^1] is not ("progress" or "complete")) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var id = long.Parse(path[^2]);
        if (path[^1] == "complete") Completed(id).TrySetResult((await request.Content!.ReadFromJsonAsync<SecondaryCommandCompletion>(Json, cancellationToken))!);
        else
        {
            Reports.Enqueue((id, (await request.Content!.ReadFromJsonAsync<SecondaryCommandProgress>(Json, cancellationToken))!));
            if (Stop(id) is { } reason) return Answer(HttpStatusCode.Conflict, reason);
        }
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    public static HttpResponseMessage Answer(HttpStatusCode code, object body) => new(code) { Content = JsonContent.Create(body, options: Json) };
}
