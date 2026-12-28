using System.Collections.Concurrent;
using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services;

public sealed record SecondaryCommandEnvelope(long Id, SecondaryCommandKind Kind, string TransferId, string PayloadJson);
public sealed record SecondaryCommandProgress(
    long BytesTransferred,
    long TotalBytes,
    long SpeedBytesPerSecond,
    string? Checkpoint,
    long BytesRead = 0,
    long BytesWritten = 0,
    long ReadSpeedBytesPerSecond = 0,
    long WriteSpeedBytesPerSecond = 0,
    string? Phase = null,
    long EstimatedSourceBytes = 0,
    long EstimatedStoredBytes = 0);
/// <summary>Why a command has to stop, for the log of the Secondary.</summary>
public sealed record SecondaryCommandStop(string Message, bool ByUser);

public sealed class SecondaryCommandService(PersistentStore store, TransferSettingsStore? transferSettings = null)
{
    private const int MaxSilentLeases = 5;
    // How often a command was handed out since its last report. Only in memory: after a restart of the Primary the jobs queue their commands anew.
    private readonly ConcurrentDictionary<long, int> _silentLeases = new();
    // To the second, while the database gets it only every few. After a restart every Secondary has a moment to call again.
    private readonly ConcurrentDictionary<long, DateTimeOffset> _contacts = new();
    /// <summary>When data of a transfer last passed between here and a site. A Secondary does not report everything it fetches, and over a slow line that may take minutes.</summary>
    private readonly ConcurrentDictionary<(long InstanceId, string TransferId), DateTimeOffset> _moved = new();
    private DateTimeOffset _started = DateTimeOffset.UtcNow;

    /// <summary>A Secondary asks for work every second; one that was not heard of for so long is out of contact. Tests shorten it.</summary>
    internal TimeSpan AwayAfter { get; set; } = TimeSpan.FromSeconds(45);
    /// <summary>How long a command goes on without its Secondary, which is as long as that one tries to reach the Primary. Tests shorten it.</summary>
    internal TimeSpan Patience { get; set; } = new RepositoryConnectionOptions().Patience;

    public long Queue(long instanceId, SecondaryCommandKind kind, string transferId, object payload)
    {
        // After a restart of the Primary the Secondary may still work on the command of the interrupted run. It would keep the new one waiting
        // until that times out; ended here, it stops at its next progress report and the new command continues at the checkpoint.
        foreach (var previous in store.OpenCommands().Where(x => x.Kind == kind && x.TransferId == transferId))
            store.UpdateCommand(previous.Id, command =>
            {
                if (command.State is not ("Queued" or "Running")) return;
                command.State = "Cancelled";
                command.CancelRequested = true;
                command.UpdateDate = DateTimeOffset.UtcNow;
            });
        foreach (var (transfer, at) in _moved)
            if (DateTimeOffset.UtcNow - at > TimeSpan.FromHours(1)) _moved.TryRemove(transfer, out _);

        var protectedPayload = store.ProtectSecondaryCommandPayload(JsonSerializer.Serialize(payload));
        return store.Add(id =>
        {
            var now = DateTimeOffset.UtcNow;
            return new SecondaryCommand
            {
                Id = id,
                InstanceId = instanceId,
                Kind = kind,
                TransferId = transferId,
                PayloadJson = protectedPayload,
                State = "Queued",
                CreateDate = now,
                UpdateDate = now
            };
        });
    }

    public MatBuInstance? FindInstance(string token) => store.FindSecondary(token);

