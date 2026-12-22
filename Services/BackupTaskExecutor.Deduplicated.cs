using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services;

public sealed partial class BackupTaskExecutor
{
    // A run that stored this much has got further: its attempts start again, so a long first backup over a slow line never runs out of them.
    private const long ProgressThatCounts = 64L * 1024 * 1024;

    /// <summary>The runs that were left behind in a call into their source, by group.</summary>
    private readonly ConcurrentDictionary<string, Task> _hanging = [];
    /// <summary>Instead of the setting, which begins at two minutes; used only by tests.</summary>
    internal TimeSpan? StallWindow { get; set; }
    /// <summary>How long a run that was cancelled gets to end; tests shorten it.</summary>
    internal TimeSpan CancelPatience { get; set; } = TimeSpan.FromMinutes(1);

    private async Task ExecuteDeduplicatedAsync(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        TransferJob job,
        string route,
        CancellationToken cancellationToken)
    {
        MatBuCapabilities.Require(sourceInstance, MatBuCapabilities.Repository);
        MatBuCapabilities.Require(targetInstance, MatBuCapabilities.Repository);
        if (source.Kind == ObjectKind.Proxmox)
        {
            await ExecuteProxmoxToReceiverAsync(task, source, target, sourceInstance, targetInstance, job, route, cancellationToken);
            return;
        }
        var transferId = EnsureTransferId(job);
        var destination = RepositoryRules.FolderOf(target);
        var credential = source.Kind == ObjectKind.Smb ? store.GetSmbCredential(source.Id) : null;
        var retention = RepositoryRules.RuleOf(task);
        var order = new SnapshotOrder
        {
            Source = new GatewaySourceRequest(transferId, source.Kind, source.Location, credential?.Username, credential?.Password, IncludedPaths: SourceSelection.Parse(task.SourceSelectionJson)),
            SourceName = source.Name,
            Group = RepositoryRules.GroupOf(task),
            RunId = transferId,
            Task = new SnapshotTaskInfo { Name = task.Name, Schedule = task.Schedule, RetentionDays = retention.Days, KeepAtLeast = retention.KeepAtLeast }
        };
        // The figures of this attempt; those of a Secondary only ever grow.
        store.UpdateJob(job.Id, current => (current.BytesRead, current.BytesTransferred, current.BytesWritten, current.StoredBytes, current.WarningCount) = (0, 0, 0, 0, 0));
        // Before the run as well: otherwise a full target could never help itself, because only a successful run would make room.
        await DeleteOldVersionsAsync(task, target, targetInstance, job, retention, isBefore: true, cancellationToken);

        MarkPhase(job.Id, JobPhase.Reading);
        AppendStep(job.Id, "Sicherung", "Started", "Quelle wird mit der letzten Version verglichen; nur neue Blöcke werden übertragen und gespeichert.", $"{sourceInstance.Name} → {targetInstance.Name}", destination);

        SnapshotRunResult result;
        if (sourceInstance.Role == InstanceRole.Primary)
        {
            await using var session = await repositories.OpenAsync(target, SessionOf(order), cancellationToken);
            result = await RunSnapshotHereAsync(order, session, new JobProgress(store, job.Id), targetInstance, cancellationToken);
        }
        else if (sourceInstance.Id == targetInstance.Id)
        {
            result = await RunSnapshotOnSecondaryAsync(sourceInstance, job, order with { Target = repositories.Describe(target) }, cancellationToken);
        }
        else
        {
            // The Secondary may only add to it; the registry closes the session.
            var sessionId = repositorySessions.Register(await repositories.OpenAsync(target, SessionOf(order), cancellationToken), sourceInstance.Id);
            try { result = await RunSnapshotOnSecondaryAsync(sourceInstance, job, order with { SessionId = sessionId }, cancellationToken); }
            finally { await repositorySessions.ReleaseAsync(sessionId); }
        }

        RecordVersion(task, job, result);
        if (!result.SourceShrank) await DeleteOldVersionsAsync(task, target, targetInstance, job, retention, isBefore: false, cancellationToken);
        FinishDeduplicated(task, sourceInstance, targetInstance, job, route, destination, result);
        if (HasVersionsOfOtherMethods(task)) await ApplyRetentionSafelyAsync(task, target, targetInstance, job.Id, cancellationToken);
        repositoryCare.Wake(target.Id);
    }

