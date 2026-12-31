using System.Collections.Concurrent;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;

namespace MatBu.Services.Repository;

/// <summary>
/// Looks after every repository once a day, also those behind a Secondary: deletes what is too old, frees the space, reads a part of the packs again and
/// brings versions to the second target. After a run it does the copy at once. Runs beside the jobs; one repository that does not answer holds nobody else up.
/// A copy to another site may take weeks, so it runs beside the care of its source.
/// </summary>
public sealed class RepositoryCare(PersistentStore store, RepositoryAccess access, RepositoryCopier copier, ILogger<RepositoryCare> logger) : BackgroundService
{
    // A thirtieth of the packs is read again every day; packs that were never checked come first.
    private const int CheckPart = 30;
    private const int AtTheSameTime = 3;
    // The other site may be away for some hours; after that somebody should hear about it.
    private const int CopyFailuresUntilAlarm = 6;
    private static readonly TimeSpan CareInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<long, bool> _woken = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _failedAt = new();
    private readonly ConcurrentDictionary<long, string> _busy = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _copyFrom = new();
    private readonly ConcurrentDictionary<long, string> _copying = new();
    private readonly SemaphoreSlim _signal = new(0);

    /// <summary>A run has just written into the repository of this object.</summary>
    public void Wake(long objectId)
    {
        _woken[objectId] = true;
        _signal.Release();
    }

    /// <summary>What is being done with the repository right now, for the page ("" = nothing).</summary>
    public string Activity(long objectId) => _busy.GetValueOrDefault(objectId, "");