    /// <param name="version">What the Secondary says about itself; both are empty for one that is older than this information.</param>
    public SecondaryCommandEnvelope? LeaseNext(string token, string version = "", string capabilities = "")
    {
        var instance = FindInstance(token);
        if (instance is null) return null;

        var now = _contacts[instance.Id] = DateTimeOffset.UtcNow;
        (version, capabilities) = (Shorten(version, 64), Shorten(capabilities, 512));
        if (instance.LastSeenDate is null || now - instance.LastSeenDate.Value >= TimeSpan.FromSeconds(15) || instance.Version != version || instance.Capabilities != capabilities)
            store.UpdateInstance(instance.Id, current =>
            {
                MarkContact(current, now);
                (current.Version, current.Capabilities) = (version, capabilities);
            });

        var staleBefore = now.AddSeconds(-30);
        foreach (var open in store.OpenCommands().OrderBy(x => x.Id))
        {
            // The Secondary that ran it stopped reporting. A command that is to be cancelled is not brought back this way.
            if (open.State == "Running" && LastSign(open) < staleBefore && !open.CancelRequested)
            {
                store.UpdateCommand(open.Id, command =>
                {
                    if (command.State != "Running" || command.CancelRequested || command.UpdateDate >= staleBefore) return;
                    // Each time it is handed out it looks alive again, so no timeout would ever end it.
                    if (_silentLeases.GetValueOrDefault(command.Id) >= MaxSilentLeases)
                    {
                        command.Error = $"Die Secondary hat den Befehl '{command.Kind}' fünfmal übernommen und sich nie dazu gemeldet. Bitte ihr Protokoll und ihre MatBu-Version prüfen.";
                        command.State = open.State = "Failed";
                        command.UpdateDate = now;
                        return;
                    }
                    command.State = "Queued";
                    open.State = "Queued";
                });
                if (open.State == "Failed") _silentLeases.TryRemove(open.Id, out _);
            }
            if (open.InstanceId != instance.Id || open.State != "Queued") continue;

            SecondaryCommandEnvelope? leased = null;
            store.UpdateCommand(open.Id, command =>
            {
                if (command.State != "Queued") return;
                command.UpdateDate = now;
                // Cancelled before it ever started: finished without running.
                if (command.CancelRequested) { command.State = "Cancelled"; return; }
                command.State = "Running";
                leased = new SecondaryCommandEnvelope(command.Id, command.Kind, command.TransferId, store.UnprotectSecondaryCommandPayload(command.PayloadJson));
            });
            if (leased is null) continue;
            _silentLeases.AddOrUpdate(open.Id, 1, (_, count) => count + 1);
            return leased;
        }
        return null;
    }

    /// <summary>A piece of the data of this transfer has passed between here and the site.</summary>
    public void Moved(long instanceId, string transferId) => _moved[(instanceId, transferId)] = DateTimeOffset.UtcNow;

    private DateTimeOffset LastSign(SecondaryCommand command) =>
        _moved.TryGetValue((command.InstanceId, command.TransferId), out var at) && at > command.UpdateDate ? at : command.UpdateDate;

    private static string Shorten(string value, int length) => value.Length <= length ? value : value[..length];

    public SecondaryCommand? Get(long id) => store.FindCommand(id);

    public bool IsInContact(MatBuInstance instance) => instance.Role != InstanceRole.Secondary || _contacts.TryGetValue(instance.Id, out var seen) && DateTimeOffset.UtcNow - seen <= AwayAfter;

    /// <summary>Not the opposite of <see cref="IsInContact"/>: right after a start nobody has had the time to call yet.</summary>
    public bool IsAway(MatBuInstance instance) => !IsInContact(instance) && DateTimeOffset.UtcNow - _started > AwayAfter;

    /// <summary>When the Secondary was last heard of; null = never.</summary>
    public DateTimeOffset? LastContact(MatBuInstance instance) => _contacts.TryGetValue(instance.Id, out var seen) ? seen : instance.LastSeenDate;

    /// <summary>"Standort B ist seit 23.12.2026 14:03 nicht erreichbar"</summary>
    public string DescribeAway(MatBuInstance instance) => LastContact(instance) is { } seen
        ? $"{instance.Name} ist seit {seen.InAppZone():dd.MM.yyyy HH:mm} nicht erreichbar"
        : $"{instance.Name} hat sich noch nie gemeldet";

    public Task<SecondaryCommand> WaitForCompletionAsync(long commandId, CancellationToken cancellationToken) =>
        WaitForCompletionAsync(commandId, CurrentInactivityTimeout(), cancellationToken);

    /// <summary>Idle timeout from the UI settings (Settings → Transfer), falling back to the env/default.</summary>
    private TimeSpan CurrentInactivityTimeout() => transferSettings is { } s
        ? TimeSpan.FromSeconds(s.Read().SecondaryIdleTimeoutSeconds)
        : ResolveInactivityTimeout();