    private bool HasVersionsOfOtherMethods(BackupTask task) => store.Query(data => data.TransferJobs.Any(job =>
        job.TaskId == task.Id && job.Method != BackupMethod.Deduplicated && !job.RetentionExpired && job.State == "Completed" && job.SourceObjectKind != "BackupVersion"));

    /// <summary>What the rule of the job no longer keeps. The space becomes free with the daily cleanup (<see cref="RepositoryCare"/>).</summary>
    private async Task DeleteOldVersionsAsync(
        BackupTask task, BackupObject target, MatBuInstance targetInstance, TransferJob job, RetentionRule rule, bool isBefore, CancellationToken cancellationToken)
    {
        if (rule.Hold) return;
        try
        {
            await using var session = await repositories.OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
            var result = await session.MaintainAsync(new MaintenanceRequest { Retention = new Dictionary<string, RetentionRule> { [RepositoryRules.GroupOf(task)] = rule } }, cancellationToken);
            foreach (var message in result.Messages) AppendStep(job.Id, "Retention", "Warning", message, targetInstance.Name, target.Location);
            if (result.DeletedVersionIds.Count == 0) return;
            store.Update(data => RepositoryRules.MarkDeleted(data, result.DeletedVersionIds, DateTimeOffset.UtcNow));
            AppendStep(job.Id, "Retention", "Completed", $"{result.DeletedVersionIds.Count} alte Version(en) gelöscht.", targetInstance.Name, target.Location);
        }
        // Before the first run.
        catch (RepositoryNotFoundException) { }
        // A target that is out of contact would keep the run itself waiting for the same time once more.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !(isBefore && commands.IsAway(targetInstance)))
        {
            // A target that does not answer is reported by the run itself.
            logger.LogWarning(ex, "Old versions of task {TaskId} could not be deleted", task.Id);
            if (!isBefore) AppendStep(job.Id, "Retention", "Warning", $"Die Version ist vollständig, alte Versionen konnten aber nicht gelöscht werden: {ex.Message}", targetInstance.Name, target.Location);
        }
    }

    private static SessionRequest SessionOf(SnapshotOrder order) => new() { Purpose = SessionPurpose.Backup, Group = order.Group, RunId = order.RunId };

