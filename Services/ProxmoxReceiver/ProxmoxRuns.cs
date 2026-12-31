using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// Backups that Proxmox started on its own schedule, as runs in the list of the Primary: with their versions, their errors and the notifications. One that a job of
/// MatBu has started belongs to the run of that job.
/// </summary>
public sealed class ProxmoxRuns(PersistentStore store, RepositoryCare care)
{
    private static readonly TimeSpan LateReports = TimeSpan.FromMinutes(5);
    private readonly Lock _gate = new();
    private readonly List<JobRun> _running = [];
    private readonly HashSet<string> _shownByJobs = [];

    /// <summary>A job that has Proxmox back up through one access. What comes in meanwhile waits until the job knows which guests were its own.</summary>
    public sealed class JobRun(string access)
    {
        internal string Access => access;
        internal List<ReceiverReport> Held { get; } = [];
        internal HashSet<string> Failed { get; set; } = [];
        internal DateTimeOffset? EndedAt { get; set; }

        /// <summary>A failure the run of the job already shows. Versions it has recorded are recognised by their id, and all others need a run.</summary>
        internal bool Covers(ReceiverReport report) => report.Snapshot is null && Failed.Contains(report.Guest);
    }

    public JobRun Begin(ProxmoxAccess access)
    {
        var run = new JobRun(access.Name);
        lock (_gate) _running.Add(run);
        return run;
    }

    /// <summary>Lets go what came in meanwhile, except the failures of the job itself; those may also arrive a little later.</summary>
    /// <param name="failed">The guests whose failure the run of the job shows itself; of a job that broke off this is the one it was at.</param>
    public void End(JobRun run, IEnumerable<string> failed)
    {
        List<ReceiverReport> others;
        lock (_gate)
        {
            run.Failed = failed.ToHashSet(StringComparer.Ordinal);
            run.EndedAt = DateTimeOffset.UtcNow;
            others = [.. run.Held.Where(report => !run.Covers(report))];
            _shownByJobs.UnionWith(run.Held.Where(run.Covers).Select(report => report.Id));
            run.Held.Clear();
        }
        foreach (var report in others) Record(report);
    }

    /// <returns>False when it only waits here until the job has ended. Whoever brought it must bring it again, for this MatBu may end before the job does.</returns>
    public bool Record(ReceiverReport report)
    {
        lock (_gate)
        {
            if (_shownByJobs.Contains(report.Id)) return true;
            _running.RemoveAll(run => run.EndedAt is { } ended && DateTimeOffset.UtcNow - ended > LateReports);
            foreach (var run in _running.Where(run => run.Access == report.Datastore))
            {
                if (run.EndedAt is null)
                {
                    if (run.Held.All(held => held.Id != report.Id)) run.Held.Add(report);
                    return false;
                }
                if (!run.Covers(report)) continue;
                _shownByJobs.Add(report.Id);
                return true;
            }
        }
        long objectId = 0;
        store.Update(data =>
        {
            if (data.ProxmoxAccesses.FirstOrDefault(item => item.Name == report.Datastore) is not { } access || data.Objects.FirstOrDefault(item => item.Id == access.ObjectId) is not { } target) return;
            // It may come from a Secondary, which speaks only for its own access.
            if (report.Snapshot is { } sent && sent.Group != RepositoryRules.PrefixOf(access) + report.Guest) return;
            if (data.TransferJobs.Any(job => job.TransferId == report.Id)) return;
            objectId = target.Id;
            if (report.Snapshot is { } version) Add(data, store, access, target, version, report.RepositoryId, report.Id, DateTimeOffset.UtcNow);
            else AddFailure(data, store, access, target, report);
        });
        if (objectId > 0) care.Wake(objectId);
        return true;
    }

    /// <summary>Versions of an access that no run stands for: their report was lost, or the repository was taken over from another MatBu.</summary>
    internal static void Collect(AppData data, PersistentStore store, BackupObject target, IReadOnlyList<SnapshotInfo> versions, string repositoryId, DateTimeOffset now, bool atOnce = false)
    {
        var accesses = data.ProxmoxAccesses.Where(item => item.ObjectId == target.Id).ToList();
        if (accesses.Count == 0) return;
        // A job records its versions only when all its guests are through. What it leaves out is found by the next care.
        if (!atOnce && data.TransferJobs.Any(job => job is { State: TransferJobLogic.Running, TaskId: > 0, Method: BackupMethod.Deduplicated, SourceObjectKind: nameof(ObjectKind.Proxmox) } && job.TargetObjectId == target.Id)) return;
        var known = data.BackupSnapshots.Select(item => item.Token).ToHashSet(StringComparer.Ordinal);
        // The report about the newest ones may still be on its way.
        foreach (var version in versions.Where(item => item.Kind == SnapshotDocument.ProxmoxKind && (atOnce || now - item.CreatedUtc > TimeSpan.FromMinutes(30)) && !known.Contains(item.Id)).OrderBy(item => item.CreatedUtc))
            if (accesses.FirstOrDefault(item => version.Group.StartsWith(RepositoryRules.PrefixOf(item), StringComparison.Ordinal)) is { } access)
                Add(data, store, access, target, version, repositoryId, version.Id, version.CreatedUtc);
    }