    /// <param name="inactivityTimeout">
    /// How long a command may stand still while its Secondary is in contact. Work on a repository goes on while the line is down, so that time does not count, up to
    /// <see cref="Patience"/>; nor does the time in which the Secondary is busy with another command.
    /// </param>
    public async Task<SecondaryCommand> WaitForCompletionAsync(long commandId, TimeSpan inactivityTimeout, CancellationToken cancellationToken)
    {
        if (inactivityTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(inactivityTimeout));
        DateTimeOffset? missingSince = null;
        var countedFrom = DateTimeOffset.MinValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var command = Get(commandId);
            if (command is null)
            {
                missingSince ??= DateTimeOffset.UtcNow;
                if (DateTimeOffset.UtcNow - missingSince > TimeSpan.FromSeconds(30)) throw new InvalidOperationException($"Secondary-Kommando {commandId} wurde nicht gefunden.");
            }
            else
            {
                missingSince = null;
                if (command.State is "Completed" or "Failed") return command;
                // A user-cancelled command is terminal; surface it as cancellation so the primary unwinds
                // its own transfer instead of waiting for the idle timeout.
                if (command.State == "Cancelled")
                    throw new OperationCanceledException($"Secondary-Kommando {commandId} wurde abgebrochen.");
                var now = DateTimeOffset.UtcNow;
                if (ReasonToGiveUp() is { } reason && GiveUp(commandId, command.UpdateDate, reason)) throw new TimeoutException(reason);

                string? ReasonToGiveUp()
                {
                    if (BridgesOutages(command.Kind) && store.Query(data => data.Instances.FirstOrDefault(item => item.Id == command.InstanceId)) is { } instance && IsAway(instance))
                    {
                        countedFrom = now;
                        return now - (LastContact(instance) is { } seen && seen > _started ? seen : _started) > Patience ? $"{DescribeAway(instance)}." : null;
                    }
                    var last = LastSign(command);
                    if (now - (last > countedFrom ? last : countedFrom) <= inactivityTimeout) return null;
                    if (command.State != "Queued") return $"Secondary-Kommando {commandId} hat seit {inactivityTimeout.TotalSeconds:0} Sekunden keinen Fortschritt gemeldet.";
                    if (IsPartOfARun(command.Kind) && store.OpenCommands().Any(other => other.InstanceId == command.InstanceId && other.State == "Running" && now - LastSign(other) <= inactivityTimeout))
                    {
                        countedFrom = now;
                        return null;
                    }
                    return $"Secondary-Kommando {commandId} wurde nicht abgeholt. Bitte prüfen, ob MatBu am anderen Standort läuft und die Primary erreicht.";
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    private static bool BridgesOutages(SecondaryCommandKind kind) =>
        kind is SecondaryCommandKind.CreateRepositorySnapshot or SecondaryCommandKind.RestoreRepositorySnapshot or SecondaryCommandKind.TriggerProxmoxBackup;

    // For the others somebody waits at the screen, or asks again soon.
    private static bool IsPartOfARun(SecondaryCommandKind kind) =>
        kind is not (SecondaryCommandKind.ObjectTest or SecondaryCommandKind.BrowseSource or SecondaryCommandKind.ConfigureProxmoxReceiver or SecondaryCommandKind.ConfigureTimeMachine);

    public static TimeSpan ResolveInactivityTimeout()
    {
        var configured = Environment.GetEnvironmentVariable("MATBU_SECONDARY_COMMAND_IDLE_TIMEOUT_SECONDS");
        return int.TryParse(configured, out var seconds)
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 3600))
            : TimeSpan.FromMinutes(2);
    }

    /// <summary>
    /// Ends a command nobody waits for any more, so a Secondary that comes back stops working on it instead of running next to the retry.
    /// False when the command reported after all.
    /// </summary>
    private bool GiveUp(long commandId, DateTimeOffset lastProgress, string reason)
    {
        var ended = false;
        store.UpdateCommand(commandId, command =>
        {
            if (command.State is not ("Queued" or "Running") || command.UpdateDate != lastProgress) return;
            command.State = "Failed";
            command.CancelRequested = true;
            command.Error = reason;
            ended = true;
        });
        return ended;
    }

    /// <summary>Whether the command was given to the Secondary with this token. The ids are consecutive, so any other one could guess them.</summary>
    public bool IsOwnCommand(string token, long commandId) => FindInstance(token) is { } instance && Get(commandId)?.InstanceId == instance.Id;

    /// <summary>Whether the Secondary with this token has or had a command for this transfer.</summary>
    public bool IsOwnTransfer(string token, string transferId) => FindInstance(token) is { } instance && store.HasCommand(instance.Id, transferId);

    public bool IsCancelRequested(long id) => Get(id)?.CancelRequested == true;

    /// <summary>What the Secondary is told that still works on a command nobody wants any more; null = go on.</summary>
    public SecondaryCommandStop? FindStop(long id) => Get(id) switch
    {
        { CancelRequested: true, State: "Failed" } given => new SecondaryCommandStop(given.Error, ByUser: false),
        { CancelRequested: true, State: "Cancelled" } => new SecondaryCommandStop("Ein neuer Auftrag hat diesen ersetzt.", ByUser: false),
        { CancelRequested: true } => new SecondaryCommandStop("Vom Benutzer abgebrochen.", ByUser: true),
        _ => null
    };

    public bool Complete(string token, long commandId, bool success, string resultJson, string error)
    {
        if (FindInstance(token) is not { } instance || Get(commandId)?.InstanceId != instance.Id) return false;
        _contacts[instance.Id] = DateTimeOffset.UtcNow;
        _silentLeases.TryRemove(commandId, out _);
        return store.UpdateCommand(commandId, command =>
        {
            // Cancelled or given up: what the Secondary reports afterwards changes nothing.
            if (command.State is "Cancelled" or "Failed" or "Completed") return;
            command.State = success ? "Completed" : (command.CancelRequested ? "Cancelled" : "Failed");
            command.ResultJson = resultJson ?? "";
            command.Error = error ?? "";
            command.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    public bool UpdateProgress(string token, long commandId, SecondaryCommandProgress progress)
    {
        if (!IsOwnCommand(token, commandId) || FindInstance(token) is not { } instance) return false;
        var now = _contacts[instance.Id] = DateTimeOffset.UtcNow;
        // An older Secondary that runs a long command reports progress instead of polling for the next one: that is contact too, or the
        // dashboard would show it without connection 30 seconds into every long transfer. At most every 10 seconds, like a heartbeat.
        if (instance.LastSeenDate is null || now - instance.LastSeenDate.Value >= TimeSpan.FromSeconds(10))
            store.UpdateInstance(instance.Id, current => MarkContact(current, now));

        _silentLeases.TryRemove(commandId, out _);
        var transferId = "";
        var found = store.UpdateCommand(commandId, command =>
        {
            transferId = command.TransferId;
            command.BytesTransferred = progress.BytesTransferred;
            command.TotalBytes = progress.TotalBytes;
            command.SpeedBytesPerSecond = progress.SpeedBytesPerSecond;
            command.UpdateDate = now;
        });
        if (!found) return false;
        if (store.FindJobByTransferId(transferId) is not { State: "Running" } running) return true;
        store.UpdateJob(running.Id, job =>
        {
            if (job.State != "Running") return;
            job.BytesRead = Math.Max(job.BytesRead, progress.BytesRead);
            job.BytesTransferred = Math.Max(job.BytesTransferred, progress.BytesTransferred);
            job.BytesWritten = Math.Max(job.BytesWritten, progress.BytesWritten);
            if (progress.TotalBytes > 0) job.TotalBytes = progress.TotalBytes;
            job.ReadSpeedBytesPerSecond = progress.ReadSpeedBytesPerSecond;
            job.SpeedBytesPerSecond = progress.SpeedBytesPerSecond;
            if (progress.WriteSpeedBytesPerSecond > 0 || progress.BytesWritten > 0)
                job.WriteSpeedBytesPerSecond = progress.WriteSpeedBytesPerSecond;
            if (!string.IsNullOrEmpty(progress.Phase)) job.Phase = progress.Phase;
            if (progress.EstimatedSourceBytes > 0) job.EstimatedSourceBytes = progress.EstimatedSourceBytes;
            if (progress.EstimatedStoredBytes > 0) job.EstimatedStoredBytes = progress.EstimatedStoredBytes;
            job.CheckpointPath = progress.Checkpoint ?? job.CheckpointPath;
            job.UpdateDate = now;
        });
        return true;
    }

    /// <summary>The Secondary is in contact with the Primary (a poll for commands, or progress of the command it runs).</summary>
    private static void MarkContact(MatBuInstance instance, DateTimeOffset now)
    {
        instance.LastSeenDate = now;
        instance.Status = InstanceStatus.Online;
        instance.LastMessage = "Ausgehende Verbindung zur Primary aktiv.";
        instance.UpdateDate = now;
    }
}