    /// <summary>How far the copy to the second target is ("" = none is running). It is in nobody's way.</summary>
    public string Copying(long objectId) => _copying.GetValueOrDefault(objectId, "");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The worker of a split installation shares the data folder with the web process, and a repository has only one engine per folder.
        if (MatBuRole.IsSecondary || MatBuRole.IsTransferWorker) return;
        EndInterruptedRestores();
        var running = new Dictionary<long, Task>();
        var copies = new Dictionary<long, Task>();
        // A copy the last end of MatBu has interrupted goes on.
        foreach (var source in FindTargets()) _copyFrom[source.Id] = DateTimeOffset.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var tasks in new[] { running, copies })
                    foreach (var ended in tasks.Where(item => item.Value.IsCompleted).Select(item => item.Key).ToList()) tasks.Remove(ended);
                foreach (var target in FindTargets())
                {
                    if (copies.Count < AtTheSameTime && !copies.ContainsKey(target.Id) && _copyFrom.TryGetValue(target.Id, out var from) && from <= DateTimeOffset.UtcNow)
                    {
                        _copyFrom.TryRemove(target.Id, out _);
                        Begin(copies, target.Id, () => CopyAsync(target, stoppingToken));
                    }
                    if (running.Count >= AtTheSameTime || running.ContainsKey(target.Id)) continue;
                    var woken = _woken.TryRemove(target.Id, out _);
                    var due = IsDue(target.Id);
                    if (woken || due) Begin(running, target.Id, () => LookAfterAsync(target, due, stoppingToken));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Looking after the repositories failed"); }
            try { await _signal.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        try { await Task.WhenAll(running.Values.Concat(copies.Values)); }
        catch (OperationCanceledException) { }

        void Begin(Dictionary<long, Task> tasks, long objectId, Func<Task> work)
        {
            tasks[objectId] = Task.Run(work, stoppingToken);
            // A run that ended meanwhile has asked for the same repository, and one that did not fit in is waiting for its turn.
            _ = tasks[objectId].ContinueWith(_ => _signal.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>A restore runs in this process alone; what still counts as running at the start is none any more.</summary>
    private void EndInterruptedRestores() => store.Update(data =>
    {
        foreach (var job in data.TransferJobs.Where(item => item.State == TransferJobLogic.Running && item.Method == BackupMethod.Deduplicated && TransferJobLogic.IsRestore(item)))
            (job.State, job.Phase, job.Error, job.UpdateDate) = (TransferJobLogic.Failed, JobPhase.Failed, RepositoryRules.RestoreInterrupted, DateTimeOffset.UtcNow);
    });

    /// <summary>Starts something a person asked for on the page; the result stands in the record of the repository.</summary>
    public void Start(BackupObject target, string activity, Func<IRepositorySession, CancellationToken, Task<string>> work, CancellationToken stopping, bool takeOver = false)
    {
        if (!_busy.TryAdd(target.Id, activity)) throw new RepositoryException($"Hier läuft gerade: {_busy.GetValueOrDefault(target.Id)}. Bitte warten, bis das fertig ist.");
        _ = Task.Run(async () =>
        {
            try
            {
                string message;
                // From here on this MatBu works on the repository, and its versions appear in the list of runs.
                if (takeOver) await access.TakeOverAsync(target, stopping);
                await using (var session = await access.OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, stopping))
                {
                    message = await work(session, stopping);
                    var imported = await RefreshAsync(target, session, null, stopping, import: takeOver);
                    if (imported > 0) message = $"{message} {imported} Version(en) wurden eingelesen.".Trim();
                }
                Save(target.Id, record => record.Message = message);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Activity} failed for the repository of object {Object}", activity, target.Id);
                Save(target.Id, record => (record.State, record.Message) = ("Fehler", ex.Message));
            }
            finally { _busy.TryRemove(target.Id, out _); }
        }, CancellationToken.None);
    }

    private bool IsKnown(long objectId) => store.Query(data => data.Repositories.Any(item => item.ObjectId == objectId && item.RepositoryId != ""));

    private bool IsDue(long objectId)
    {
        var now = DateTimeOffset.UtcNow;
        if (_failedAt.TryGetValue(objectId, out var failed) && now - failed < RetryInterval) return false;
        var last = store.Query(data => data.Repositories.FirstOrDefault(item => item.ObjectId == objectId)?.LastCareDate);
        return last is null || now - last >= CareInterval;
    }

    /// <summary>Objects somebody backs up into with deduplication, directly or as the second copy. A Secondary that has not called yet has nothing to look after.</summary>
    internal IReadOnlyList<BackupObject> FindTargets() => store.Query(data =>
    {
        var awaited = data.Instances.Where(MatBuCapabilities.IsAwaited).Select(item => item.Id).ToHashSet();
        var ids = data.Repositories.Select(item => item.ObjectId)
            .Concat(data.Tasks.Where(task => task.Method == BackupMethod.Deduplicated && task.LastRun is not null).SelectMany(task => new[] { task.TargetId, task.CopyTargetId }))
            .Concat(data.ProxmoxAccesses.SelectMany(item => new[] { item.ObjectId, item.CopyTargetId }))
            .ToHashSet();
        return data.Objects.Where(item => ids.Contains(item.Id) && RepositoryAccess.CanHoldRepository(item.Kind) && !awaited.Contains(item.InstanceId)).ToList();
    });

    private async Task LookAfterAsync(BackupObject target, bool due, CancellationToken cancellationToken)
    {
        if (!_busy.TryAdd(target.Id, due ? "Aufräumen und Prüfen" : "Nachsehen"))
        {
            _woken[target.Id] = true;
            return;
        }
        try
        {
            await using (var session = await access.OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken))
            {
                MaintenanceResult? result = null;
                if (due)
                {
                    var groups = (await session.ListSnapshotsAsync(null, cancellationToken)).Select(item => item.Group).Distinct(StringComparer.Ordinal).ToList();
                    result = await session.MaintainAsync(new MaintenanceRequest { Retention = FindRules(target.Id, groups), Cleanup = true, CheckPart = CheckPart }, cancellationToken);
                }
                // The run that has just ended may have healed a damaged version.
                else if ((await session.GetStatusAsync(cancellationToken)).DamagedSnapshots > 0) await session.MaintainAsync(new MaintenanceRequest(), cancellationToken);
                await RefreshAsync(target, session, result, cancellationToken);
            }
            _copyFrom[target.Id] = DateTimeOffset.UtcNow;
            _failedAt.TryRemove(target.Id, out _);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (RepositoryNotFoundException ex) when (!IsKnown(target.Id))
        {
            // Nothing was ever saved here: a target of the second copy before the first one, or one whose repository somebody deleted on purpose.
            _failedAt[target.Id] = DateTimeOffset.UtcNow;
            logger.LogInformation("Nothing to look after at object {Object} ({Name}) yet: {Reason}", target.Id, target.Name, ex.Message);
        }
        catch (Exception ex)
        {
            _failedAt[target.Id] = DateTimeOffset.UtcNow;
            logger.LogWarning(ex, "The repository of object {Object} ({Name}) could not be looked after; trying again in an hour", target.Id, target.Name);
            Save(target.Id, record => (record.State, record.Message) = ("Fehler", ex.Message));
        }
        finally { _busy.TryRemove(target.Id, out _); }
    }

    /// <summary>
    /// The rule of each group that has one. Versions of a deleted job have none and stay until somebody deletes them: the job may be gone by mistake.
    /// </summary>
    internal IReadOnlyDictionary<string, RetentionRule> FindRules(long objectId, IEnumerable<string> groups) => store.Query(data =>
    {
        var rules = new Dictionary<string, RetentionRule>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var task = data.Tasks.FirstOrDefault(item => RepositoryRules.GroupOf(item) == group);
            var guest = data.ProxmoxAccesses.FirstOrDefault(item => group.StartsWith(RepositoryRules.PrefixOf(item), StringComparison.Ordinal));
            if (task is not null && task.TargetId == objectId) rules[group] = RepositoryRules.RuleOf(task);
            else if (task is not null && task.CopyTargetId == objectId) rules[group] = RepositoryRules.CopyRuleOf(task);
            else if (guest is not null && guest.ObjectId == objectId) rules[group] = RepositoryRules.RuleOf(guest);
            else if (guest is not null && guest.CopyTargetId == objectId) rules[group] = RepositoryRules.CopyRuleOf(guest);
        }
        return rules;
    });

    private async Task CopyAsync(BackupObject source, CancellationToken cancellationToken)
    {
        // Nothing was ever saved here.
        if (!IsKnown(source.Id)) return;
        var error = "";
        try { await CopyGroupsAsync(source, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            error = ex.Message;
            // Unless a run that has ended meanwhile asks for it earlier.
            _copyFrom.TryAdd(source.Id, DateTimeOffset.UtcNow + RetryInterval);
            logger.LogWarning(ex, "The versions of object {Object} ({Name}) could not be copied; trying again in an hour", source.Id, source.Name);
        }
        finally { _copying.TryRemove(source.Id, out _); }
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            var record = FindOrAdd(data, source.Id, now);
            (record.CopyError, record.CopyFailures) = (error, error.Length == 0 ? 0 : record.CopyFailures + 1);
            if (record.CopyFailures == CopyFailuresUntilAlarm) data.TransferJobs.Add(NewAlarm(store.NextId(data.TransferJobs.Select(item => item.Id)), "Zweite Kopie", source, error, now));
        });
    }

    private async Task CopyGroupsAsync(BackupObject source, CancellationToken cancellationToken)
    {
        var (tasks, guests, objects) = store.Query(data => (
            // The guests of Proxmox are copied by their access, whoever has started the backup.
            data.Tasks.Where(task => task.Method == BackupMethod.Deduplicated && task.TargetId == source.Id && task.CopyTargetId > 0).ToList()
                .Where(task => data.Objects.FirstOrDefault(item => item.Id == task.SourceId)?.Kind != ObjectKind.Proxmox).ToList(),
            data.ProxmoxAccesses.Where(item => item.ObjectId == source.Id && item.CopyTargetId > 0).ToList(),
            data.Objects.ToList()));
        var plans = tasks.Select(task => (Group: RepositoryRules.GroupOf(task), task.CopyTargetId, Rule: RepositoryRules.CopyRuleOf(task))).ToList();
        if (guests.Count > 0)
        {
            await using var session = await access.OpenAsync(source, new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
            var groups = (await session.ListSnapshotsAsync(null, cancellationToken)).Select(item => item.Group).Distinct(StringComparer.Ordinal).ToList();
            foreach (var guest in guests)
                plans.AddRange(groups.Where(group => group.StartsWith(RepositoryRules.PrefixOf(guest), StringComparison.Ordinal)).Select(group => (group, guest.CopyTargetId, RepositoryRules.CopyRuleOf(guest))));
        }

        var errors = new List<string>();
        foreach (var (group, targetId, rule) in plans)
        {
            var target = objects.FirstOrDefault(item => item.Id == targetId);
            if (target is null) continue;
            try
            {
                _copying[source.Id] = $"nach „{target.Name}“";
                var (count, problem, marked) = await copier.RunAsync(group, rule,
                    request => access.OpenAsync(source, request, cancellationToken),
                    request => access.OpenAsync(target, request, cancellationToken),
                    new CopyActivity(value => _copying[source.Id] = $"nach „{target.Name}“: Version {value.Version} von {value.Versions}, {Logic.RunFormat.Bytes(value.SentBytes)} gesendet"),
                    cancellationToken);
                if (count + marked > 0) Wake(target.Id);
                if (problem.Length > 0) errors.Add($"Kopie nach „{target.Name}“: {problem}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The other groups may go to a target that answers.
                logger.LogWarning(ex, "Copying {Group} to object {Object} failed", group, targetId);
                errors.Add($"Kopie nach „{target.Name}“: {MemoryShare.Explain(ex)}");
            }
        }
        if (errors.Count > 0) throw new RepositoryException(string.Join(" ", errors.Distinct()));
    }

    // Not Progress<T>: that one reports later on another thread, and what is written after the end would stay on the page for good.
    private sealed class CopyActivity(Action<CopyProgress> show) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) => show(value);
    }

    /// <summary>Brings the lists of MatBu in line with the repository, and raises an alarm when damage was found.</summary>
    private async Task<int> RefreshAsync(BackupObject target, IRepositorySession session, MaintenanceResult? result, CancellationToken cancellationToken, bool import = false)
    {
        var imported = 0;
        var asked = DateTimeOffset.UtcNow;
        var status = await session.GetStatusAsync(cancellationToken);
        var versions = await session.ListSnapshotsAsync(null, cancellationToken);
        var states = versions.ToDictionary(item => item.Id, item => item.State, StringComparer.Ordinal);
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            var record = FindOrAdd(data, target.Id, now);
            var damagedBefore = record.DamagedVersions;
            record.RepositoryId = status.Id;
            record.StoredBytes = status.StoredBytes;
            record.VersionBytes = status.VersionBytes;
            record.VersionCount = status.SnapshotCount;
            record.DamagedVersions = status.DamagedSnapshots;
            record.DamagedPacks = status.DamagedPacks;
            record.UncheckedPacks = status.UncheckedPacks;
            record.FreeBytes = status.FreeBytes ?? 0;
            record.TotalBytes = status.TotalBytes ?? 0;
            record.LastCleanupDate = status.LastCleanupUtc;
            record.LastCheckDate = status.LastCheckUtc;
            record.State = status.DamagedSnapshots > 0 ? "Beschädigt" : "Ok";
            var messages = result?.Messages ?? [];
            record.Message = string.Join(" ", status.DamagedSnapshots > 0
                ? [$"{status.DamagedSnapshots} Version(en) sind beschädigt. Der nächste Lauf der betroffenen Jobs liest alles neu und ergänzt, was in der Quelle noch da ist.", .. messages]
                : messages);
            if (result is not null) record.LastCareDate = now;
            foreach (var profile in data.DesktopProfiles.Where(item => item.TargetId == target.Id && item.UserId > 0)) profile.UsedBytes = status.OwnerBytes?.GetValueOrDefault(profile.Token) ?? profile.UsedBytes;
            record.UpdateDate = now;

            // One that counts as deleted and is there all the same can only be deleted where it is shown. Not one that somebody deletes at this moment.
            RepositoryRules.MarkPresent(data, data.BackupSnapshots.Where(item => item.Method == BackupMethod.Deduplicated && item.RootPath == status.Id && item.State == RepositoryRules.Expired && item.UpdateDate < asked && states.ContainsKey(item.Token)).ToList(), now);
            var rows = data.BackupSnapshots.Where(item => item.Method == BackupMethod.Deduplicated && item.RootPath == status.Id && item.State != RepositoryRules.Expired).ToList();
            RepositoryRules.MarkDeleted(data, rows.Where(item => !states.ContainsKey(item.Token)).Select(item => item.Token), now);
            // An object that was deleted and created again for the same folder: the runs of the old one go to the new one, or nothing in them could be opened.
            var runs = rows.Select(row => row.TransferJobId).ToHashSet();
            foreach (var job in data.TransferJobs.Where(job => job.TargetObjectId != target.Id && runs.Contains(job.Id) && data.Objects.All(item => item.Id != job.TargetObjectId)))
                (job.TargetObjectId, job.TargetObjectName, job.TargetObjectKind, job.TargetLocation, job.TargetInstanceId) = (target.Id, target.Name, target.Kind.ToString(), target.Location, target.InstanceId);
            foreach (var row in rows)
                if (states.TryGetValue(row.Token, out var state)) row.State = state == SnapshotState.Ok ? "Completed" : "Damaged";

            ProxmoxRuns.Collect(data, store, target, versions, status.Id, now, atOnce: import);
            if (import) imported = RepositoryImport.Add(data, store, target, versions, status.Id, now);

            if (status.DamagedSnapshots > damagedBefore) data.TransferJobs.Add(NewAlarm(store.NextId(data.TransferJobs.Select(item => item.Id)), "Repository-Prüfung", target, record.Message, now));
        });
        return imported;
    }

    /// <summary>Such a thing appears in the history like a failed run, and so goes out through the notifications.</summary>
    private static TransferJob NewAlarm(long id, string what, BackupObject target, string message, DateTimeOffset now) => new()
    {
        Id = id,
        TaskName = $"{what} · {target.Name}",
        TransferId = Guid.NewGuid().ToString("N"),
        State = "Fehler",
        Phase = JobPhase.Failed,
        Method = BackupMethod.Deduplicated,
        SourceObjectName = what,
        SourceObjectKind = "Repository",
        TargetObjectId = target.Id,
        TargetObjectName = target.Name,
        TargetObjectKind = target.Kind.ToString(),
        TargetLocation = target.Location,
        TargetInstanceId = target.InstanceId,
        Error = message,
        CreateDate = now,
        UpdateDate = now
    };

    private void Save(long objectId, Action<RepositoryRecord> change) => store.Update(data =>
    {
        var now = DateTimeOffset.UtcNow;
        var record = FindOrAdd(data, objectId, now);
        change(record);
        record.UpdateDate = now;
    });

    private RepositoryRecord FindOrAdd(AppData data, long objectId, DateTimeOffset now)
    {
        if (data.Repositories.FirstOrDefault(item => item.ObjectId == objectId) is { } record) return record;
        record = new RepositoryRecord { Id = store.NextId(data.Repositories.Select(item => item.Id)), ObjectId = objectId, CreateDate = now, UpdateDate = now };
        data.Repositories.Add(record);
        return record;
    }
}