    private static void Add(AppData data, PersistentStore store, ProxmoxAccess access, BackupObject target, SnapshotInfo version, string repositoryId, string transferId, DateTimeOffset now)
    {
        if (data.BackupSnapshots.Any(item => item.Token == version.Id)) return;
        var job = Create(data, store, access, target, version.Group[RepositoryRules.PrefixOf(access).Length..], version.Name, transferId, version.CreatedUtc, now);
        (job.State, job.Phase) = (TransferJobLogic.Completed, JobPhase.Completed);
        (job.TotalBytes, job.SourceBytes, job.BytesTransferred) = (version.Stats.Bytes, version.Stats.Bytes, version.Stats.Bytes);
        (job.StoredBytes, job.BytesWritten, job.BytesRead) = (version.Stats.StoredBytes, version.Stats.StoredBytes, version.Stats.ReadBytes);
        job.ReusedBytes = Math.Max(0, version.Stats.Bytes - version.Stats.NewBytes);
        data.TransferJobs.Add(job);
        job.SnapshotId = AddSnapshot(data, store, job, version, repositoryId, now).Id;
        if (SourceJobs.Find(data, access.SourceObjectId, target.Id) is { } task) SourceJobs.MarkArrived(data, task, version.CreatedUtc, now);
    }

    internal static BackupSnapshot AddSnapshot(AppData data, PersistentStore store, TransferJob job, SnapshotInfo version, string repositoryId, DateTimeOffset now)
    {
        var row = new BackupSnapshot
        {
            Id = store.NextId(data.BackupSnapshots.Select(item => item.Id)),
            TaskId = job.TaskId,
            TransferJobId = job.Id,
            Token = version.Id,
            Method = BackupMethod.Deduplicated,
            State = version.State == SnapshotState.Ok ? "Completed" : "Damaged",
            RootPath = repositoryId,
            ManifestPath = version.Group,
            FileCount = version.Stats.Files,
            TotalBytes = version.Stats.Bytes,
            StoredBytes = version.Stats.StoredBytes,
            ReusedBytes = Math.Max(0, version.Stats.Bytes - version.Stats.NewBytes),
            CreateDate = version.CreatedUtc,
            UpdateDate = now
        };
        data.BackupSnapshots.Add(row);
        return row;
    }

    private static void AddFailure(AppData data, PersistentStore store, ProxmoxAccess access, BackupObject target, ReceiverReport report)
    {
        var job = Create(data, store, access, target, report.Guest, "", report.Id, report.Date, DateTimeOffset.UtcNow);
        (job.State, job.Phase, job.Error) = (TransferJobLogic.Failed, JobPhase.Failed, report.Error);
        data.TransferJobs.Add(job);
        if (SourceJobs.Find(data, access.SourceObjectId, target.Id) is { } task) (task.State, task.UpdateDate) = (TransferJobLogic.Failed, DateTimeOffset.UtcNow);
    }

    private static TransferJob Create(AppData data, PersistentStore store, ProxmoxAccess access, BackupObject target, string guest, string name, string transferId, DateTimeOffset created, DateTimeOffset now)
    {
        var instance = data.Instances.FirstOrDefault(item => item.Id == target.InstanceId);
        var label = LabelOf(guest) + (name.Length == 0 || name == guest ? "" : $" {name}");
        // Without one, Proxmox has sent something although only a job of MatBu is set up for it.
        var task = SourceJobs.Find(data, access.SourceObjectId, target.Id);
        return new TransferJob
        {
            Id = store.NextId(data.TransferJobs.Select(item => item.Id)),
            TaskId = task?.Id ?? 0,
            // Ties the versions of one guest together, as the token of a job does for its versions.
            TaskToken = RepositoryRules.PrefixOf(access) + guest,
            TaskName = $"{task?.Name ?? access.Name} · {label}",
            TransferId = transferId,
            Method = BackupMethod.Deduplicated,
            SourceObjectId = access.SourceObjectId,
            SourceObjectName = label,
            SourceObjectKind = nameof(ObjectKind.Proxmox),
            SourceLocation = $"{access.Name}/{guest}",
            SourceInstanceName = $"Proxmox {access.Name}",
            TargetObjectId = target.Id,
            TargetObjectName = target.Name,
            TargetObjectKind = target.Kind.ToString(),
            TargetLocation = target.Location,
            TargetInstanceId = target.InstanceId,
            TargetInstanceName = instance?.Name ?? "",
            ResolvedDestination = RepositoryRules.FolderOf(target),
            CreateDate = created,
            UpdateDate = now
        };
    }

    /// <summary>"vm/100" → "VM 100".</summary>
    public static string LabelOf(string guest) => guest.Split('/') is [var type, var id] ? type switch
    {
        "vm" => $"VM {id}",
        "ct" => $"Container {id}",
        "host" => $"Host {id}",
        _ => guest
    } : guest;
}
