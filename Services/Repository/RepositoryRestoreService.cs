using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>
/// The versions of a repository for the restore explorer: folders, downloads, and restores that run in the background where their target is. Only the blocks that are
/// needed are read; no archive is put together first.
/// </summary>
public sealed class RepositoryRestoreService(
    PersistentStore store,
    RepositoryAccess repositories,
    RepositorySessionRegistry sessions,
    SecondaryCommandService commands,
    RestoreRunner runner,
    IHostApplicationLifetime lifetime,
    TransferSettingsStore transferSettings,
    ILogger<RepositoryRestoreService> logger)
{
    public const string RestoreInProxmox = "Eine VM oder ein Container wird in Proxmox wiederhergestellt: dort den Storage öffnen, unter „Backups“ die Version wählen und „Wiederherstellen“. Hier lassen sich einzelne Festplatten und die Konfiguration herunterladen.";

    /// <summary>Instead of the setting, which begins at two minutes; used only by tests.</summary>
    internal TimeSpan? StallWindow { get; set; }
    /// <summary>How long a restore that was cancelled gets to end; tests shorten it.</summary>
    internal TimeSpan CancelPatience { get; set; } = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<long, Task> _running = new();
    // The restores on the Primary that were left behind in a frozen target, by their destination.
    private readonly ConcurrentDictionary<string, Task> _hanging = new();

    /// <summary>The version holds guests of Proxmox, no files.</summary>
    public static bool IsOfProxmox(TransferJob version) => version.Method == BackupMethod.Deduplicated && version.SourceObjectKind == nameof(ObjectKind.Proxmox);

    // ---- Looking into a version ---------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<RestoreBrowserEntry>> BrowseAsync(TransferJob version, string folder, CancellationToken cancellationToken)
    {
        var guests = GuestsOf(version);
        if (guests.Count > 1 && folder.Length == 0)
            return [.. guests.Select(guest => new RestoreBrowserEntry(FolderOf(guest), FolderOf(guest), true, guest.TotalBytes, guest.CreateDate, null))];
        await using var opened = await OpenAsync(version, folder, cancellationToken);
        if (opened.Snapshot.Proxmox is { } proxmox)
            return [.. proxmox.Archives.Select(item => new RestoreBrowserEntry(ProxmoxExport.NameOf(item), opened.Prefix + item.Name, false, item.Size, opened.Snapshot.CreatedUtc, ProxmoxExport.Describe(item)))];
        if (folder.Length > 0 && await opened.Reader.FindAsync(opened.Snapshot.Manifest, folder, cancellationToken) is not { Type: EntryType.Folder })
            throw new InvalidOperationException("Diesen Ordner gibt es in der Backupversion nicht.");
        var entries = await opened.Reader.ListFolderAsync(opened.Snapshot.Manifest, folder, cancellationToken);
        // They look empty here, but nobody knows what was in them.
        var unread = opened.Snapshot.UnreadFolders is { } folders ? folders.ToHashSet(StringComparer.Ordinal) : [];
        return [.. entries.Select(entry => new RestoreBrowserEntry(entry.Name, entry.Path, entry.Type == EntryType.Folder, entry.Size, TimeOf(entry),
            NoteOf(entry) ?? (unread.Contains(entry.Path) ? "Konnte nicht gelesen werden, der Inhalt fehlt in dieser Version" : null)))];
    }

    /// <summary>A job that has Proxmox back up several guests makes a version of each; they are shown as folders ("vm-100").</summary>
    private List<BackupSnapshot> GuestsOf(TransferJob version) => store.Query(data => data.BackupSnapshots.Where(item => item.TransferJobId == version.Id && item.State != RepositoryRules.Expired).OrderBy(item => item.ManifestPath, StringComparer.Ordinal).ToList());

    private static string FolderOf(BackupSnapshot guest) => string.Join('-', guest.ManifestPath.Split('/')[^2..]);

    private static DateTimeOffset? TimeOf(ManifestEntry entry) => entry.Modified == 0 ? null : DateTimeOffset.UnixEpoch.AddTicks(entry.Modified / 100);

    private static string? NoteOf(ManifestEntry entry) => entry.Warning ?? entry.Type switch
    {
        EntryType.SymbolicLink => $"Link auf {entry.Link}",
        EntryType.HardLink => $"Dieselbe Datei wie {entry.Link}",
        EntryType.Pipe => "Pipe",
        EntryType.Device => "Gerätedatei",
        _ => null
    };

    public async Task<RestoreFileHandle> OpenFileAsync(TransferJob version, string path, long userId, CancellationToken cancellationToken)
    {
        // Stays open as long as the download runs.
        var opened = await OpenAsync(version, path, cancellationToken);
        try
        {
            var (content, length, name) = await FindContentAsync(opened, path[opened.Prefix.Length..], cancellationToken);
            store.AppendStep(version.Id, "Download", "Started", $"Datei '{path}' wird heruntergeladen.", version.TargetInstanceName, path, 0, length, userId);
            return new RestoreFileHandle(new ChunkStream(content, length, opened), name, length);
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
        }
    }

    private static async Task<(IAsyncEnumerable<ReadOnlyMemory<byte>> Content, long Length, string Name)> FindContentAsync(OpenVersion opened, string path, CancellationToken cancellationToken)
    {
        if (opened.Snapshot.Proxmox is { } proxmox)
        {
            var archive = proxmox.Archives.FirstOrDefault(item => item.Name == path) ?? throw new FileNotFoundException($"'{path}' gibt es in dieser Backupversion nicht.");
            return await ProxmoxExport.OpenAsync(archive, opened.Reader, cancellationToken);
        }
        var entry = await opened.Reader.FindAsync(opened.Snapshot.Manifest, path, cancellationToken);
        if (entry is { Type: EntryType.HardLink, Link: { } original }) entry = await opened.Reader.FindAsync(opened.Snapshot.Manifest, original, cancellationToken) is { } file ? file with { Folder = entry.Folder, Name = entry.Name } : null;
        if (entry is null) throw new FileNotFoundException($"Die Datei '{path}' wurde in dieser Backupversion nicht gefunden.");
        if (entry.Type != EntryType.File) throw new InvalidOperationException("Der ausgewählte Eintrag ist keine Datei.");
        if (EntryWarnings.IsWithoutContent(entry)) throw new InvalidOperationException(entry.Warning ?? "Der Inhalt dieser Datei fehlt in der Backupversion.");
        return (opened.Reader.ReadFileAsync(entry), entry.Size, entry.Name);
    }

    private async Task<OpenVersion> OpenAsync(TransferJob version, string path, CancellationToken cancellationToken)
    {
        var (target, snapshotId, prefix) = Locate(version, path);
        var session = await repositories.OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = snapshotId }, cancellationToken);
        try
        {
            var snapshot = await session.GetSnapshotAsync(snapshotId, cancellationToken) ?? throw new InvalidOperationException("Diese Version gibt es im Repository nicht mehr.");
            var here = store.Query(data => data.Instances.First(item => item.Role == InstanceRole.Primary).Id);
            return new OpenVersion(session, snapshot, runner.CreateReader(session, repositories.StateKeyFor(here, target)), prefix);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>The version a path belongs to, and the part of the path that names the guest ("vm-100/" when there are several).</summary>
    private (BackupObject Target, string SnapshotId, string Prefix) Locate(TransferJob version, string path)
    {
        var target = store.Query(data => data.Objects.FirstOrDefault(item => item.Id == version.TargetObjectId)) ?? throw new InvalidOperationException("Das Backup-Ziel dieser Version gibt es in MatBu nicht mehr.");
        var snapshots = GuestsOf(version);
        if (snapshots.Count == 0) throw new InvalidOperationException("Zu diesem Lauf gibt es keine Version (mehr) im Repository.");
        if (snapshots.Count == 1) return (target, snapshots[0].Token, "");
        var folder = path.Split('/')[0];
        var guest = snapshots.FirstOrDefault(item => FolderOf(item) == folder) ?? throw new InvalidOperationException($"„{folder}“ gibt es in dieser Version nicht.");
        return (target, guest.Token, folder + "/");
    }

    private sealed class OpenVersion(IRepositorySession session, SnapshotDocument snapshot, RepositoryReader reader, string prefix) : IAsyncDisposable
    {
        public string Prefix => prefix;
        public SnapshotDocument Snapshot => snapshot;
        public RepositoryReader Reader => reader;
        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    // ---- Restoring ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts a restore and returns the id of its run; it goes on in the background. <paramref name="paths"/> empty = the whole version. Started again with the same
    /// folder name it leaves alone what is there already.
    /// </summary>
    public long Start(TransferJob version, BackupObject target, IReadOnlyList<string> paths, string folderName, long userId)
    {
        if (IsOfProxmox(version)) throw new InvalidOperationException(RestoreInProxmox);
        var (repository, snapshotId, _) = Locate(version, "");
        var instance = store.Query(data => data.Instances.FirstOrDefault(item => item.Id == target.InstanceId)) ?? throw new InvalidOperationException("Die Instanz des Restore-Ziels wurde nicht gefunden.");
        if (!instance.Enabled) throw new InvalidOperationException($"Die Zielinstanz '{instance.Name}' ist deaktiviert.");
        MatBuCapabilities.Require(instance, MatBuCapabilities.Repository);
        if (store.Query(data => RepositoryRules.IsEncrypted(data, target))) throw new InvalidOperationException(RepositoryRules.NoRestoreIntoEncrypted);
        var credential = target.Kind == ObjectKind.Smb ? store.GetSmbCredential(target.Id) : null;
        var transferId = Guid.NewGuid().ToString("N");
        var order = new RestoreOrder
        {
            SnapshotId = snapshotId,
            Paths = paths,
            Target = new GatewayTargetRequest(0, target.Kind, target.Location, credential?.Username, credential?.Password),
            FolderName = folderName
        };
        var destination = target.Kind == ObjectKind.DockerVolume ? $"{instance.Name} · {target.Location}:/{folderName}" : $"{instance.Name} · {target.Location.TrimEnd('/', '\\')}/{folderName}";
        var jobId = store.Add(id =>
        {
            var now = DateTimeOffset.UtcNow;
            return new TransferJob
            {
                Id = id,
                TaskName = $"Restore · {version.TaskName}",
                LabelSnapshotJson = version.LabelSnapshotJson,
                TransferId = transferId,
                State = TransferJobLogic.Running,
                Method = BackupMethod.Deduplicated,
                Phase = JobPhase.Preparing,
                SourceObjectName = $"Backupversion #{version.Id}",
                SourceObjectKind = "BackupVersion",
                SourceLocation = version.ResolvedDestination,
                SourceInstanceId = version.TargetInstanceId,
                SourceInstanceName = version.TargetInstanceName,
                TargetObjectId = target.Id,
                TargetObjectName = target.Name,
                TargetObjectKind = target.Kind.ToString(),
                TargetLocation = target.Location,
                TargetInstanceId = instance.Id,
                TargetInstanceName = instance.Name,
                CheckpointPath = folderName,
                CreateDate = now,
                CreateUserId = userId,
                UpdateDate = now,
                UpdateUserId = userId
            };
        });
        store.AppendStep(jobId, "Auswahl", "Started", $"Restore aus Backup Job #{version.Id}: {(paths.Count == 0 ? "ganze Version" : $"{paths.Count} ausgewählte Datei(en)/Ordner")} nach '{folderName}'.",
            "Primary", string.Join(", ", paths.Take(50)), userId: userId);
        _running[jobId] = Task.Run(async () =>
        {
            try { await RunAsync(jobId, version, repository, instance, order, transferId, destination, userId); }
            finally { _running.TryRemove(jobId, out _); }
        }, CancellationToken.None);
        return jobId;
    }

    private async Task RunAsync(long jobId, TransferJob version, BackupObject repository, MatBuInstance instance, RestoreOrder order, string transferId, string destination, long userId)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        MatBuInstance[] needed = [instance, .. store.Query(data => data.Instances.Where(item => item.Id == repository.InstanceId && item.Id != instance.Id).ToList())];
        await using var watch = new Timer(_ =>
        {
            try
            {
                if (store.FindJob(jobId) is not { } job) return;
                if (job.CancelRequested) stop.Cancel();
                // The next progress shows again what it does.
                else if (needed.FirstOrDefault(commands.IsAway) is { } absent && job.Phase != JobPhase.WaitingFor(absent.Name))
                    store.UpdateJob(jobId, item => { if (item is { State: TransferJobLogic.Running, CancelRequested: false }) item.Phase = JobPhase.WaitingFor(absent.Name); });
            }
            catch (Exception ex) { logger.LogDebug(ex, "Whether restore {JobId} is to stop could not be asked", jobId); }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        try
        {
            RestoreReport report;
            while (true)
            {
                try
                {
                    report = await RestoreAsync(jobId, repository, instance, order, transferId, destination, stop.Token);
                    break;
                }
                catch (Exception ex) when (!stop.IsCancellationRequested && needed.Any(commands.IsAway))
                {
                    // The line has ended it. Started again it leaves alone what is there already.
                    var absent = needed.First(commands.IsAway);
                    logger.LogInformation(ex, "Restore {JobId} waits until {Instance} is back", jobId, absent.Name);
                    store.AppendStep(jobId, "Verbindung", "Queued", $"{commands.DescribeAway(absent)}. Der Restore geht von selbst weiter, sobald der Standort wieder da ist.", absent.Name, destination, userId: userId);
                    while (needed.Any(commands.IsAway)) await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
                }
            }
            foreach (var error in report.Errors) store.AppendStep(jobId, "Hinweis", "Warning", error, instance.Name, destination, userId: userId);
            var summary = $"{RunFormat.Count(report.Files)} Datei(en) mit {RunFormat.Bytes(report.Bytes)} nach '{destination}' wiederhergestellt" +
                (report.UnchangedFiles > 0 ? $", {RunFormat.Count(report.UnchangedFiles)} davon lagen schon dort" : "") + ".";
            // Someone who restores wants everything back: one missing file is a failure they have to see, although the others are there.
            if (report.ErrorCount > 0) throw new IOException($"{RunFormat.Count(report.ErrorCount)} Eintrag/Einträge konnten nicht wiederhergestellt werden, siehe Protokoll. {summary}");
            End(jobId, TransferJobLogic.Completed, JobPhase.Completed, "", report.Bytes, destination);
            store.AppendStep(jobId, "Restore", "Completed", summary, instance.Name, destination, report.Bytes, report.Bytes, userId);
            store.AppendStep(version.Id, "Restore", "Completed", $"Restore Job #{jobId}: {summary}", instance.Name, destination, report.Bytes, report.Bytes, userId);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested)
        {
            End(jobId, TransferJobLogic.Cancelled, JobPhase.Cancelled, "", null, destination);
            store.AppendStep(jobId, "Restore", "Cancelled", "Der Restore wurde abgebrochen. Was schon geschrieben ist, bleibt am Ziel.", instance.Name, destination, userId: userId);
        }
        catch (Exception ex)
        {
            var message = lifetime.ApplicationStopping.IsCancellationRequested ? RepositoryRules.RestoreInterrupted : ex.Message;
            End(jobId, TransferJobLogic.Failed, JobPhase.Failed, message, null, destination);
            store.AppendStep(jobId, "Restore", "Failed", message, instance.Name, destination, userId: userId);
            logger.LogWarning(ex, "Restore {JobId} of version {Version} failed", jobId, order.SnapshotId);
        }
    }

    private async Task<RestoreReport> RestoreAsync(long jobId, BackupObject repository, MatBuInstance instance, RestoreOrder order, string transferId, string destination, CancellationToken cancellationToken)
    {
        if (instance.Role == InstanceRole.Primary)
        {
            if (_hanging.TryGetValue(destination, out var earlier) && !earlier.IsCompleted) throw new IOException("Der vorige Restore in diesen Ordner hängt noch im Ziel fest. Bitte einen anderen Ordner wählen oder MatBu neu starten.");
            var origin = store.Query(data => data.Instances.FirstOrDefault(item => item.Id == repository.InstanceId));
            var window = StallWindow ?? TimeSpan.FromSeconds(transferSettings.Read().SecondaryBuildStallSeconds);
            var progress = new Progress(store, jobId);
            await using var session = await repositories.OpenAsync(repository, RestoreRunner.SessionOf(order), cancellationToken);
            return await StallRules.WatchAsync(stop => runner.RunAsync(WithStateKey(), session, progress, stop), () =>
            {
                if (origin is not null && commands.IsAway(origin)) progress.CountFromNow();
                return progress.IsSilentFor(window);
            }, () => StallRules.Explain(window, progress.Current), CancelPatience, running =>
            {
                _hanging[destination] = running;
                logger.LogWarning("Restore {JobId} hangs in its target and is left behind", jobId);
                _ = running.ContinueWith(ended => logger.LogInformation(ended.Exception?.GetBaseException(), "Restore {JobId} that was left behind has ended", jobId), TaskScheduler.Default);
            }, cancellationToken);
        }
        if (instance.Id == repository.InstanceId)
        {
            var place = repositories.Describe(repository, isForWriting: false);
            if (place.Encrypted) MatBuCapabilities.Require(instance, MatBuCapabilities.RepositoryEncryption);
            return await SendAsync(WithStateKey() with { Repository = place });
        }
        var sessionId = sessions.Register(await repositories.OpenAsync(repository, RestoreRunner.SessionOf(order), cancellationToken), instance.Id, SessionPurpose.Read);
        try { return await SendAsync(WithStateKey() with { SessionId = sessionId }); }
        finally { await sessions.ReleaseAsync(sessionId); }

        // Only now: MatBu may learn just by opening the repository that it is an encrypted one.
        RestoreOrder WithStateKey() => order with { StateKey = repositories.StateKeyFor(instance.Id, repository) };

        async Task<RestoreReport> SendAsync(RestoreOrder sent)
        {
            var commandId = commands.Queue(instance.Id, SecondaryCommandKind.RestoreRepositorySnapshot, transferId, sent);
            store.AppendStep(jobId, "Gateway", "Queued", $"Restore-Kommando #{commandId} wartet auf die Secondary '{instance.Name}'. Sie schreibt die Dateien selbst.", instance.Name, order.Target.Location);
            var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
            if (command.State != "Completed") throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte den Restore nicht ausführen." : command.Error);
            return RepositoryJson.FromBytes<RestoreReport>(Encoding.UTF8.GetBytes(command.ResultJson));
        }
    }

    private void End(long jobId, string state, string phase, string error, long? bytes, string destination) => store.UpdateJob(jobId, job =>
    {
        (job.State, job.Phase, job.Error, job.CancelRequested) = (state, phase, error, false);
        (job.SpeedBytesPerSecond, job.ReadSpeedBytesPerSecond, job.WriteSpeedBytesPerSecond) = (0, 0, 0);
        if (bytes is { } all) (job.BytesTransferred, job.BytesWritten, job.TotalBytes) = (all, all, all);
        (job.ResolvedDestination, job.CheckpointPath, job.UpdateDate) = (destination, destination, DateTimeOffset.UtcNow);
    });

    /// <summary>Writes the progress of a restore on the Primary into its run, at most once a second.</summary>
    private sealed class Progress(PersistentStore store, long jobId) : IProgress<RestoreProgress>
    {
        private long _reported, _bytes, _movedAt = Stopwatch.GetTimestamp();
        private volatile RestoreProgress? _last;

        /// <summary>The path the restore is at.</summary>
        public string? Current => _last?.Current;

        public bool IsSilentFor(TimeSpan window) => Stopwatch.GetElapsedTime(Interlocked.Read(ref _movedAt)) >= StallRules.PatienceFor(window, Current);

        /// <summary>The silence until now had another reason.</summary>
        public void CountFromNow() => Interlocked.Exchange(ref _movedAt, Stopwatch.GetTimestamp());

        public void Report(RestoreProgress value)
        {
            if (value != _last) CountFromNow();
            _last = value;
            if (_reported != 0 && Stopwatch.GetElapsedTime(_reported) < TimeSpan.FromSeconds(1)) return;
            var speed = _reported == 0 ? 0 : (long)((value.Bytes - _bytes) / Math.Max(0.001, Stopwatch.GetElapsedTime(_reported).TotalSeconds));
            (_reported, _bytes) = (Stopwatch.GetTimestamp(), value.Bytes);
            store.UpdateJob(jobId, job =>
            {
                if (job.State != TransferJobLogic.Running) return;
                if (!job.CancelRequested) job.Phase = JobPhase.Writing;
                (job.BytesRead, job.BytesTransferred, job.BytesWritten, job.TotalBytes) = (value.Bytes, value.Bytes, value.WrittenBytes, value.TotalBytes);
                (job.SpeedBytesPerSecond, job.ReadSpeedBytesPerSecond, job.WriteSpeedBytesPerSecond) = (speed, speed, speed);
                (job.CheckpointPath, job.UpdateDate) = (value.Current, DateTimeOffset.UtcNow);
            });
        }
    }
}
