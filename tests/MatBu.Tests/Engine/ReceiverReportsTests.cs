using System.Collections.Concurrent;
using System.Net;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Engine;

/// <summary>How the reports of a Secondary about its Proxmox backups get to the Primary, whatever the line does.</summary>
public sealed class ReceiverReportsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("matbu-reports-").FullName;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _warnings = [];
    private readonly ConcurrentQueue<string> _delivered = new();
    private Task _running = Task.CompletedTask;

    private static ReceiverReport Report(string guest, TimeSpan age, bool isFailure = true) => new()
    {
        Datastore = "pve", Guest = guest, Error = isFailure ? "Die Verbindung brach ab." : "", Date = DateTimeOffset.UtcNow - age,
        Snapshot = isFailure ? null : new SnapshotInfo { Id = Guid.NewGuid().ToString("N"), Group = $"pve/pve/{guest}" }
    };

    /// <param name="answer">What the Primary answers to the report about a guest.</param>
    private ReceiverReports Create(Func<string, Task<HttpStatusCode>> answer)
    {
        var (role, endpoint) = (Environment.GetEnvironmentVariable("MATBU_INSTANCE_ROLE"), Environment.GetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT"));
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", "Secondary");
        Environment.SetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT", "https://primary.test");
        try { return new ReceiverReports(null!, new Primary(answer, _delivered), _root, new WarningLog(_warnings)) { FirstPause = TimeSpan.FromMilliseconds(20) }; }
        finally
        {
            Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", role);
            Environment.SetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT", endpoint);
        }
    }

    private static async Task UntilAsync(Func<bool> isTrue)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); !isTrue(); await Task.Delay(10)) Assert.True(DateTime.UtcNow < end, "It does not happen.");
    }

    [Fact]
    public async Task A_damaged_report_is_removed_and_the_others_are_delivered()
    {
        var reports = Create(_ => Task.FromResult(HttpStatusCode.NoContent));
        reports.Add(Report("vm/100", TimeSpan.FromHours(1)));
        // What a power failure can leave behind.
        File.WriteAllBytes(Path.Combine(reports.Folder, "0.json"), []);
        File.WriteAllBytes(Path.Combine(reports.Folder, "1.json"), new byte[300]);
        File.WriteAllText(Path.Combine(reports.Folder, "2.json"), "null");

        _running = Create(_ => Task.FromResult(HttpStatusCode.NoContent)).RunAsync(_stop.Token);

        await UntilAsync(() => Directory.GetFiles(reports.Folder).Length == 0);
        Assert.Equal(["vm/100"], _delivered);
        Assert.Equal(3, _warnings.Count);
    }

    [Fact]
    public async Task A_failure_is_still_told_when_the_Primary_was_away_for_days()
    {
        var goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isAway = true;
        var reports = Create(async _ =>
        {
            if (!isAway) await goesOn.Task;
            (var wasAway, isAway) = (isAway, false);
            return wasAway ? throw new HttpRequestException("no route") : HttpStatusCode.NoContent;
        });
        foreach (var report in new[] { Report("vm/100", TimeSpan.FromDays(31)), Report("vm/101", TimeSpan.FromDays(29)), Report("vm/102", TimeSpan.FromHours(25), isFailure: false), Report("vm/103", TimeSpan.FromHours(25)) }) reports.Add(report);

        _running = reports.RunAsync(_stop.Token);

        // The versions are in the repository, where the Primary finds them; and at some time it is enough.
        await UntilAsync(() => Directory.GetFiles(reports.Folder).Length <= 2);
        await Task.Delay(100);
        Assert.Equal(["vm/101", "vm/103"], Directory.GetFiles(reports.Folder).Select(file => RepositoryJson.FromBytes<ReceiverReport>(File.ReadAllBytes(file)).Guest).Order());
        goesOn.SetResult();
        await UntilAsync(() => Directory.GetFiles(reports.Folder).Length == 0);
        Assert.Equal(["vm/101", "vm/103"], _delivered);
    }

    [Fact]
    public async Task What_the_Primary_cannot_take_yet_is_brought_again_and_holds_up_nobody()
    {
        var isJobRunning = true;
        var reports = Create(guest => Task.FromResult(guest switch
        {
            "vm/100" when isJobRunning => HttpStatusCode.ServiceUnavailable,
            "vm/101" when isJobRunning => HttpStatusCode.InternalServerError,
            _ => HttpStatusCode.NoContent
        }));
        foreach (var guest in new[] { "vm/100", "vm/101", "vm/102" }) reports.Add(Report(guest, TimeSpan.FromMinutes(1)));

        _running = reports.RunAsync(_stop.Token);

        await UntilAsync(() => _delivered.Contains("vm/102"));
        await UntilAsync(() => Directory.GetFiles(reports.Folder).Length <= 2);
        await Task.Delay(100);
        Assert.Equal(2, Directory.GetFiles(reports.Folder).Length);
        // The job has ended.
        isJobRunning = false;
        await UntilAsync(() => Directory.GetFiles(reports.Folder).Length == 0);
        Assert.Equal(["vm/100", "vm/101", "vm/102"], _delivered.Order());
    }

    public void Dispose()
    {
        _stop.Cancel();
        _running.Wait(TimeSpan.FromSeconds(10));
        _stop.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Primary(Func<string, Task<HttpStatusCode>> answer, ConcurrentQueue<string> delivered) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var report = RepositoryJson.FromBytes<ReceiverReport>(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var code = await answer(report.Guest).WaitAsync(cancellationToken);
            if (code == HttpStatusCode.NoContent) delivered.Enqueue(report.Guest);
            return new HttpResponseMessage(code);
        }
    }

    private sealed class WarningLog(List<string> warnings) : ILogger<ReceiverReports>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) lock (warnings) warnings.Add(formatter(state, exception));
        }
    }
}