    private async Task<SnapshotRunResult> RunSnapshotOnSecondaryAsync(MatBuInstance instance, TransferJob job, SnapshotOrder order, CancellationToken cancellationToken)
    {
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.CreateRepositorySnapshot, order.RunId, order);
        AppendStep(job.Id, "Gateway", "Queued", $"Auftrag #{commandId} wartet auf die Secondary '{instance.Name}'.", instance.Name, order.Source.Location);
        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte die Quelle nicht sichern." : command.Error);
        return RepositoryJson.FromBytes<SnapshotRunResult>(System.Text.Encoding.UTF8.GetBytes(command.ResultJson));
    }

    /// <summary>
    /// A frozen mount holds its caller in the kernel, and no cancellation ends that. Such a run is left behind: the job ends with a message and makes room for the
    /// others, and a next run of the same group waits until this one is gone, because both would write the same state.
    /// </summary>
    private async Task<SnapshotRunResult> RunSnapshotHereAsync(SnapshotOrder order, IRepositorySession session, JobProgress progress, MatBuInstance targetInstance, CancellationToken cancellationToken)
    {
        if (_hanging.TryGetValue(order.Group, out var earlier) && !earlier.IsCompleted)
            throw new IOException("Der vorige Lauf hängt noch in einem Zugriff auf die Quelle oder das Ziel fest. Sobald sie wieder antworten oder MatBu neu gestartet wurde, geht es weiter.");
        var window = StallWindow ?? TimeSpan.FromSeconds(transferSettings.Read().SecondaryBuildStallSeconds);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        var running = Task.Run(() => snapshotRunner.RunAsync(order, session, progress, token), CancellationToken.None);
        var isStalled = false;
        while (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken)) != running && !cancellationToken.IsCancellationRequested && !isStalled)
        {
            // The session bridges that for a while, and says so when it is too long.
            if (commands.IsAway(targetInstance)) progress.CountFromNow();
            isStalled = progress.IsSilentFor(window);
        }
        if (!running.IsCompleted)
        {
            stop.Cancel();
            if (await Task.WhenAny(running, Task.Delay(CancelPatience, CancellationToken.None)) != running)
            {
                _hanging[order.Group] = running;
                logger.LogWarning("The run of {Group} hangs in its source or its target and is left behind", order.Group);
                _ = running.ContinueWith(ended => logger.LogInformation(ended.Exception?.GetBaseException(), "The run of {Group} that was left behind has ended", order.Group), TaskScheduler.Default);
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException(Reason());
            }
        }
        try { return await running; }
        catch (OperationCanceledException) when (isStalled && !cancellationToken.IsCancellationRequested) { throw new IOException(Reason()); }

        string Reason() => StallRules.Explain(window, progress.Current);
    }

    private void RecordVersion(BackupTask task, TransferJob job, SnapshotRunResult result)
    {
        var version = result.Snapshot;
        var stats = version.Stats;
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            var stored = data.BackupSnapshots.FirstOrDefault(item => item.TransferJobId == job.Id);
            if (stored is null)
            {
                stored = new BackupSnapshot { Id = store.NextId(data.BackupSnapshots.Select(item => item.Id)), TaskId = task.Id, TransferJobId = job.Id, CreateDate = now };
                data.BackupSnapshots.Add(stored);
            }
            stored.Token = version.Id;
            stored.Method = BackupMethod.Deduplicated;
            stored.State = "Completed";
            stored.RootPath = result.RepositoryId;
            stored.ManifestPath = version.Group;
            stored.FileCount = stats.Files;
            stored.TotalBytes = stats.Bytes;
            stored.StoredBytes = stats.StoredBytes;
            stored.ReusedBytes = Math.Max(0, stats.Bytes - stats.NewBytes);
            stored.UpdateDate = now;

            var current = data.TransferJobs.First(item => item.Id == job.Id);
            current.SnapshotId = stored.Id;
            current.SourceBytes = stats.Bytes;
            current.StoredBytes = stats.StoredBytes;
            // A short run ends before it has reported anything.
            (current.BytesRead, current.BytesTransferred, current.BytesWritten, current.TotalBytes) = (stats.ReadBytes, stats.Bytes, stats.StoredBytes, stats.Bytes);
            current.ReusedBytes = stored.ReusedBytes;
            current.WarningCount = result.WarningCount;
            // A version an earlier attempt completed is as old as it is, not as new as the attempt that found it.
            if (result.WasCompletedBefore) current.CreateDate = version.CreatedUtc;
            current.UpdateDate = now;

            if (result.SourceShrank && data.Tasks.FirstOrDefault(item => item.Id == task.Id) is { } shrunk) shrunk.RetentionHold = true;
        });

    }

    private void FinishDeduplicated(
        BackupTask task, MatBuInstance sourceInstance, MatBuInstance targetInstance, TransferJob job, string route, string destination, SnapshotRunResult result)
    {
        var version = result.Snapshot;
        var stats = version.Stats;
        const int shown = 20;
        foreach (var warning in result.Warnings.Take(shown)) AppendStep(job.Id, "Hinweis", "Warning", warning, sourceInstance.Name, job.SourceLocation);
        if (result.WarningCount > shown) AppendStep(job.Id, "Hinweis", "Warning", $"Insgesamt gibt es {RunFormat.Count(result.WarningCount)} Hinweise; nur die ersten stehen hier.", sourceInstance.Name, job.SourceLocation);

        // The connection was gone for so long that this version is not the backup this start was meant to make.
        var isTooOld = result.WasCompletedBefore && DateTimeOffset.UtcNow - version.CreatedUtc > TimeSpan.FromHours(1);
        Complete(job.Id, stats.Bytes, destination, taskState: isTooOld ? "Geplant" : "Gesichert");
        var saved = $"{RunFormat.Count(stats.Files)} Dateien, {RunFormat.Bytes(stats.Bytes)}. Gelesen: {RunFormat.Bytes(stats.ReadBytes)}, neu gespeichert: {RunFormat.Bytes(stats.StoredBytes)}.";
        AppendStep(job.Id, "Sicherung", "Completed", saved, targetInstance.Name, destination, stats.StoredBytes, stats.Bytes);
        if (result.SourceShrank)
            AppendStep(job.Id, "Retention", "Warning", $"Die Quelle ist stark geschrumpft (vorher {RunFormat.Count(result.ParentFiles)} Dateien, jetzt {RunFormat.Count(stats.Files)}). Alte Versionen bleiben deshalb erhalten, bis die Aufbewahrung im Job wieder freigegeben wird.", sourceInstance.Name, job.SourceLocation);

        if (isTooOld)
        {
            AppendStep(job.Id, "Abschluss", "Completed", $"Diese Version war schon am {version.CreatedUtc.InAppZone():dd.MM.yyyy HH:mm} fertig, nur die Bestätigung ging verloren. Die Quelle wird jetzt noch einmal gesichert.", $"{sourceInstance.Name} → {targetInstance.Name}", destination);
            return;
        }
        AppendStep(job.Id, "Abschluss", "Completed", $"Backup erfolgreich und am Ziel geprüft. Weg: {route}.", $"{sourceInstance.Name} → {targetInstance.Name}", destination, stats.StoredBytes, stats.Bytes);
        logger.LogInformation("Task {TaskId} ({TaskName}) saved version {Version} with {Files} files; {Stored} bytes were new", task.Id, task.Name, version.Id, stats.Files, stats.StoredBytes);
    }

    /// <summary>Writes the progress of a run on the Primary into its job, at most once a second.</summary>
    private sealed class JobProgress(PersistentStore store, long jobId) : IProgress<SnapshotProgress>
    {
        private readonly Lock _gate = new();
        private long _reported;
        private long _done;
        private long _read;
        private long _sent;
        private long _movedAt = Stopwatch.GetTimestamp();
        private SnapshotProgress? _last;

        /// <summary>The path the run is at; empty once the source has been read completely.</summary>
        public string? Current { get { lock (_gate) return _last?.Current; } }

        /// <summary>Nothing has moved for longer than <see cref="StallRules"/> allow.</summary>
        public bool IsSilentFor(TimeSpan window)
        {
            lock (_gate) return Stopwatch.GetElapsedTime(_movedAt) >= StallRules.PatienceFor(window, _last?.Current);
        }

        /// <summary>The silence until now had another reason.</summary>
        public void CountFromNow() { lock (_gate) _movedAt = Stopwatch.GetTimestamp(); }

        public void Report(SnapshotProgress value)
        {
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                if (value != _last) (_last, _movedAt) = (value, now);
                var elapsed = _reported == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_reported, now);
                if (_reported != 0 && elapsed < TimeSpan.FromSeconds(1)) return;
                var seconds = Math.Max(0.001, elapsed.TotalSeconds);
                var (speed, readSpeed, sendSpeed) = _reported == 0 ? (0L, 0L, 0L) : (PerSecond(value.Bytes - _done), PerSecond(value.ReadBytes - _read), PerSecond(value.SentBytes - _sent));
                (_reported, _done, _read, _sent) = (now, value.Bytes, value.ReadBytes, value.SentBytes);
                store.UpdateJob(jobId, job =>
                {
                    if (job.State != "Running") return;
                    job.Phase = JobPhase.Transferring;
                    job.BytesRead = value.ReadBytes;
                    job.BytesTransferred = value.Bytes;
                    job.BytesWritten = value.StoredBytes;
                    job.TotalBytes = value.TotalBytes;
                    job.StoredBytes = value.StoredBytes;
                    job.ReadSpeedBytesPerSecond = readSpeed;
                    // What is compared decides how long it still takes, not what is sent.
                    job.SpeedBytesPerSecond = speed;
                    job.WriteSpeedBytesPerSecond = sendSpeed;
                    job.CheckpointPath = value.Current;
                    job.UpdateDate = DateTimeOffset.UtcNow;
                });

                long PerSecond(long bytes) => (long)(Math.Max(0, bytes) / seconds);
            }
        }
    }
}
