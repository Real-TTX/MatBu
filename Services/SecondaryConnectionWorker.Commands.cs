using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>
/// Which commands run beside each other. None of them keeps the Secondary from asking for the next one: a folder can be browsed and a file restored while a large
/// source is being read. The older methods share their caches, so they run one at a time, in their order.
/// </summary>
public sealed partial class SecondaryConnectionWorker
{
    private const string CancelledByUser = "Vom Benutzer abgebrochen";
    private const string StillHanging = "Der vorige Lauf hängt noch in einem Zugriff auf die Quelle oder das Ziel fest. Sobald sie wieder antworten oder MatBu dort neu gestartet wurde, geht es weiter.";
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(2);

    // All that have begun and have not really ended, also those that hang and were left behind.
    private readonly ConcurrentDictionary<long, RunningCommand> _commands = new();
    private readonly Dictionary<string, Task> _lanes = [];
    // When the Primary last did not answer. Then nothing moves, which says nothing about the source or the target.
    private long _unreachableAt;

    private void Start(HttpClient client, SecondaryCommandEnvelope envelope, CancellationToken stopping)
    {
        // The line was down for so long that the Primary handed the command out again; it is still being worked on.
        if (_commands.ContainsKey(envelope.Id)) return;
        var isRepositoryWork = envelope.Kind is SecondaryCommandKind.CreateRepositorySnapshot or SecondaryCommandKind.RestoreRepositorySnapshot or SecondaryCommandKind.TriggerProxmoxBackup;
        var lane = envelope.Kind switch
        {
            _ when isRepositoryWork => null,
            SecondaryCommandKind.ObjectTest or SecondaryCommandKind.BrowseSource => null,
            SecondaryCommandKind.ConfigureProxmoxReceiver or SecondaryCommandKind.ConfigureTimeMachine => envelope.Kind.ToString(),
            _ => "Older methods"
        };

        var earlier = _commands.Values.Where(item => item.Envelope.TransferId == envelope.TransferId && envelope.TransferId.Length > 0).ToList();
        // After a restart the Primary starts the same run anew. Two of them would write the same version side by side.
        if (isRepositoryWork) foreach (var item in earlier) item.Stop("Ein neuer Auftrag hat diesen ersetzt.");

        var command = _commands[envelope.Id] = new RunningCommand(envelope, stopping);
        var turn = lane is null ? Task.CompletedTask : _lanes.GetValueOrDefault(lane, Task.CompletedTask);
        command.Work = Task.Run(() => HandleAsync(client, command, turn, Task.WhenAll(earlier.Select(item => item.Work)), stopping), CancellationToken.None);
        var watch = Task.Run(() => WatchAsync(client, command, stopping), CancellationToken.None);
        if (lane is not null) _lanes[lane] = watch;
    }

    private async Task WaitForTurnAsync(HttpClient client, long commandId, Task turn, Task earlier, CancellationToken cancellationToken)
    {
        while (await Task.WhenAny(turn, Task.Delay(HeartbeatInterval, cancellationToken)) != turn)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProgressAsync(client, commandId, 0, 0, 0, cancellationToken, phase: JobPhase.Queued);
        }
        // Work of the same transfer that was left behind may still write the same files.
        if (await Task.WhenAny(earlier, Task.Delay(CancelPatience, cancellationToken)) == earlier) return;
        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException(StillHanging);
    }

    /// <summary>
    /// Ends a command that does not move any more, and returns when the next one may have its turn. A frozen mount can hold a call that nobody can end: then the
    /// Primary gets its answer all the same, and the work is left behind.
    /// </summary>
    private async Task WatchAsync(HttpClient client, RunningCommand command, CancellationToken stopping)
    {
        long? stoppedAt = null;
        while (await Task.WhenAny(command.Work, Task.Delay(WatchInterval, CancellationToken.None)) != command.Work && !stopping.IsCancellationRequested)
        {
            if (command.StopReason is null)
            {
                if (command.SilentSince(Interlocked.Read(ref _unreachableAt)) >= StallRules.PatienceFor(MaxSilentBuildWindow, command.Current)) command.Stop(StallRules.Explain(MaxSilentBuildWindow, command.Current));
                continue;
            }
            stoppedAt ??= Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(stoppedAt.Value) < CancelPatience) continue;
            logger.LogWarning("Command {CommandId} was stopped and has not ended since; it is left behind: {Reason}", command.Envelope.Id, command.StopReason);
            try { await CompleteAsync(client, command.Envelope.Id, false, "", command.StopReason, stopping); }
            catch (Exception ex) { logger.LogWarning(ex, "The end of command {CommandId} could not be reported; the Primary gives it up by itself", command.Envelope.Id); }
            return;
        }
    }

    private Task WaitForCommandsAsync() => Task.WhenAll(_commands.Values.Select(item => item.Work));

    /// <summary>The Primary does not want this command any more, and says why. One of an earlier version does not say who ended it.</summary>
    private async Task StopAsync(long commandId, HttpResponseMessage answer, CancellationToken cancellationToken)
    {
        SecondaryCommandStop? stop = null;
        try { stop = await answer.Content.ReadFromJsonAsync<SecondaryCommandStop>(JsonOptions, cancellationToken); }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException) { logger.LogDebug(ex, "The Primary did not say why command {CommandId} ended", commandId); }
        if (_commands.TryGetValue(commandId, out var command)) command.Stop(stop is { ByUser: true } ? CancelledByUser : $"Von der Primary beendet: {stop?.Message}");
    }

    /// <summary>A command this Secondary works on.</summary>
    private sealed class RunningCommand(SecondaryCommandEnvelope envelope, CancellationToken stopping) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        private long _movedAt = Stopwatch.GetTimestamp();
        private string? _stopReason;

        public SecondaryCommandEnvelope Envelope => envelope;
        public CancellationToken Token => _stop.Token;
        public Task Work { get; set; } = Task.CompletedTask;
        /// <summary>Why it is to end; null as long as it is not.</summary>
        public string? StopReason => Volatile.Read(ref _stopReason);
        /// <summary>The path it is at, as <see cref="StallRules"/> understands it.</summary>
        public string? Current { get; private set; }

        public void Moved(string? current = null)
        {
            Current = current;
            Interlocked.Exchange(ref _movedAt, Stopwatch.GetTimestamp());
        }

        /// <param name="excusedUntil">Up to then nothing could move.</param>
        public TimeSpan SilentSince(long excusedUntil) => Stopwatch.GetElapsedTime(Math.Max(Interlocked.Read(ref _movedAt), excusedUntil));

        public void Stop(string reason)
        {
            if (Interlocked.CompareExchange(ref _stopReason, reason, null) is not null) return;
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { /* it has just ended by itself */ }
        }

        public void Dispose() => _stop.Dispose();
    }
}
