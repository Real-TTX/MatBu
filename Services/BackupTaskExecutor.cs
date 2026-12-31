using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;

namespace MatBu.Services;

public sealed record SecondaryExportPayload(GatewaySourceRequest Source, long JobId, BackupConsistencySettings Consistency);
public sealed record SecondaryImportPayload(GatewayTargetRequest Target, long JobId, long TotalBytes, string Sha256);
public sealed record SecondaryStreamingImportPayload(GatewayTargetRequest Target, long JobId);
public sealed record SecondaryLocalStreamingPayload(GatewaySourceRequest Source, GatewayTargetRequest Target, long JobId, BackupConsistencySettings Consistency);
public sealed record SecondaryLocalStreamingResult(GatewayArchiveMetrics Metrics, string Destination);

public sealed partial class BackupTaskExecutor(
    PersistentStore store,
    ArchiveService archiveService,
    GatewayTransferService transfers,
    SmbClientService smbClient,
    SecondaryCommandService commands,
    IncrementalSourceService incrementalSources,
    ReverseIncrementalRepositoryService incrementalRepository,
    BackupRetentionService retentionService,
    DockerConsistencyService dockerConsistency,
    ProxmoxNativeBackupService proxmoxNative,
    RepositoryAccess repositories,
    SnapshotRunner snapshotRunner,
    RepositorySessionRegistry repositorySessions,
    RepositoryCare repositoryCare,
    ProxmoxService proxmox,
    ProxmoxRuns proxmoxRuns,
    TransferSettingsStore transferSettings,
    ILogger<BackupTaskExecutor> logger)
{
    private const string LineStage = "Verbindung";
    private const int CutOffsInOnePlace = 5;

    /// <summary>How often a run looks whether its Secondary is out of contact; tests shorten it.</summary>
    internal TimeSpan LineCheck { get; set; } = TimeSpan.FromSeconds(5);

    public async Task ExecuteAsync(BackupTask task, CancellationToken cancellationToken)
    {
        if (FindRoute(task) is not var (source, target, sourceInstance, targetInstance))
        {
            MarkTask(task.Id, "Fehler");
            return;
        }

        var start = StartOrResumeJob(task, source, target, sourceInstance, targetInstance);
        if (start.Replaced is { } replaced) await RemoveTracesAsync(replaced);
        var job = ReadJob(start.JobId);
        var cachePath = CachePathOf(job);
        var partialPath = cachePath + ".partial";
        var route = $"{source.Name} auf {sourceInstance.Name} → {target.Name} auf {targetInstance.Name}";
        var begin = DateTimeOffset.UtcNow;
        string? phaseBefore = null;
        var looking = new Lock();
        using var line = new Timer(_ =>
        {
            // On a busy disk the next look begins before this one is through, and would forget what the run showed before.
            if (!looking.TryEnter()) return;
            try { phaseBefore = ShowLine(job.Id, [sourceInstance, targetInstance], phaseBefore); }
            finally { looking.Exit(); }
        }, null, LineCheck, LineCheck);

        try
        {
            AppendStep(
                job.Id,
                "Start",
                start.Resumed ? "Resumed" : "Started",
                start.HasWaited ? $"Der Lauf geht weiter (Versuch {job.Attempt})."
                    : start.Resumed ? $"Job wird als Versuch {job.Attempt} vom Checkpoint fortgesetzt." : $"Backup-Job wurde gestartet: {route}.",
                "Primary",
                cachePath);
            AppendStep(
                job.Id,
                "Route",
                "Info",
                $"Quelle '{source.Name}' ({source.Kind}) unter '{source.Location}' auf Instanz '{sourceInstance.Name}' → Ziel '{target.Name}' ({target.Kind}) unter '{target.Location}' auf Instanz '{targetInstance.Name}'.",
                $"{sourceInstance.Name} → {targetInstance.Name}",
                target.Location);
            var selectedSourcePaths = SourceSelection.Parse(task.SourceSelectionJson);
            AppendStep(
                job.Id,
                "Auswahl",
                "Info",
                selectedSourcePaths.Count == 0 ? "Das vollständige Quell-Object wird gesichert." : $"Es werden {selectedSourcePaths.Count} ausgewählte Quellordner gesichert: {string.Join(", ", selectedSourcePaths)}.",
                sourceInstance.Name,
                source.Location);

            // Asked again here, not only when the job is saved: a single run of these methods would put everything there readably.
            if (task.Method != BackupMethod.Deduplicated && store.Query(data => RepositoryRules.IsEncrypted(data, target))) throw new InvalidOperationException(RepositoryRules.OnlyThroughRepository);

            if (task.Method == BackupMethod.ProxmoxNative)
            {
                await ExecuteProxmoxNativeAsync(task, source, target, sourceInstance, targetInstance, job, route, cancellationToken);
                return;
            }

            if (BackupMethodPolicy.IsChunked(task.Method))
            {
                await ExecuteReverseIncrementalAsync(task, source, target, sourceInstance, targetInstance, job, route, cancellationToken);
                return;
            }

            if (task.Method == BackupMethod.Deduplicated)
            {
                await ExecuteDeduplicatedAsync(task, source, target, sourceInstance, targetInstance, job, route, cancellationToken);
                return;
            }

            // Everything below is "Full".
            if (task.Method != BackupMethod.Full) throw BackupMethodPolicy.Unknown(task.Method);

            if (task.Method == BackupMethod.Full &&
                sourceInstance.Role == InstanceRole.Secondary &&
                targetInstance.Role == InstanceRole.Primary)
            {
                await ExecuteStreamedFullFromSecondaryAsync(task, source, target, sourceInstance, targetInstance, job, route, cancellationToken);
                return;
            }

            if (task.Method == BackupMethod.Full &&
                sourceInstance.Role == InstanceRole.Secondary &&
                targetInstance.Role == InstanceRole.Secondary &&
                sourceInstance.Id != targetInstance.Id)
            {
                await ExecuteStreamedFullAcrossSecondariesAsync(task, source, target, sourceInstance, targetInstance, job, route, cancellationToken);
                return;
            }

            if (task.Method == BackupMethod.Full &&
                sourceInstance.Role == InstanceRole.Secondary &&
                targetInstance.Role == InstanceRole.Secondary &&
                sourceInstance.Id == targetInstance.Id)
            {
                await ExecuteStreamedFullOnSameSecondaryAsync(task, source, target, sourceInstance, job, route, cancellationToken);
                return;
            }

            var (totalBytes, archiveSha256) = await EnsureSourceArchiveAsync(task, source, sourceInstance, job, cachePath, partialPath, cancellationToken);
            AppendStep(job.Id, "Integrität", "Completed", $"Quellarchiv hat die SHA-256 {archiveSha256}.", "Primary", cachePath, totalBytes, totalBytes);
            MarkJob(job.Id, "Running", 0, totalBytes, cachePath, speed: 0);

            AppendStep(
                job.Id,
                "Ziel",
                "Started",
                $"Archiv wird an Ziel '{target.Name}' auf Instanz '{targetInstance.Name}' geschrieben.",
                targetInstance.Name,
                target.Location,
                0,
                totalBytes);

            string destination;
            if (targetInstance.Role == InstanceRole.Secondary)
            {
                destination = await UploadToSecondaryAsync(task, target, targetInstance, job, cachePath, totalBytes, archiveSha256, cancellationToken);
            }
            else
            {
                destination = await StoreOnPrimaryAsync(task, target, job, cachePath, totalBytes, archiveSha256, cancellationToken);
            }

            AppendStep(
                job.Id,
                "Ziel",
                "Completed",
                $"Archiv wurde erfolgreich nach '{destination}' geschrieben.",
                targetInstance.Name,
                destination,
                totalBytes,
                totalBytes);
            Complete(job.Id, totalBytes, destination);
            await ApplyRetentionSafelyAsync(task, target, targetInstance, job.Id, cancellationToken);
            AppendStep(
                job.Id,
                "Abschluss",
                "Completed",
                $"Backup erfolgreich abgeschlossen. Weg: {route}. Tatsächliches Ziel: {destination}.",
                $"{sourceInstance.Name} → {targetInstance.Name}",
                destination,
                totalBytes,
                totalBytes);
            TryDelete(cachePath);
            TryDelete(partialPath);
            logger.LogInformation(
                "Task {TaskId} ({TaskName}) completed via {SourceInstance} -> {TargetInstance}; destination {Destination}",
                task.Id,
                task.Name,
                sourceInstance.Name,
                targetInstance.Name,
                destination);
        }
        // What comes after that is only the cleaning up.
        catch (Exception ex) when (ReadJob(job.Id).State == "Completed") { logger.LogWarning(ex, "Task {TaskId} ({TaskName}) is saved, but its run did not get to its last step", task.Id, task.Name); }
        catch (OperationCanceledException) when (ReadJob(job.Id).CancelRequested)
        {
            // User-initiated cancel — the persisted flag is authoritative and covers both cancellation
            // sources (the per-job linked token AND a secondary command reporting "Cancelled", which throws
            // an OCE from WaitForCompletionAsync possibly before the 1s worker watcher trips the token).
            await CancelJobAsync(job);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppendStep(job.Id, "Abschluss", "Cancelled", "Backup wurde durch das Beenden der Instanz unterbrochen und bleibt fortsetzbar.", "Primary", partialPath);
            MarkTask(task.Id, "Geplant");
            throw;
        }
        catch (Exception ex)
        {
            // If the user requested a cancel, a non-OCE error thrown in the same window is still a cancel —
            // finalize as "Abgebrochen" instead of "Fehler"+retry (which would leave the flag set, self-cancel
            // the retry, and emit a spurious failure notification).
            if (ReadJob(job.Id).CancelRequested)
            {
                await CancelJobAsync(job);
                return;
            }
            var currentJob = ReadJob(job.Id);
            // Not for Proxmox: a guest that failed starts from the beginning anyway, and those that are through are left out.
            var gotFurther = task.Method == BackupMethod.Deduplicated && source.Kind != ObjectKind.Proxmox && currentJob.BytesWritten >= ProgressThatCounts;
            // The guests of Proxmox count as soon as they are saved.
            var reached = currentJob.SourceBytes + currentJob.BytesTransferred;
            // The run itself may be what brings that site down. Without an end it would begin again for ever, and nobody would hear of it.
            var isStuck = !gotFurther && store.FindSteps(job.Id, LineStage).Count(step => step.BytesTransferred >= reached) >= CutOffsInOnePlace;
            // Otherwise it was the line that ended this one, so it is no attempt used up.
            if (!isStuck && new[] { sourceInstance, targetInstance }.FirstOrDefault(commands.IsAway) is { } absent)
            {
                store.UpdateRun(job.Id, (stored, planned) =>
                {
                    MarkWaiting(stored, JobPhase.WaitingFor(absent.Name), commands.LastContact(absent) ?? DateTimeOffset.UtcNow);
                    if (gotFurther) stored.Attempt = 1;
                    if (planned is not null) (planned.State, planned.NextRetryDate, planned.UpdateDate) = ("Geplant", null, DateTimeOffset.UtcNow);
                });
                AppendWaitingStep(job.Id, absent, reached);
                logger.LogInformation(ex, "Task {TaskId} ({TaskName}) waits until {Instance} is back", task.Id, task.Name, absent.Name);
                return;
            }
            var incrementalCheckpoint = string.IsNullOrWhiteSpace(currentJob.TransferId)
                ? string.Empty
                : incrementalSources.TransferDirectory(currentJob.TransferId);
            // An unknown method is what may have led here.
            var chunked = Enum.IsDefined(task.Method) && BackupMethodPolicy.IsChunked(task.Method);
            var checkpoint = chunked
                ? incrementalCheckpoint
                : File.Exists(partialPath) ? partialPath : cachePath;
            var bytes = chunked
                ? currentJob.BytesTransferred
                : File.Exists(checkpoint) ? new FileInfo(checkpoint).Length : 0;
            var retry = new RetryScheduleResult(currentJob.Attempt, 1, null);
            store.UpdateRun(job.Id, (stored, planned) =>
            {
                Apply(stored, "Fehler", bytes, currentJob.TotalBytes, checkpoint, MemoryShare.Explain(ex));
                if (gotFurther) stored.Attempt = 1;
                retry = PlanRetry(planned, stored.Attempt);
            });
            AppendStep(job.Id, "Fehler", "Failed", MemoryShare.Explain(ex), "Primary", checkpoint, bytes, currentJob.TotalBytes);
            AppendStep(
                job.Id,
                "Retry",
                retry.NextRetryDate is null ? "Exhausted" : "Queued",
                retry.NextRetryDate is null
                    ? $"Keine automatische Wiederholung mehr: {retry.Attempt} von {retry.MaxAttempts} Versuchen wurden verwendet."
                    : $"Automatische Wiederaufnahme als Versuch {retry.Attempt + 1} von {retry.MaxAttempts} am {retry.NextRetryDate.Value.InAppZone():dd.MM.yyyy HH:mm:ss}.",
                "Primary",
                checkpoint,
                bytes,
                currentJob.TotalBytes);
            logger.LogWarning(ex, "Task {TaskId} ({TaskName}) failed; retry will use the retained checkpoint", task.Id, task.Name);
        }
        finally { WarnAboutMacs(task, job.Id, sourceInstance, source, begin); }
    }

    private (BackupObject Source, BackupObject Target, MatBuInstance SourceInstance, MatBuInstance TargetInstance)? FindRoute(BackupTask task) => store.Query(data =>
    {
        var source = data.Objects.FirstOrDefault(item => item.Id == task.SourceId);
        var target = data.Objects.FirstOrDefault(item => item.Id == task.TargetId);
        return data.Instances.FirstOrDefault(item => item.Id == source?.InstanceId) is { } sourceInstance && data.Instances.FirstOrDefault(item => item.Id == target?.InstanceId) is { } targetInstance
            ? (source!, target!, sourceInstance, targetInstance)
            : ((BackupObject, BackupObject, MatBuInstance, MatBuInstance)?)null;
    });

    /// <summary>
    /// The job cannot start while this Secondary is out of contact. Its run waits as long as that takes, uses up no attempt and holds up nobody. The job stays
    /// "Geplant", so it also goes on by itself after a restart.
    /// </summary>
    internal void LetWait(BackupTask task, MatBuInstance absent)
    {
        var phase = JobPhase.WaitingFor(absent.Name);
        if (!commands.IsAway(absent) || store.FindJobs("Queued").Any(job => job.TaskId == task.Id && job.Phase == phase) || FindRoute(task) is not var (source, target, sourceInstance, targetInstance)) return;
        var start = StartOrResumeJob(task, source, target, sourceInstance, targetInstance, phase);
        if (start.Replaced is { } replaced) _ = RemoveTracesAsync(replaced);
        AppendWaitingStep(start.JobId, absent);
        logger.LogInformation("Task {TaskId} ({TaskName}) waits until {Instance} is back", task.Id, task.Name, absent.Name);
    }

    /// <param name="reached">How far the run had got when it was cut off.</param>
    private void AppendWaitingStep(long jobId, MatBuInstance absent, long reached = 0) =>
        AppendStep(jobId, LineStage, "Queued", $"{commands.DescribeAway(absent)}. Der Job geht von selbst weiter, sobald der Standort wieder da ist.", absent.Name, "", reached);

    private static void MarkWaiting(TransferJob job, string phase, DateTimeOffset since)
    {
        (job.State, job.Phase, job.Error, job.UpdateDate) = ("Queued", phase, "", since);
        job.SpeedBytesPerSecond = job.ReadSpeedBytesPerSecond = job.WriteSpeedBytesPerSecond = 0;
    }

    /// <summary>Shows in a run that its Secondary is out of contact for the moment. The work on a repository bridges that.</summary>
    /// <param name="phaseBefore">What the run showed before that; null while the line is up.</param>
    private string? ShowLine(long jobId, MatBuInstance[] needed, string? phaseBefore)
    {
        var absent = needed.FirstOrDefault(commands.IsAway);
        if (absent is null && phaseBefore is null) return null;
        var before = phaseBefore;
        try
        {
            store.UpdateJob(jobId, job =>
            {
                if (job.State != "Running" || job.CancelRequested) return;
                var isShown = needed.Any(item => job.Phase == JobPhase.WaitingFor(item.Name));
                if (absent is null)
                {
                    if (isShown) job.Phase = before!;
                    before = null;
                }
                else if (!isShown)
                {
                    (before, job.Phase) = (job.Phase, JobPhase.WaitingFor(absent.Name));
                    job.SpeedBytesPerSecond = job.ReadSpeedBytesPerSecond = job.WriteSpeedBytesPerSecond = 0;
                }
            });
        }
        catch (Exception ex) { logger.LogDebug(ex, "The line of run {JobId} could not be shown", jobId); }
        return before;
    }

    /// <summary>The disk image of a Mac that was written to while it was read may be of no use; the version of the next run is.</summary>
    private void WarnAboutMacs(BackupTask task, long jobId, MatBuInstance sourceInstance, BackupObject source, DateTimeOffset begin)
    {
        var names = store.Query(data => TimeMachineRules.AccessesIn(data, task).Where(item => item.LastWriteDate > begin).Select(item => item.Name).ToList());
        if (names.Count == 0 || ReadJob(jobId).State != "Completed") return;
        AppendStep(jobId, "Hinweis", "Warning", $"Während dieses Laufs hat ein Mac sein Time-Machine-Backup geschrieben ({string.Join(", ", names)}). Diese Version davon ist vielleicht nicht brauchbar.", sourceInstance.Name, source.Location);
    }

    private async Task ExecuteProxmoxNativeAsync(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        TransferJob job,
        string route,
        CancellationToken cancellationToken)
    {
        if (source.Kind != ObjectKind.Proxmox || target.Kind != ObjectKind.ProxmoxBackupServer)
            throw new InvalidOperationException("Proxmox Native benötigt Proxmox VE als Quelle und Proxmox Backup Server als Ziel.");
        if (sourceInstance.Id != targetInstance.Id)
            throw new InvalidOperationException("PVE und PBS müssen für einen nativen Job derselben MatBu-Instanz zugeordnet sein.");

        var sourceCredential = store.GetSmbCredential(source.Id);
        var targetCredential = store.GetSmbCredential(target.Id);
        var request = new ProxmoxNativeBackupRequest(
            source.Location,
            sourceCredential?.Username,
            sourceCredential?.Password,
            target.Location,
            targetCredential?.Username,
            targetCredential?.Password,
            SourceSelection.Parse(task.SourceSelectionJson),
            job.Id);
        AppendStep(job.Id, "Proxmox Native", "Started", "PVE überträgt die gewählten Gäste direkt und inkrementell in den PBS-Datastore.", sourceInstance.Name, target.Location);

        ProxmoxNativeBackupResult result;
        if (sourceInstance.Role == InstanceRole.Secondary)
        {
            var commandId = commands.Queue(sourceInstance.Id, SecondaryCommandKind.CreateProxmoxNativeBackup, job.TransferId, request);
            AppendStep(job.Id, "Gateway", "Queued", $"Nativer PBS-Auftrag #{commandId} wurde über die ausgehende Secondary-Verbindung bereitgestellt.", sourceInstance.Name, source.Location);
            var command = await commands.WaitForCompletionAsync(commandId, TimeSpan.FromMinutes(15), cancellationToken);
            if (command.State != "Completed") throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte den nativen PBS-Job nicht abschließen." : command.Error);
            // The Secondary writes it in camel case; these options read it in either form.
            result = JsonSerializer.Deserialize<ProxmoxNativeBackupResult>(command.ResultJson, IncrementalManifestJson.Options) is { Snapshots: not null } reported
                ? reported
                : throw new InvalidDataException("Die Secondary lieferte kein PBS-Ergebnis.");
        }
        else
        {
            result = await proxmoxNative.ExecuteAsync(
                request,
                _ =>
                {
                    MarkJob(job.Id, "Running", 0, null, "PVE → PBS", speed: 0);
                    return Task.CompletedTask;
                },
                cancellationToken);
        }

        foreach (var snapshot in result.Snapshots)
            AppendStep(job.Id, "PBS Snapshot", "Completed", $"{snapshot.GuestType.ToUpperInvariant()} {snapshot.GuestId} '{snapshot.GuestName}' wurde als {snapshot.SnapshotPath} katalogisiert.", targetInstance.Name, result.Destination, snapshot.Size, snapshot.Size);

        RecordNativeSnapshot(task, job, result);
        Complete(job.Id, result.TotalBytes, result.Destination);
        await ApplyRetentionSafelyAsync(task, target, targetInstance, job.Id, cancellationToken);
        AppendStep(job.Id, "Abschluss", "Completed", $"Proxmox-Native-Backup erfolgreich. Weg: {route}. PVE schrieb direkt nach PBS.", $"{sourceInstance.Name} → PBS", result.Destination, result.TotalBytes, result.TotalBytes);
    }

    private void RecordNativeSnapshot(BackupTask task, TransferJob job, ProxmoxNativeBackupResult result)
    {
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            // A run that ended between this and "Completed" is repeated under the same job, which has at most one version.
            var snapshot = data.BackupSnapshots.FirstOrDefault(item => item.TransferJobId == job.Id);
            if (snapshot is null)
            {
                snapshot = new BackupSnapshot { Id = store.NextId(data.BackupSnapshots.Select(item => item.Id)), TransferJobId = job.Id, Token = Guid.NewGuid().ToString("N"), CreateDate = now };
                data.BackupSnapshots.Add(snapshot);
            }
            snapshot.TaskId = task.Id;
            snapshot.Method = BackupMethod.ProxmoxNative;
            snapshot.State = "Completed";
            snapshot.RootPath = result.Destination;
            snapshot.ManifestPath = JsonSerializer.Serialize(result.Snapshots);
            snapshot.FileCount = result.Snapshots.Count;
            snapshot.TotalBytes = result.TotalBytes;
            snapshot.StoredBytes = result.TotalBytes;
            snapshot.UpdateDate = now;
            var currentJob = data.TransferJobs.First(item => item.Id == job.Id);
            currentJob.Method = BackupMethod.ProxmoxNative;
            currentJob.SnapshotId = snapshot.Id;
            currentJob.SourceBytes = result.TotalBytes;
            currentJob.StoredBytes = result.TotalBytes;
            currentJob.UpdateDate = now;
        });
    }

    private async Task ExecuteReverseIncrementalAsync(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        TransferJob job,
        string route,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        var repositoryKey = incrementalRepository.BuildRepositoryKey(task, target, targetInstance);
        var previous = await incrementalRepository.LoadPreviousManifestAsync(task, target, targetInstance, cancellationToken);
        var baseline = task.Method == BackupMethod.Differential
            ? await incrementalRepository.LoadBaselineManifestAsync(task, target, targetInstance, cancellationToken)
            : null;
        var comparison = task.Method == BackupMethod.Differential ? baseline : previous;

        AppendStep(
            job.Id,
            "Quelle",
            "Started",
            $"Quelle wird mit {task.ChunkSizeMiB} MiB großen SHA-256-Blöcken katalogisiert.",
            sourceInstance.Name,
            source.Location);
        var selectedPaths = SourceSelection.Parse(task.SourceSelectionJson);

        IncrementalSourcePreparation preparation;
        if (sourceInstance.Role == InstanceRole.Secondary)
        {
            preparation = await PrepareIncrementalFromSecondaryAsync(task, source, sourceInstance, job, repositoryKey, cancellationToken);
        }
        else
        {
            preparation = await incrementalSources.PrepareAsync(
                source,
                store.GetSmbCredential(source.Id),
                task.Token,
                transferId,
                task.ChunkSizeMiB,
                cancellationToken,
                selectedPaths);
            preparation.Manifest.Method = task.Method;
            preparation.Manifest.ParentSnapshotToken = previous?.SnapshotToken ?? "";
            preparation.Manifest.BaselineSnapshotToken = baseline?.SnapshotToken ?? comparison?.SnapshotToken ?? preparation.Manifest.SnapshotToken;
            preparation.Manifest.ChainDepth = previous is null ? 0 : previous.ChainDepth + 1;
            incrementalSources.ApplyPreviousManifest(preparation.Manifest, comparison, repositoryKey);
            if (task.Method == BackupMethod.Differential)
                IncrementalSourceService.MarkChunksNeededForTransition(preparation.Manifest, previous);
            await IncrementalManifestJson.WriteAsync(preparation.ManifestPath, preparation.Manifest, cancellationToken);
        }

        var manifest = preparation.Manifest;
        // The scan checks this itself; a Secondary with an older version of MatBu does not.
        if (selectedPaths.Count > 0 && manifest.Files.Count == 0) throw SourceSelection.NothingFound(selectedPaths);
        MarkJob(job.Id, "Running", manifest.StoredBytes, manifest.TotalBytes, preparation.WorkingDirectory, speed: 0);
        AppendStep(
            job.Id,
            "Quelle",
            "Completed",
            $"{manifest.Files.Count:N0} Dateien katalogisiert: {manifest.TotalBytes:N0} Bytes logisch, {manifest.StoredBytes:N0} Bytes geändert, {manifest.ReusedBytes:N0} Bytes wiederverwendet.",
            sourceInstance.Name,
            preparation.ManifestPath,
            manifest.StoredBytes,
            manifest.TotalBytes);

        AppendStep(
            job.Id,
            BackupMethodPolicy.Label(task.Method),
            "Started",
            "Geänderte Blöcke werden geprüft und der neue Plain-Current-Stand atomar veröffentlicht.",
            targetInstance.Name,
            target.Location,
            0,
            manifest.StoredBytes);

        IncrementalApplyResult result;
        if (targetInstance.Role == InstanceRole.Secondary)
        {
            result = await ApplyIncrementalOnSecondaryAsync(task, target, targetInstance, job, manifest, repositoryKey, cancellationToken);
            await incrementalRepository.SaveCatalogAndRecordAsync(task, job, manifest, result, cancellationToken);
        }
        else
        {
            result = await incrementalRepository.ApplyAsync(
                task,
                target,
                job,
                manifest,
                previous,
                store.GetSmbCredential(target.Id),
                cancellationToken);
        }

        Complete(job.Id, result.TotalBytes, result.Destination, checkpoint: result.RepositoryManifestPath);
        await ApplyRetentionSafelyAsync(task, target, targetInstance, job.Id, cancellationToken);
        AppendStep(
            job.Id,
            BackupMethodPolicy.Label(task.Method),
            "Completed",
            $"Plain Current aktualisiert. Übertragen/gespeichert: {result.StoredBytes:N0} Bytes; wiederverwendet: {result.ReusedBytes:N0} Bytes.",
            targetInstance.Name,
            result.Destination,
            result.TotalBytes,
            result.TotalBytes);
        AppendStep(
            job.Id,
            "Abschluss",
            "Completed",
            $"{BackupMethodPolicy.Label(task.Method)}-Backup erfolgreich. Weg: {route}. Snapshot {manifest.SnapshotToken}.",
            $"{sourceInstance.Name} → {targetInstance.Name}",
            result.Destination,
            result.TotalBytes,
            result.TotalBytes);
        TryDeleteDirectory(preparation.WorkingDirectory);
    }

    private async Task<IncrementalSourcePreparation> PrepareIncrementalFromSecondaryAsync(
        BackupTask task,
        BackupObject source,
        MatBuInstance instance,
        TransferJob job,
        string repositoryKey,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        var credential = store.GetSmbCredential(source.Id);
        var request = new GatewaySourceRequest(transferId, source.Kind, source.Location, credential?.Username, credential?.Password, IncludedPaths: SourceSelection.Parse(task.SourceSelectionJson));
        var payload = new IncrementalSourceCommandPayload(task.Id, task.Token, task.ChunkSizeMiB, request, job.Id, repositoryKey, task.Method);
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.PrepareIncrementalSource, transferId, payload);
        AppendStep(
            job.Id,
            "Gateway",
            "Queued",
            $"Incremental-Scan #{commandId} wurde für '{instance.Name}' bereitgestellt; nur fehlende SHA-256-Chunks werden zur Primary gesendet.",
            instance.Name,
            source.Location);
        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte die Incremental-Quelle nicht vorbereiten." : command.Error);

        var manifestPath = incrementalSources.ManifestPath(transferId);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("Die Secondary meldete Erfolg, aber das Incremental-Manifest fehlt auf der Primary.", manifestPath);
        var manifest = await IncrementalManifestJson.ReadAsync(manifestPath, cancellationToken);
        await incrementalSources.VerifyChangedChunksAsync(manifest, transferId, cancellationToken);
        AppendStep(
            job.Id,
            "Gateway",
            "Completed",
            $"Incremental-Scan #{commandId}: {manifest.StoredBytes:N0} geänderte Bytes wurden hashgeprüft empfangen.",
            $"{instance.Name} → Primary",
            incrementalSources.TransferDirectory(transferId),
            manifest.StoredBytes,
            manifest.TotalBytes);
        return new IncrementalSourcePreparation(
            manifest,
            incrementalSources.TransferDirectory(transferId),
            incrementalSources.ChunkDirectory(transferId),
            manifestPath);
    }

    private async Task<IncrementalApplyResult> ApplyIncrementalOnSecondaryAsync(
        BackupTask task,
        BackupObject target,
        MatBuInstance instance,
        TransferJob job,
        IncrementalBackupManifest manifest,
        string repositoryKey,
        CancellationToken cancellationToken)
    {
        var credential = store.GetSmbCredential(target.Id);
        var targetRequest = new GatewayTargetRequest(task.Id, target.Kind, target.Location, credential?.Username, credential?.Password);
        var payload = new IncrementalTargetCommandPayload(task.Id, task.Token, targetRequest, job.Id, repositoryKey);
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.ApplyIncrementalTarget, job.TransferId, payload);
        AppendStep(
            job.Id,
            "Gateway",
            "Queued",
            $"Incremental-Apply #{commandId} wurde für '{instance.Name}' bereitgestellt; die Secondary holt nur geänderte Chunks ausgehend ab.",
            instance.Name,
            target.Location,
            0,
            manifest.StoredBytes);
        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte Plain Current nicht aktualisieren." : command.Error);
        var result = JsonSerializer.Deserialize<IncrementalApplyResult>(command.ResultJson, IncrementalManifestJson.Options);
        if (result is null) throw new InvalidDataException("Die Secondary lieferte kein Incremental-Ergebnis.");
        AppendStep(
            job.Id,
            "Gateway",
            "Completed",
            $"Incremental-Apply #{commandId} abgeschlossen; Plain Current liegt auf '{instance.Name}'.",
            $"Primary → {instance.Name}",
            result.Destination,
            result.TotalBytes,
            result.TotalBytes);
        return result;
    }

    private async Task ExecuteStreamedFullOnSameSecondaryAsync(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance instance,
        TransferJob job,
        string route,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        var sourceCredential = store.GetSmbCredential(source.Id);
        var targetCredential = store.GetSmbCredential(target.Id);
        var sourceRequest = new GatewaySourceRequest(
            transferId,
            source.Kind,
            source.Location,
            sourceCredential?.Username,
            sourceCredential?.Password,
            Compression: job.Compression,
            IncludedPaths: SourceSelection.Parse(job.SourceSelectionJson));
        var targetRequest = new GatewayTargetRequest(
            task.Id,
            target.Kind,
            target.Location,
            targetCredential?.Username,
            targetCredential?.Password,
            task.Compression,
            Obsolete: FindObsoleteTransfers(job));
        var payload = new SecondaryLocalStreamingPayload(sourceRequest, targetRequest, job.Id, BackupConsistencySettings.FromTask(task));

        AppendStep(job.Id, "Streaming", "Started", "Die Secondary liest die Quelle und schreibt jeden fertigen Block direkt ins Ziel; die Primary koordiniert und protokolliert.", instance.Name, target.Location);
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.StreamSourceToTarget, transferId, payload);
        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte die lokale Streaming-Pipeline nicht abschliessen." : command.Error);

        var result = JsonSerializer.Deserialize<SecondaryLocalStreamingResult>(command.ResultJson)
            ?? throw new InvalidDataException("Die Secondary lieferte kein Streaming-Ergebnis.");
        CompleteStreamedJob(job.Id, result.Metrics.SourceBytes, result.Metrics.StoredBytes, result.Destination, result.Metrics.Sha256);
        AppendStep(job.Id, "Quelle", "Completed", $"{result.Metrics.SourceBytes:N0} Bytes auf '{instance.Name}' gelesen.", instance.Name, source.Location, result.Metrics.SourceBytes, result.Metrics.SourceBytes);
        AppendStep(job.Id, "Ziel", "Completed", $"{result.Metrics.StoredBytes:N0} Bytes waehrend der Quellaufnahme nach '{result.Destination}' geschrieben.", instance.Name, result.Destination, result.Metrics.StoredBytes, result.Metrics.StoredBytes);
        await ApplyRetentionSafelyAsync(task, target, instance, job.Id, cancellationToken);
        AppendStep(job.Id, "Abschluss", "Completed", $"Streaming-Backup erfolgreich. Weg: {route}. Tatsaechliches Ziel: {result.Destination}.", instance.Name, result.Destination, result.Metrics.StoredBytes, result.Metrics.StoredBytes);
    }

    private async Task ExecuteStreamedFullAcrossSecondariesAsync(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        TransferJob job,
        string route,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        var sourceCredential = store.GetSmbCredential(source.Id);
        var targetCredential = store.GetSmbCredential(target.Id);
        var sourceRequest = new GatewaySourceRequest(
            transferId,
            source.Kind,
            source.Location,
            sourceCredential?.Username,
            sourceCredential?.Password,
            Compression: job.Compression,
            IncludedPaths: SourceSelection.Parse(job.SourceSelectionJson));
        var targetRequest = new GatewayTargetRequest(
            task.Id,
            target.Kind,
            target.Location,
            targetCredential?.Username,
            targetCredential?.Password,
            task.Compression,
            Obsolete: FindObsoleteTransfers(job));

        // The archive of an earlier attempt may still lie here. With its checksum the target would take it before the source has said whether it is still the same.
        store.UpdateJob(job.Id, current => current.ArchiveSha256 = "");
        AppendStep(job.Id, "Streaming", "Started", "Quelle, Primary-Relay und Ziel laufen als gemeinsame Pipeline mit fortsetzbaren Checkpoints.", $"{sourceInstance.Name} -> Primary -> {targetInstance.Name}", target.Location);
        var targetCommandId = commands.Queue(targetInstance.Id, SecondaryCommandKind.ImportStreamingTarget, transferId, new SecondaryStreamingImportPayload(targetRequest, job.Id));
        var sourceCommandId = commands.Queue(sourceInstance.Id, SecondaryCommandKind.ExportSource, transferId, new SecondaryExportPayload(sourceRequest, job.Id, BackupConsistencySettings.FromTask(task)));
        AppendStep(job.Id, "Gateway", "Queued", $"Source-Kommando #{sourceCommandId} und Target-Kommando #{targetCommandId} wurden parallel bereitgestellt.", $"{sourceInstance.Name} -> {targetInstance.Name}", transferId);

        var sourceCommand = await commands.WaitForCompletionAsync(sourceCommandId, cancellationToken);
        if (sourceCommand.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(sourceCommand.Error) ? "Die Source-Secondary konnte den Stream nicht bereitstellen." : sourceCommand.Error);
        var targetCommand = await commands.WaitForCompletionAsync(targetCommandId, cancellationToken);
        if (targetCommand.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(targetCommand.Error) ? "Die Target-Secondary konnte den Stream nicht schreiben." : targetCommand.Error);

        var metrics = JsonSerializer.Deserialize<GatewayArchiveMetrics>(sourceCommand.ResultJson)
            ?? new GatewayArchiveMetrics(0, sourceCommand.BytesTransferred);
        var destination = string.IsNullOrWhiteSpace(targetCommand.ResultJson)
            ? target.Location
            : JsonSerializer.Deserialize<string>(targetCommand.ResultJson) ?? targetCommand.ResultJson.Trim('"');
        var total = metrics.StoredBytes > 0 ? metrics.StoredBytes : Math.Max(sourceCommand.BytesTransferred, targetCommand.BytesTransferred);
        CompleteStreamedJob(job.Id, metrics.SourceBytes, total, destination, metrics.Sha256);

        AppendStep(job.Id, "Quelle", "Completed", $"{metrics.SourceBytes:N0} Bytes auf '{sourceInstance.Name}' gelesen.", sourceInstance.Name, source.Location, metrics.SourceBytes, metrics.SourceBytes);
        AppendStep(job.Id, "Gateway", "Completed", $"{total:N0} Bytes firewall-freundlich ueber die Primary weitergeleitet.", $"{sourceInstance.Name} -> Primary -> {targetInstance.Name}", transferId, total, total);
        AppendStep(job.Id, "Ziel", "Completed", $"{total:N0} Bytes fortlaufend nach '{destination}' geschrieben.", targetInstance.Name, destination, total, total);
        MarkTask(task.Id, "Gesichert");
        await ApplyRetentionSafelyAsync(task, target, targetInstance, job.Id, cancellationToken);
        AppendStep(job.Id, "Abschluss", "Completed", $"Streaming-Backup erfolgreich. Weg: {route}. Tatsaechliches Ziel: {destination}.", $"{sourceInstance.Name} -> {targetInstance.Name}", destination, total, total);
        transfers.CleanupSourceArtifacts(transferId);
    }

    private async Task ExecuteStreamedFullFromSecondaryAsync(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        TransferJob job,
        string route,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        // A retry reuses the same job and transfer. What already arrived stays: the Secondary archives the source again and continues behind it
        // only if the beginning of the new archive is identical (GatewayTransferService.CheckResumeAsync), else the target starts from 0.
        var credential = store.GetSmbCredential(source.Id);
        var request = new GatewaySourceRequest(
            transferId,
            source.Kind,
            source.Location,
            credential?.Username,
            credential?.Password,
            Compression: job.Compression,
            IncludedPaths: SourceSelection.Parse(job.SourceSelectionJson));
        var consistency = BackupConsistencySettings.FromTask(task);

        AppendStep(job.Id, "Streaming", "Started", "Quelle lesen, zur Primary uebertragen und ins Ziel schreiben laufen als gemeinsame Pipeline.", $"{sourceInstance.Name} -> {targetInstance.Name}", target.Location);
        AppendStep(job.Id, "Quelle", "Started", $"Quell-Object '{source.Name}' wird auf '{sourceInstance.Name}' fortlaufend archiviert.", sourceInstance.Name, source.Location);
        AppendStep(job.Id, "Ziel", "Started", $"Eintreffende Bloecke werden sofort in '{target.Name}' geschrieben.", targetInstance.Name, target.Location);

        var commandId = commands.Queue(sourceInstance.Id, SecondaryCommandKind.ExportSource, transferId, new SecondaryExportPayload(request, job.Id, consistency));
        AppendStep(job.Id, "Gateway", "Queued", $"Streaming-Kommando #{commandId} wurde ueber die ausgehende Secondary-Verbindung bereitgestellt.", sourceInstance.Name, source.Location);
        if (job.ConsistencyMode != BackupConsistencyMode.None)
            AppendStep(job.Id, "Konsistenz", "Queued", $"Konsistenzmodus {ConsistencyLabel(job.ConsistencyMode)} wird direkt um die Quellaufnahme ausgefuehrt.", sourceInstance.Name, job.ConsistencyContainerNames);

        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte die Streaming-Pipeline nicht abschliessen." : command.Error);

        var metrics = JsonSerializer.Deserialize<GatewayArchiveMetrics>(command.ResultJson)
            ?? new GatewayArchiveMetrics(0, command.BytesTransferred);
        var completed = ReadJob(job.Id);
        var total = metrics.StoredBytes > 0 ? metrics.StoredBytes : Math.Max(completed.BytesTransferred, command.BytesTransferred);
        var destination = string.IsNullOrWhiteSpace(completed.ResolvedDestination) ? target.Location : completed.ResolvedDestination;
        CompleteStreamedJob(job.Id, metrics.SourceBytes, total, destination, metrics.Sha256);

        if (job.ConsistencyMode != BackupConsistencyMode.None)
            AppendStep(job.Id, "Konsistenz", "Completed", "Die Secondary hat die Anwendung nach der fortlaufenden Quellaufnahme wieder freigegeben.", sourceInstance.Name, job.ConsistencyContainerNames);
        AppendStep(job.Id, "Quelle", "Completed", $"{metrics.SourceBytes:N0} Bytes gelesen und fortlaufend archiviert.", sourceInstance.Name, source.Location, metrics.SourceBytes, metrics.SourceBytes);
        AppendStep(job.Id, "Gateway", "Completed", $"{total:N0} Bytes uebertragen; kein vollstaendiges Vorab-Archiv war erforderlich.", $"{sourceInstance.Name} -> Primary", transferId, total, total);
        AppendStep(job.Id, "Ziel", "Completed", $"{total:N0} Bytes wurden waehrend der Uebertragung nach '{destination}' geschrieben.", targetInstance.Name, destination, total, total);

        await ApplyRetentionSafelyAsync(task, target, targetInstance, job.Id, cancellationToken);
        AppendStep(job.Id, "Abschluss", "Completed", $"Streaming-Backup erfolgreich. Weg: {route}. Tatsaechliches Ziel: {destination}.", $"{sourceInstance.Name} -> {targetInstance.Name}", destination, total, total);
        transfers.CleanupSourceArtifacts(transferId);
    }

    private void CompleteStreamedJob(long jobId, long read, long transferred, string destination, string sha256)
    {
        store.UpdateRun(jobId, (job, task) =>
        {
            EndTask(task, "Gesichert");
            job.State = "Completed";
            job.Phase = JobPhase.Completed;
            job.BytesRead = read;
            job.BytesTransferred = transferred;
            job.BytesWritten = transferred;
            job.TotalBytes = transferred;
            job.SourceBytes = read;
            job.StoredBytes = transferred;
            job.EstimatedStoredBytes = transferred;
            job.ReadSpeedBytesPerSecond = 0;
            job.SpeedBytesPerSecond = 0;
            job.WriteSpeedBytesPerSecond = 0;
            job.CheckpointPath = destination;
            job.ResolvedDestination = destination;
            if (ArchiveIntegrity.IsSha256(sha256)) job.ArchiveSha256 = sha256.ToLowerInvariant();
            job.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>The archive of the source in the cache, with the length and the SHA-256 it was built with.</summary>
    private async Task<(long Length, string Sha256)> EnsureSourceArchiveAsync(
        BackupTask task,
        BackupObject source,
        MatBuInstance sourceInstance,
        TransferJob job,
        string cachePath,
        string partialPath,
        CancellationToken cancellationToken)
    {
        if (File.Exists(cachePath))
        {
            // After a power failure it can have its name without its content.
            MarkPhase(job.Id, JobPhase.Integrity);
            var built = store.FindJob(job.Id)!;
            var cachedLength = new FileInfo(cachePath).Length;
            if (cachedLength == built.StoredBytes && ArchiveIntegrity.IsSha256(built.ArchiveSha256) &&
                await ArchiveIntegrity.ComputeSha256Async(cachePath, cancellationToken) == built.ArchiveSha256)
            {
                AppendStep(job.Id, "Quelle", "Resumed", "Vorhandenes Quellarchiv wird als Checkpoint wiederverwendet.", "Primary", cachePath, cachedLength, cachedLength);
                return (cachedLength, built.ArchiveSha256);
            }
            AppendStep(job.Id, "Quelle", "Info", "Das Archiv im Zwischenspeicher ist unvollständig. Die Quelle wird noch einmal gelesen.", "Primary", cachePath);
            File.Delete(cachePath);
        }

        AppendStep(
            job.Id,
            "Quelle",
            "Started",
            $"Quell-Object '{source.Name}' wird auf Instanz '{sourceInstance.Name}' archiviert.",
            sourceInstance.Name,
            source.Location);

        if (sourceInstance.Role == InstanceRole.Secondary)
        {
            await DownloadFromSecondaryAsync(task, source, sourceInstance, job, partialPath, cancellationToken);
            var secondarySha256 = await ArchiveIntegrity.ComputeSha256Async(partialPath, cancellationToken);
            MarkArchiveIntegrity(job.Id, secondarySha256);
            File.Move(partialPath, cachePath, overwrite: true);
            var secondaryLength = new FileInfo(cachePath).Length;
            AppendStep(
                job.Id,
                "Quelle",
                "Completed",
                $"Quellarchiv wurde auf '{sourceInstance.Name}' erstellt und zur Primary übertragen.",
                $"{sourceInstance.Name} → Primary",
                cachePath,
                secondaryLength,
                secondaryLength);
            return (secondaryLength, secondarySha256);
        }

        TryDelete(partialPath);
        var buildingPath = partialPath + ".building";
        TryDelete(buildingPath);
        var result = await CreateLocalSourceArchiveAsync(task, source, sourceInstance, job, buildingPath, cancellationToken);
        MarkArchiveMetrics(job.Id, result.SourceBytes, result.StoredBytes);
        MarkArchiveIntegrity(job.Id, result.Sha256);
        File.Move(buildingPath, cachePath, overwrite: true);
        AppendStep(job.Id, "Quelle", "Completed", "Quellarchiv wurde auf der Primary erstellt.", sourceInstance.Name, cachePath, result.StoredBytes, result.StoredBytes);
        return (result.StoredBytes, result.Sha256);
    }

    private async Task DownloadFromSecondaryAsync(
        BackupTask task,
        BackupObject source,
        MatBuInstance instance,
        TransferJob job,
        string partialPath,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        var credential = store.GetSmbCredential(source.Id);
        var request = new GatewaySourceRequest(transferId, source.Kind, source.Location, credential?.Username, credential?.Password, Compression: job.Compression, IncludedPaths: SourceSelection.Parse(job.SourceSelectionJson));
        var consistency = BackupConsistencySettings.FromTask(task);
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.ExportSource, transferId, new SecondaryExportPayload(request, job.Id, consistency));
        AppendStep(
            job.Id,
            "Gateway",
            "Queued",
            $"Export-Kommando #{commandId} wurde für Secondary '{instance.Name}' bereitgestellt. Die Secondary holt es über ihre ausgehende Verbindung ab.",
            instance.Name,
            source.Location);
        if (job.ConsistencyMode != BackupConsistencyMode.None)
            AppendStep(job.Id, "Konsistenz", "Queued", $"Konsistenzmodus {ConsistencyLabel(job.ConsistencyMode)} wird auf Secondary '{instance.Name}' direkt um die Quellaufnahme ausgeführt.", instance.Name, job.ConsistencyContainerNames);

        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte die Quelle nicht exportieren." : command.Error);
        if (job.ConsistencyMode != BackupConsistencyMode.None)
            AppendStep(job.Id, "Konsistenz", "Completed", "Die Secondary hat die Anwendung nach der Quellaufnahme wieder freigegeben.", instance.Name, job.ConsistencyContainerNames);

        var metrics = JsonSerializer.Deserialize<GatewayArchiveMetrics>(command.ResultJson);

        var incoming = Path.Combine(archiveService.CacheDirectory, $"gateway-source-{transferId}.tar");
        if (!File.Exists(incoming))
            throw new FileNotFoundException("Die Secondary meldete Erfolg, aber das Source-Archiv fehlt auf der Primary.", incoming);
        TryDelete(partialPath);
        File.Move(incoming, partialPath, overwrite: true);
        var length = new FileInfo(partialPath).Length;
        MarkArchiveMetrics(job.Id, metrics?.SourceBytes ?? 0, metrics?.StoredBytes ?? length);
        MarkJob(job.Id, "Running", length, length, partialPath, speed: command.SpeedBytesPerSecond);
        AppendStep(
            job.Id,
            "Gateway",
            "Completed",
            $"Secondary-Kommando #{commandId} abgeschlossen; {length:N0} Bytes wurden zur Primary übertragen.",
            $"{instance.Name} → Primary",
            partialPath,
            length,
            length);
    }

    private async Task<string> StoreOnPrimaryAsync(
        BackupTask task,
        BackupObject target,
        TransferJob job,
        string archivePath,
        long totalBytes,
        string archiveSha256,
        CancellationToken cancellationToken)
    {
        if (target.Kind == ObjectKind.LocalFolder)
        {
            Directory.CreateDirectory(target.Location);
            var destination = Path.Combine(target.Location, $"task-{task.Id}-{job.Id}{ArchiveExtension(task.Compression)}");
            await CopyFileResumableAsync(archivePath, destination, job.Id, totalBytes, archiveSha256, cancellationToken);
            return destination;
        }

        if (target.Kind == ObjectKind.Smb)
        {
            var fileName = $"task-{task.Id}-{job.Id}{ArchiveExtension(task.Compression)}";
            await smbClient.UploadFileAsync(target.Location, archivePath, fileName, store.GetSmbCredential(target.Id), cancellationToken, archiveSha256);
            var destination = $"{target.Location.TrimEnd('\\', '/')}/{fileName}";
            MarkJob(job.Id, "Running", totalBytes, totalBytes, destination, speed: 0);
            return destination;
        }

        throw new InvalidOperationException($"Der Ziel-Object-Typ {target.Kind} wird auf der Primary noch nicht unterstützt.");
    }

    private async Task<string> UploadToSecondaryAsync(
        BackupTask task,
        BackupObject target,
        MatBuInstance instance,
        TransferJob job,
        string archivePath,
        long totalBytes,
        string archiveSha256,
        CancellationToken cancellationToken)
    {
        var transferId = EnsureTransferId(job);
        var credential = target.Kind == ObjectKind.Smb ? store.GetSmbCredential(target.Id) : null;
        var targetRequest = new GatewayTargetRequest(task.Id, target.Kind, target.Location, credential?.Username, credential?.Password, task.Compression, archiveSha256, FindObsoleteTransfers(job));
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.ImportTarget, transferId, new SecondaryImportPayload(targetRequest, job.Id, totalBytes, archiveSha256));
        AppendStep(
            job.Id,
            "Gateway",
            "Queued",
            $"Import-Kommando #{commandId} wurde für Secondary '{instance.Name}' bereitgestellt. Die Secondary lädt das Archiv über ihre ausgehende Verbindung.",
            instance.Name,
            target.Location,
            0,
            totalBytes);

        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed")
            throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte das Ziel nicht schreiben." : command.Error);

        var destination = string.IsNullOrWhiteSpace(command.ResultJson)
            ? $"Secondary: {target.Location}"
            : JsonSerializer.Deserialize<string>(command.ResultJson) ?? command.ResultJson.Trim('"');
        AppendStep(
            job.Id,
            "Gateway",
            "Completed",
            $"Secondary-Kommando #{commandId} abgeschlossen; Archiv wurde von der Primary an '{instance.Name}' übertragen.",
            $"Primary → {instance.Name}",
            destination,
            totalBytes,
            totalBytes);
        return destination;
    }

    private JobStartResult StartOrResumeJob(
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        string? waitingPhase = null)
    {
        long id = 0;
        var (resumed, hasWaited) = (false, false);
        TransferJob? replaced = null;
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            // The source may have started this job itself before.
            var previous = data.TransferJobs
                .Where(job => job.TaskId == task.Id)
                .OrderByDescending(job => job.Id)
                .AsEnumerable()
                .Where(job => !SourceJobs.IsFromSource(job))
                .FirstOrDefault();
            var isFurtherAttempt = false;
            if (data.Tasks.FirstOrDefault(item => item.Id == task.Id) is { } planned)
                (isFurtherAttempt, planned.NextRetryDate, planned.State, planned.UpdateDate) = (planned.NextRetryDate is not null, null, waitingPhase is null ? "Läuft" : "Geplant", now);
            hasWaited = previous?.State == "Queued";
            if (hasWaited && !isFurtherAttempt && waitingPhase is null && BackupScheduler.StartsAnew(task, source.Kind) && now - previous!.UpdateDate > TimeSpan.FromDays(1))
            {
                // The guests it saved before it had to wait are due again. Counted from there and not from its start: a first backup may take days itself.
                (previous.State, previous.Phase, previous.Error, previous.UpdateDate) = ("Abgebrochen", JobPhase.Cancelled, "Der Standort war lange nicht erreichbar; ein neuer Lauf sichert alle Gäste.", now);
                hasWaited = false;
            }
            // What it has collected is the content the job had then, packed as it was then: stored now it would be the wrong version, or one that nobody can unpack.
            if (previous?.State is "Queued" or "Fehler" or "Running" && task.Method != BackupMethod.Deduplicated && !ReadsTheSame(previous!, task, source))
            {
                replaced = previous!;
                if (hasWaited) (previous!.State, previous.Phase, previous.Error, previous.UpdateDate) = ("Abgebrochen", JobPhase.Cancelled, "Der Job wurde inzwischen geändert; ein neuer Lauf liest die Quelle noch einmal.", now);
                foreach (var command in data.SecondaryCommands.Where(command => command.TransferId == previous!.TransferId && command.State is "Queued" or "Running"))
                    (command.State, command.CancelRequested, command.UpdateDate) = ("Cancelled", true, now);
                hasWaited = false;
            }
            // "Running" is one whose end could not be written.
            else if (previous is not null && !string.IsNullOrWhiteSpace(previous.TransferId) &&
                (hasWaited || previous.State is "Fehler" or "Running" && (isFurtherAttempt || !BackupScheduler.StartsAnew(task, source.Kind))))
            {
                id = previous.Id;
                resumed = true;
                // A new start has all its attempts, also when it goes on with a run that has used up its own; waiting was none.
                if (!hasWaited) previous.Attempt = isFurtherAttempt ? Math.Max(1, previous.Attempt) + 1 : 1;
                previous.State = "Running";
                previous.Phase = JobPhase.Preparing;
                previous.Error = "";
                previous.UpdateDate = now;
                ApplyRouteSnapshot(previous, task, source, target, sourceInstance, targetInstance, JobLabelSnapshots.Create(data, task.Id));
                if (waitingPhase is not null) MarkWaiting(previous, waitingPhase, now);
                return;
            }
            if (previous?.State == "Running") (previous.State, previous.Phase) = ("Fehler", JobPhase.Failed);

            id = store.NextId(data.TransferJobs.Select(job => job.Id));
            var job = new TransferJob
            {
                Id = id,
                TaskId = task.Id,
                TransferId = Guid.NewGuid().ToString("N"),
                Attempt = 1,
                State = "Running",
                CreateDate = now,
                UpdateDate = now
            };
            ApplyRouteSnapshot(job, task, source, target, sourceInstance, targetInstance, JobLabelSnapshots.Create(data, task.Id));
            if (waitingPhase is not null) MarkWaiting(job, waitingPhase, now);
            data.TransferJobs.Add(job);
        });
        return new JobStartResult(id, resumed, hasWaited, replaced);
    }

    private static bool ReadsTheSame(TransferJob run, BackupTask task, BackupObject source) =>
        run.SourceObjectId == source.Id && run.SourceInstanceId == source.InstanceId && run.SourceLocation == source.Location &&
        run.SourceSelectionJson == task.SourceSelectionJson && run.Compression == CompressionOf(task);

    private static BackupCompression CompressionOf(BackupTask task) => task.Method == BackupMethod.Full ? task.Compression : BackupCompression.None;

    private static void ApplyRouteSnapshot(
        TransferJob job,
        BackupTask task,
        BackupObject source,
        BackupObject target,
        MatBuInstance sourceInstance,
        MatBuInstance targetInstance,
        string labelSnapshotJson)
    {
        job.TaskName = task.Name;
        job.LabelSnapshotJson = labelSnapshotJson;
        job.TaskToken = task.Token;
        job.Method = task.Method;
        job.Compression = CompressionOf(task);
        job.ConsistencyMode = task.ConsistencyMode;
        job.ConsistencyContainerNames = task.ConsistencyContainerNames;
        job.ConsistencyTimeoutSeconds = task.ConsistencyTimeoutSeconds;
        job.SourceSelectionJson = task.SourceSelectionJson;
        job.SourceObjectId = source.Id;
        job.SourceObjectName = source.Name;
        job.SourceObjectKind = source.Kind.ToString();
        job.SourceLocation = source.Location;
        job.SourceInstanceId = sourceInstance.Id;
        job.SourceInstanceName = sourceInstance.Name;
        job.TargetObjectId = target.Id;
        job.TargetObjectName = target.Name;
        job.TargetObjectKind = target.Kind.ToString();
        job.TargetLocation = target.Location;
        job.TargetInstanceId = targetInstance.Id;
        job.TargetInstanceName = targetInstance.Name;
    }

    private TransferJob ReadJob(long id) => store.FindJob(id) ?? throw new InvalidOperationException($"Job #{id} wurde gelöscht.");
    private string EnsureTransferId(TransferJob job) => ReadJob(job.Id).TransferId;

    private async Task<ArchiveCreationResult> CreateLocalSourceArchiveAsync(
        BackupTask task,
        BackupObject source,
        MatBuInstance sourceInstance,
        TransferJob job,
        string buildingPath,
        CancellationToken cancellationToken)
    {
        async Task<ArchiveCreationResult> CreateAsync() => await archiveService.CreateCompressedAsync(
            source,
            store.GetSmbCredential(source.Id),
            buildingPath,
            task.Compression,
            progress => MarkArchiveProgress(job.Id, progress, buildingPath),
            cancellationToken,
            SourceSelection.Parse(task.SourceSelectionJson));

        if (task.ConsistencyMode == BackupConsistencyMode.None) return await CreateAsync();

        var settings = BackupConsistencySettings.FromTask(task);
        AppendStep(job.Id, "Konsistenz", "Started", $"{ConsistencyLabel(task.ConsistencyMode)} wird vor der Quellaufnahme aktiviert.", sourceInstance.Name, task.ConsistencyContainerNames);
        MarkPhase(job.Id, JobPhase.ConsistencyPause);
        var lease = await dockerConsistency.BeginAsync(settings, cancellationToken);
        AppendStep(job.Id, "Konsistenz", "Active", "Anwendung ist für die konsistente Quellaufnahme vorbereitet.", sourceInstance.Name, task.ConsistencyContainerNames);
        try { return await CreateAsync(); }
        finally
        {
            try
            {
                await dockerConsistency.EndAsync(settings, lease, CancellationToken.None);
                AppendStep(job.Id, "Konsistenz", "Completed", "Anwendung wurde nach der Quellaufnahme wieder freigegeben.", sourceInstance.Name, task.ConsistencyContainerNames);
            }
            catch (Exception exception)
            {
                AppendStep(job.Id, "Konsistenz", "Failed", $"Freigabe nach der Quellaufnahme fehlgeschlagen: {exception.Message}", sourceInstance.Name, task.ConsistencyContainerNames);
                throw new InvalidOperationException("Die Anwendung konnte nach der Quellaufnahme nicht sicher freigegeben werden.", exception);
            }
        }
    }

    private static string ConsistencyLabel(BackupConsistencyMode mode) => mode switch
    {
        BackupConsistencyMode.DockerPause => "Docker Pause",
        BackupConsistencyMode.DockerExec => "Docker Pre-/Post-Hook",
        _ => "Crash-konsistente Aufnahme"
    };

    private void MarkTask(long taskId, string state)
    {
        store.UpdateTask(taskId, task =>
        {
            // CompleteStreamedJob has done it already.
            if (state == "Gesichert" && task.State != "Läuft") return;
            task.State = state;
            task.UpdateDate = DateTimeOffset.UtcNow;
            if (state is "Gesichert" or "Fehler" or "Abgebrochen")
            {
                task.LastRun = DateTimeOffset.UtcNow;
                task.NextRetryDate = null;
            }
        });
    }

    private void Complete(long jobId, long total, string destination, string? checkpoint = null, string taskState = "Gesichert") => store.UpdateRun(jobId, (job, task) =>
    {
        Apply(job, "Completed", total, total, checkpoint ?? destination, speed: 0, resolvedDestination: destination);
        EndTask(task, taskState);
    });

    private static void EndTask(BackupTask? task, string state)
    {
        if (task is null) return;
        var now = DateTimeOffset.UtcNow;
        (task.LastRun, task.UpdateDate) = (now, now);
        // Asked for again while it was running: that start is still to come.
        if (task.State != "Geplant") (task.State, task.NextRetryDate) = (state, null);
    }

    /// <summary>The runs that wait for a Secondary and that nobody wants any more: they were cancelled, or their job was deleted.</summary>
    internal List<TransferJob> FindUnwantedWaits()
    {
        var waiting = store.FindJobs("Queued");
        if (waiting.Count == 0) return waiting;
        var tasks = store.Query(data => data.Tasks.Select(task => task.Id).ToHashSet());
        return [.. waiting.Where(job => job.OwnerUserId == 0).Where(job => job.CancelRequested || !tasks.Contains(job.TaskId))];
    }

    private string CachePathOf(TransferJob job) => Path.Combine(archiveService.CacheDirectory, $"task-{job.TaskId}-{job.TransferId}.archive");

    internal async Task CancelJobAsync(TransferJob job)
    {
        var current = ReadJob(job.Id);
        var cachePath = CachePathOf(current);
        await RemoveTracesAsync(current);
        store.UpdateRun(job.Id, (stored, planned) =>
        {
            Apply(stored, "Abgebrochen", current.BytesTransferred, current.TotalBytes, cachePath, speed: 0);
            stored.CancelRequested = false;
            if (planned is null) return;
            var now = DateTimeOffset.UtcNow;
            (planned.State, planned.NextRetryDate, planned.LastRun, planned.UpdateDate) = ("Abgebrochen", null, now, now);
        });
        AppendStep(job.Id, "Abschluss", "Cancelled", TransferJobLogic.IsRestorable(current)
            ? "Backup wurde auf Benutzerwunsch abgebrochen. Die schon gesicherten Gäste bleiben erhalten."
            : "Backup wurde auf Benutzerwunsch abgebrochen; Teilartefakte wurden entfernt.", "Primary", cachePath);
        logger.LogInformation("Task {TaskId} ({TaskName}) job {JobId} was cancelled by the user", current.TaskId, current.TaskName, job.Id);
    }

    /// <summary>The runs since the last finished one: they were cancelled, or not continued because the job was changed. The Secondary removes what it has of them.</summary>
    private List<ObsoleteTransfer> FindObsoleteTransfers(TransferJob job) => store.Query(data => data.TransferJobs
        .Where(run => run.TaskId == job.TaskId && run.Id < job.Id).OrderByDescending(run => run.Id)
        .TakeWhile(run => run.State is "Abgebrochen" or "Fehler").Where(run => run.Method == BackupMethod.Full && Guid.TryParse(run.TransferId, out _))
        .Take(10).Select(run => new ObsoleteTransfer(run.TransferId, run.Compression)).ToList());

    /// <summary>What a run that nobody continues has left in the cache and at a target of the Primary. A Secondary is told with the next run.</summary>
    private async Task RemoveTracesAsync(TransferJob job)
    {
        if (Guid.TryParse(job.TransferId, out _))
        {
            try { await transfers.CancelTransferAsync(job.Id, job.TransferId, CancellationToken.None); }
            catch (Exception ex) { logger.LogWarning(ex, "Cancel cleanup of transfer artifacts failed for job {JobId}", job.Id); }
            TryDeleteDirectory(incrementalSources.TransferDirectory(job.TransferId));
        }
        TryDelete(CachePathOf(job));
        TryDelete(CachePathOf(job) + ".partial");
    }

    /// <summary>Plans the next attempt of a job whose run has failed, or none if it has used them all.</summary>
    internal static RetryScheduleResult PlanRetry(BackupTask? task, int attempt)
    {
        var currentAttempt = Math.Max(1, attempt);
        if (task is null) return new RetryScheduleResult(currentAttempt, 1, null);
        var maxAttempts = Math.Clamp(task.MaxRetryAttempts, 1, 20);
        if (currentAttempt >= maxAttempts)
        {
            EndTask(task, "Fehler");
            return new RetryScheduleResult(currentAttempt, maxAttempts, null);
        }

        var exponent = Math.Min(10, currentAttempt - 1);
        var delayMinutes = Math.Min(1440, Math.Clamp(task.RetryDelayMinutes, 1, 1440) * (1 << exponent));
        EndTask(task, BackupScheduler.RetryWaitingState);
        // Asked for again while it was running, it need not wait.
        task.NextRetryDate = task.State == "Geplant" ? task.UpdateDate : task.UpdateDate.AddMinutes(delayMinutes);
        return new RetryScheduleResult(currentAttempt, maxAttempts, task.NextRetryDate);
    }

    private void MarkJob(
        long jobId,
        string state,
        long bytes,
        long? total,
        string checkpoint,
        string? error = null,
        long? speed = null,
        string? resolvedDestination = null) => store.UpdateJob(jobId, job => Apply(job, state, bytes, total, checkpoint, error, speed, resolvedDestination));

    private static void Apply(TransferJob job, string state, long bytes, long? total, string checkpoint, string? error = null, long? speed = null, string? resolvedDestination = null)
    {
        job.State = state;
        job.Phase = state switch
        {
            "Completed" => JobPhase.Completed,
            "Fehler" or "Failed" => JobPhase.Failed,
            "Abgebrochen" => JobPhase.Cancelled,
            _ => job.Phase
        };
        job.BytesTransferred = bytes;
        if (total is not null) job.TotalBytes = total.Value;
        job.CheckpointPath = checkpoint;
        job.Error = error ?? job.Error;
        if (speed is not null) job.SpeedBytesPerSecond = speed.Value;
        if (!string.IsNullOrWhiteSpace(resolvedDestination)) job.ResolvedDestination = resolvedDestination;
        job.UpdateDate = DateTimeOffset.UtcNow;
    }

    private void MarkWriteProgress(long jobId, long written, long total, string checkpoint, long speed)
    {
        store.UpdateJob(jobId, job =>
        {
            job.State = "Running";
            job.Phase = JobPhase.Writing;
            job.BytesTransferred = written;
            if (total > 0) job.TotalBytes = total;
            job.BytesWritten = written;
            job.WriteSpeedBytesPerSecond = speed;
            job.SpeedBytesPerSecond = speed;
            job.CheckpointPath = checkpoint;
            job.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    private void MarkPhase(long jobId, string phase)
    {
        store.UpdateJob(jobId, job =>
        {
            job.Phase = phase;
            job.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    private void MarkArchiveProgress(long jobId, ArchiveProgress progress, string checkpoint)
    {
        store.UpdateJob(jobId, job =>
        {
            job.State = "Running";
            if (job.Phase != JobPhase.ReadPausedSlowTransfer) job.Phase = JobPhase.Reading;
            job.BytesTransferred = progress.SourceBytes;
            job.TotalBytes = progress.EstimatedSourceBytes;
            job.BytesRead = progress.SourceBytes;
            job.ReadSpeedBytesPerSecond = progress.SpeedBytesPerSecond;
            job.EstimatedSourceBytes = progress.EstimatedSourceBytes;
            job.SourceBytes = progress.SourceBytes;
            job.StoredBytes = progress.StoredBytes;
            job.EstimatedStoredBytes = progress.EstimatedStoredBytes;
            job.SpeedBytesPerSecond = progress.SpeedBytesPerSecond;
            job.CheckpointPath = checkpoint;
            job.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    private void MarkArchiveMetrics(long jobId, long sourceBytes, long storedBytes)
    {
        store.UpdateJob(jobId, job =>
        {
            job.SourceBytes = sourceBytes;
            job.StoredBytes = storedBytes;
            job.EstimatedStoredBytes = storedBytes;
            job.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    private void MarkArchiveIntegrity(long jobId, string sha256)
    {
        store.UpdateJob(jobId, job =>
        {
            job.ArchiveSha256 = sha256.ToLowerInvariant();
            job.UpdateDate = DateTimeOffset.UtcNow;
        });
    }

    private static string ArchiveExtension(BackupCompression compression) => compression == BackupCompression.None ? ".tar" : ".tar.br";

    private void AppendStep(
        long jobId,
        string stage,
        string state,
        string message,
        string instanceName,
        string location,
        long bytesTransferred = 0,
        long totalBytes = 0) =>
        store.AppendStep(jobId, stage, state, message, instanceName, location, bytesTransferred, totalBytes);

    private async Task ApplyRetentionSafelyAsync(
        BackupTask task,
        BackupObject target,
        MatBuInstance targetInstance,
        long jobId,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await retentionService.ApplyForTaskAsync(task, target, targetInstance, cancellationToken);
            AppendStep(jobId, "Retention", "Completed", result.Message, targetInstance.Name, target.Location);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppendStep(jobId, "Retention", "Warning", $"Backup ist vollständig, Retention konnte aber nicht abgeschlossen werden: {ex.Message}", targetInstance.Name, target.Location);
            logger.LogWarning(ex, "Retention for task {TaskId} failed after a successful backup", task.Id);
        }
    }

    private async Task CopyFileResumableAsync(
        string sourcePath,
        string destinationPath,
        long jobId,
        long totalBytes,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var partialPath = destinationPath + ".partial";
        if (File.Exists(destinationPath) && new FileInfo(destinationPath).Length == totalBytes)
        {
            try
            {
                await ArchiveIntegrity.ConfirmAsync(destinationPath, expectedSha256, cancellationToken);
                return;
            }
            catch (InvalidDataException) { File.Delete(destinationPath); }
        }
        var offset = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        if (offset > totalBytes)
        {
            File.Delete(partialPath);
            offset = 0;
        }
        var isContinued = offset > 0;

        var started = System.Diagnostics.Stopwatch.StartNew();
        await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var output = new FileStream(partialPath, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            input.Position = offset;
            var buffer = new byte[4 * 1024 * 1024];
            var window = new SpeedWindow();
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                offset += read;
                MarkWriteProgress(jobId, offset, totalBytes, partialPath, window.Sample(offset));
            }
            await output.FlushAsync(cancellationToken);
        }
        try { await ArchiveIntegrity.PublishAsync(partialPath, destinationPath, expectedSha256, cancellationToken); }
        catch (InvalidDataException) when (isContinued)
        {
            // What was there belonged to another archive, or never reached the disk. It is gone now: once more from the start.
            await CopyFileResumableAsync(sourcePath, destinationPath, jobId, totalBytes, expectedSha256, cancellationToken);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    /// <param name="Replaced">The run before this one, which was not continued because its job was changed.</param>
    private sealed record JobStartResult(long JobId, bool Resumed, bool HasWaited, TransferJob? Replaced);
    internal sealed record RetryScheduleResult(int Attempt, int MaxAttempts, DateTimeOffset? NextRetryDate);
}
