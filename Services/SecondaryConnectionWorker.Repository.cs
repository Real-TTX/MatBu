using System.Diagnostics;
using System.Text;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.TimeMachine;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>
/// The commands around a repository. They may take a day and run beside the others, so the Secondary goes on polling: a folder can be browsed and a file restored
/// while a large source is being read.
/// </summary>
public sealed partial class SecondaryConnectionWorker
{
    private readonly Dictionary<string, (long CommandId, Task Work)> _background = [];

    /// <returns>False: a command of the other kinds, one at a time.</returns>
    private bool StartInBackground(HttpClient client, SecondaryCommandEnvelope command, CancellationToken stopping)
    {
        if (command.Kind is not (SecondaryCommandKind.CreateRepositorySnapshot or SecondaryCommandKind.RestoreRepositorySnapshot or SecondaryCommandKind.TriggerProxmoxBackup)) return false;
        foreach (var ended in _background.Where(item => item.Value.Work.IsCompleted).Select(item => item.Key).ToList()) _background.Remove(ended);

        var predecessor = Task.CompletedTask;
        if (_background.TryGetValue(command.TransferId, out var running))
        {
            // The line was down for so long that the Primary handed the command out again; it is still being worked on.
            if (running.CommandId == command.Id) return true;
            // After a restart the Primary starts the same run anew. Two of them would write the same version side by side.
            if (_commandCts.TryGetValue(running.CommandId, out var previous)) previous.Cancel();
            predecessor = running.Work;
        }
        _background[command.TransferId] = (command.Id, Task.Run(async () =>
        {
            try
            {
                if (await Task.WhenAny(predecessor, Task.Delay(CancelPatience, stopping)) == predecessor) await HandleAsync(client, command, stopping);
                else await CompleteAsync(client, command.Id, false, "", "Der vorige Lauf hängt noch in einem Zugriff auf die Quelle oder das Ziel fest. Sobald sie wieder antworten oder MatBu dort neu gestartet wurde, geht es weiter.", stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogWarning(ex, "Command {CommandId} could not be answered; the Primary hands it out again", command.Id); }
            // The next one has to wait for it as well.
            await predecessor;
        }, CancellationToken.None));
        return true;
    }

    private Task WaitForBackgroundAsync() => Task.WhenAll(_background.Values.Select(item => item.Work));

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
            (guest, stop) => SendProgressAsync(client, command.Id, new SecondaryCommandProgress(0, 0, 0, guest, Phase: JobPhase.Transferring), stop), cancellationToken);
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
        httpClientFactory.CreateClient(PrimaryRepositoryTransport.ClientName), _primaryEndpoint, _token!, sessionId, logger, cancellationToken);

    /// <summary>
    /// Tells the Primary every few seconds how far the work is. A line that is down does not end it: the repository session has patience of its own. Work that does
    /// not move at all for the stall window (a frozen mount) is given up. If it hangs in a call that nobody can end, the Primary gets its answer all the same; this
    /// method returns only when the work has ended, so that nothing is started beside it.
    /// </summary>
    private async Task<T> ReportWhileAsync<T>(HttpClient client, long commandId, Func<Action<SecondaryCommandProgress, long>, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var latest = (Value: new SecondaryCommandProgress(0, 0, 0, null, Phase: JobPhase.Preparing), Sent: 0L);
        var gate = new Lock();
        var running = Task.Run(() => work((value, sent) => { lock (gate) latest = (value, sent); }, stop.Token), CancellationToken.None);

        var before = latest;
        var (sentAt, movedAt) = (Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp());
        long? stalledAt = null;
        string Reason() => StallRules.Explain(MaxSilentBuildWindow, before.Value.Checkpoint);
        // Two seconds are enough for the live view; the Primary waits for a sign of life much longer than that.
        while (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)) != running && !cancellationToken.IsCancellationRequested)
        {
            (SecondaryCommandProgress Value, long Sent) now;
            lock (gate) now = latest;
            if (now != before) movedAt = Stopwatch.GetTimestamp();
            else if (stalledAt is null && Stopwatch.GetElapsedTime(movedAt) >= StallRules.PatienceFor(MaxSilentBuildWindow, now.Value.Checkpoint))
            {
                stalledAt = Stopwatch.GetTimestamp();
                stop.Cancel();
            }
            else if (stalledAt is { } since && Stopwatch.GetElapsedTime(since) >= CancelPatience)
            {
                try { await CompleteAsync(client, commandId, false, "", Reason(), cancellationToken); }
                catch (Exception ex) { logger.LogWarning(ex, "The end of command {CommandId} could not be reported; the Primary gives it up by itself", commandId); }
                break;
            }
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
        try { return await running; }
        catch (OperationCanceledException) when (stalledAt is not null && !cancellationToken.IsCancellationRequested) { throw new IOException(Reason()); }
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
