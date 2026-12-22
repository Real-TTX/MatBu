using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>
/// Puts the versions of a repository that was taken over from another MatBu (a new server after a disaster) into the list of runs, so that they can be looked into and
/// restored. Those of Proxmox come in through their access (<see cref="ProxmoxReceiver.ProxmoxRuns"/>).
/// </summary>
public static class RepositoryImport
{
    public const string SourceName = "Eingelesen";

    internal static int Add(AppData data, PersistentStore store, BackupObject target, IReadOnlyList<SnapshotInfo> versions, string repositoryId, DateTimeOffset now)
    {
        var known = data.BackupSnapshots.Where(item => item.State != RepositoryRules.Expired).Select(item => item.Token).ToHashSet(StringComparer.Ordinal);
        // A run that waits for its next attempt records its version itself.
        var runs = data.TransferJobs.Where(item => item.TransferId.Length > 0).Select(item => item.TransferId).ToHashSet(StringComparer.Ordinal);
        var instance = data.Instances.FirstOrDefault(item => item.Id == target.InstanceId);
        var count = 0;
        foreach (var version in versions.Where(item => !known.Contains(item.Id) && !runs.Contains(item.RunId)).OrderBy(item => item.CreatedUtc))
        {
            var token = version.Group.StartsWith("task/", StringComparison.Ordinal) ? version.Group["task/".Length..] : version.Group;
            var job = new TransferJob
            {
                Id = store.NextId(data.TransferJobs.Select(item => item.Id)),
                TaskId = data.Tasks.FirstOrDefault(item => item.Token == token)?.Id ?? 0,
                TaskToken = token,
                TaskName = version.Name.Length > 0 ? version.Name : token,
                TransferId = version.RunId.Length > 0 ? version.RunId : version.Id,
                State = TransferJobLogic.Completed,
                Phase = JobPhase.Completed,
                Method = BackupMethod.Deduplicated,
                SourceObjectName = SourceName,
                SourceObjectKind = "Repository",
                SourceInstanceName = SourceName,
                TargetObjectId = target.Id,
                TargetObjectName = target.Name,
                TargetObjectKind = target.Kind.ToString(),
                TargetLocation = target.Location,
                TargetInstanceId = target.InstanceId,
                TargetInstanceName = instance?.Name ?? "",
                ResolvedDestination = RepositoryRules.FolderOf(target),
                TotalBytes = version.Stats.Bytes,
                SourceBytes = version.Stats.Bytes,
                StoredBytes = version.Stats.StoredBytes,
                CreateDate = version.CreatedUtc,
                UpdateDate = now
            };
            data.TransferJobs.Add(job);
            job.SnapshotId = ProxmoxReceiver.ProxmoxRuns.AddSnapshot(data, store, job, version, repositoryId, now).Id;
            count++;
        }
        return count;
    }
}
