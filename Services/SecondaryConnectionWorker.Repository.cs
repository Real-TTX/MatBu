using System.Diagnostics;
using System.Text;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.TimeMachine;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>The commands around a repository. They may take a day.</summary>
public sealed partial class SecondaryConnectionWorker
{
    private async Task<string> CreateSnapshotAsync(HttpClient client, SecondaryCommandEnvelope command, CancellationToken cancellationToken)
    {
        var order = RepositoryJson.FromBytes<SnapshotOrder>(Encoding.UTF8.GetBytes(command.PayloadJson));
        var result = await ReportWhileAsync(client, command.Id, async (report, stop) =>
        {
            var progress = new LatestProgress(value => report(new SecondaryCommandProgress(value.Bytes, value.TotalBytes, 0, value.Current, value.ReadBytes, value.StoredBytes, Phase: JobPhase.Transferring), value.SentBytes));
            if (order.Target is not null) return await snapshots.RunLocalAsync(order, progress, stop);
            var session = await OpenSessionAsync(order.SessionId, stop);
            return await snapshots.RunAsync(order, session, progress, stop);
        }, cancellationToken);
        return Encoding.UTF8.GetString(RepositoryJson.ToBytes(result));
    }

    private async Task<string> RestoreSnapshotAsync(HttpClient client, SecondaryCommandEnvelope command, CancellationToken cancellationToken)
    {
        var order = RepositoryJson.FromBytes<RestoreOrder>(Encoding.UTF8.GetBytes(command.PayloadJson));
        var result = await ReportWhileAsync(client, command.Id, async (report, stop) =>
        {
            var progress = new LatestRestoreProgress(value => report(new SecondaryCommandProgress(value.Bytes, value.TotalBytes, 0, value.Current, value.Bytes, value.Bytes, Phase: JobPhase.Writing), value.Bytes));
            if (order.Repository is not null) return await restores.RunLocalAsync(order, progress, stop);
            var session = await OpenSessionAsync(order.SessionId, stop);
            return await restores.RunAsync(order, session, progress, stop);
        }, cancellationToken);
        return Encoding.UTF8.GetString(RepositoryJson.ToBytes(result));
    }

    /// <summary>Proxmox does the work, so all there is to report is which guest it is at.</summary>
    private async Task<string> TriggerProxmoxAsync(HttpClient client, SecondaryCommandEnvelope command, CancellationToken cancellationToken)
    {
        var request = RepositoryJson.FromBytes<ProxmoxTriggerRequest>(Encoding.UTF8.GetBytes(command.PayloadJson));
        var result = await proxmox.BackUpToReceiverAsync(request,
            (guest, stop) =>
            {
                MarkMoved(command.Id);
                return SendProgressAsync(client, command.Id, new SecondaryCommandProgress(0, 0, 0, guest, Phase: JobPhase.Transferring), stop);
            }, cancellationToken);
        return Encoding.UTF8.GetString(RepositoryJson.ToBytes(result));
    }

    private async Task<string> ConfigureReceiverAsync(SecondaryCommandEnvelope command, CancellationToken cancellationToken) => Encoding.UTF8.GetString(RepositoryJson.ToBytes(
        await receiver.ApplyAsync(RepositoryJson.FromBytes<ReceiverSettings>(Encoding.UTF8.GetBytes(command.PayloadJson)), cancellationToken)));

    private async Task<string> ConfigureTimeMachineAsync(SecondaryCommandEnvelope command, CancellationToken cancellationToken) => Encoding.UTF8.GetString(RepositoryJson.ToBytes(
        await timeMachine.ApplyAsync(RepositoryJson.FromBytes<TimeMachineSettings>(Encoding.UTF8.GetBytes(command.PayloadJson)), cancellationToken)));

    /// <summary>
    /// The session belongs to the Primary, which closes it when the command is done. Closing it here would end it as well when this MatBu is only restarted, and the
    /// command it gets again afterwards could not go on with it.
    /// </summary>
    private Task<IRepositorySession> OpenSessionAsync(string sessionId, CancellationToken cancellationToken) => PrimaryRepositoryTransport.OpenAsync(
        httpClientFactory.CreateClient(PrimaryRepositoryTransport.ClientName), _primaryEndpoint, _token!, sessionId, logger, cancellationToken,
        new RepositoryConnectionOptions { Puts = sendLimit.Puts });

    /// <summary>
    /// Tells the Primary every few seconds how far the work is. A line that is down does not end it: the repository session has patience of its own. Returns only when
    /// the work has ended, so that nothing is started beside it.
    /// </summary>
    private async Task<T> ReportWhileAsync<T>(HttpClient client, long commandId, Func<Action<SecondaryCommandProgress, long>, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var latest = (Value: new SecondaryCommandProgress(0, 0, 0, null, Phase: JobPhase.Preparing), Sent: 0L);
        var gate = new Lock();
        var running = Task.Run(() => work((value, sent) =>
        {
            lock (gate)
            {
                if (latest == (value, sent)) return;
                latest = (value, sent);
            }
            if (_commands.TryGetValue(commandId, out var command)) command.Moved(value.Checkpoint);
        }, cancellationToken), CancellationToken.None);

        var before = latest;
        var sentAt = Stopwatch.GetTimestamp();
        // Two seconds are enough for the live view; the Primary waits for a sign of life much longer than that.
        while (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)) != running && !cancellationToken.IsCancellationRequested)
        {
            (SecondaryCommandProgress Value, long Sent) now;
            lock (gate) now = latest;
            var seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(sentAt).TotalSeconds);
            var sendSpeed = (long)(Math.Max(0, now.Sent - before.Sent) / seconds);
            var value = now.Value with
            {
                // What is compared decides how long it still takes, not what is sent.
                SpeedBytesPerSecond = (long)(Math.Max(0, now.Value.BytesTransferred - before.Value.BytesTransferred) / seconds),
                WriteSpeedBytesPerSecond = sendSpeed,
                ReadSpeedBytesPerSecond = (long)(Math.Max(0, now.Value.BytesRead - before.Value.BytesRead) / seconds)
            };
            (before, sentAt) = (now, Stopwatch.GetTimestamp());
            try { await SendProgressAsync(client, commandId, value, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
        return await running;
    }

    private sealed class LatestProgress(Action<SnapshotProgress> show) : IProgress<SnapshotProgress>
    {
        public void Report(SnapshotProgress value) => show(value);
    }

    private sealed class LatestRestoreProgress(Action<RestoreProgress> show) : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress value) => show(value);
    }
}

/// <summary>Lets the Primary work on repositories that only this Secondary can reach, over connections the Secondary itself opens.</summary>
public sealed class SecondaryRepositoryWorker(RepositoryHost host, IHttpClientFactory httpClientFactory, ILogger<SecondaryRepositoryWorker> logger) : BackgroundService
{
    private readonly string _primaryEndpoint = (Environment.GetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT") ?? "").TrimEnd('/');
    private readonly string _token = Environment.GetEnvironmentVariable("MATBU_INSTANCE_TOKEN") ?? "";

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Without an address SecondaryConnectionWorker has said already what is missing.
        if (!MatBuRole.IsSecondary || _primaryEndpoint.Length == 0 || _token.Length == 0) return Task.CompletedTask;
        var client = new RepositoryHostClient(httpClientFactory.CreateClient(PrimaryRepositoryTransport.ClientName), _primaryEndpoint, _token, logger);
        return client.RunAsync((order, request, cancellationToken) => RepositoryAccess.OpenLocalAsync(host, request, order, cancellationToken), stoppingToken);
    }
}
