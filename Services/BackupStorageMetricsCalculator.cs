using MatBu.Models;

namespace MatBu.Services;

public sealed record BackupStorageMetrics(long CurrentBytes, long TotalWithVersionsBytes, int VersionCount)
{
    /// <summary>
    /// The versions lie in a deduplicating repository: <see cref="TotalWithVersionsBytes"/> is what the whole repository occupies, for all jobs that use it, because
    /// blocks belong to no single one (0 = not known yet). Whoever adds up jobs has to leave it out.
    /// </summary>
    public bool IsShared { get; init; }
    public long VersionBytes => Math.Max(0, TotalWithVersionsBytes - CurrentBytes);
    public bool HasBackup => VersionCount > 0;
}

public static class BackupStorageMetricsCalculator
{
    public static IReadOnlyDictionary<long, BackupStorageMetrics> CalculateAll(AppData data) =>
        data.Tasks.ToDictionary(task => task.Id, task => Calculate(data, task.Id, task.Token));

    public static BackupStorageMetrics Calculate(AppData data, long taskId, string? taskToken = null)
    {
        var jobs = data.TransferJobs
            .Where(job => IsBackupVersion(job, taskId, taskToken))
            .OrderBy(job => job.CreateDate)
            .ToList();
        // What a Mac occupies its server reports; the single states only the Mac knows.
        if (jobs.Count == 0 && data.TransferJobs.Where(job => job.TaskId == taskId && job.Method == BackupMethod.TimeMachine && job.State == "Completed").ToList() is { Count: > 0 } days)
            return new BackupStorageMetrics(days.MaxBy(job => job.CreateDate)!.TotalBytes, days.MaxBy(job => job.CreateDate)!.TotalBytes, days.Count);
        if (jobs.Count == 0) return new BackupStorageMetrics(0, 0, 0);

        var jobIds = jobs.Select(job => job.Id).ToHashSet();
        var snapshots = data.BackupSnapshots
            .Where(snapshot => snapshot.TaskId == taskId && snapshot.State is "Completed" or "Damaged" && jobIds.Contains(snapshot.TransferJobId))
            .OrderBy(snapshot => snapshot.CreateDate)
            .ToList();
        // Several versions only for a run that saved several guests of Proxmox.
        var snapshotsByJob = snapshots.GroupBy(snapshot => snapshot.TransferJobId).ToDictionary(group => group.Key, group => group.Sum(snapshot => snapshot.TotalBytes));

        var latestJob = jobs[^1];
        // What Proxmox sends by itself is a run for each guest; together their latest ones are the current state.
        if (SourceJobs.IsGuest(latestJob))
            return new BackupStorageMetrics(jobs.GroupBy(job => job.TaskToken).Sum(group => JobSize(group.Last())), data.Repositories.FirstOrDefault(item => item.ObjectId == latestJob.TargetObjectId)?.StoredBytes ?? 0, jobs.Count) { IsShared = true };
        var currentBytes = snapshotsByJob.TryGetValue(latestJob.Id, out var latestBytes) ? latestBytes : JobSize(latestJob);
        if (latestJob.Method == BackupMethod.Deduplicated)
            return new BackupStorageMetrics(currentBytes, data.Repositories.FirstOrDefault(item => item.ObjectId == latestJob.TargetObjectId)?.StoredBytes ?? 0, jobs.Count) { IsShared = true };

        // Reverse Incremental speichert beim ersten Lauf den Current-Stand und danach nur
        // die neuen/ersetzten Blöcke. Die Summe der gespeicherten Snapshot-Blöcke bildet
        // damit den belegten Datenbestand inklusive Versionen ab (Metadaten ausgenommen).
        var reverseBytes = snapshots.Sum(snapshot => Math.Max(0, snapshot.StoredBytes));
        var fullBytes = jobs
            .Where(job => !snapshotsByJob.ContainsKey(job.Id))
            .Sum(JobSize);
        var totalBytes = Math.Max(currentBytes, reverseBytes + fullBytes);
        return new BackupStorageMetrics(currentBytes, totalBytes, jobs.Count);
    }

    public static long VersionSize(AppData data, TransferJob job)
    {
        var snapshots = data.BackupSnapshots.Where(item => item.Id == job.SnapshotId || item.TransferJobId == job.Id).ToList();
        return snapshots.Count > 0 ? snapshots.Sum(item => item.TotalBytes) : JobSize(job);
    }

    private static bool IsBackupVersion(TransferJob job, long taskId, string? taskToken) =>
        job.TaskId == taskId &&
        !job.RetentionExpired &&
        (string.IsNullOrWhiteSpace(taskToken) || string.IsNullOrWhiteSpace(job.TaskToken) || job.TaskToken.Equals(taskToken, StringComparison.Ordinal) || SourceJobs.IsGuest(job)) &&
        job.State.Equals("Completed", StringComparison.OrdinalIgnoreCase) &&
        !job.SourceObjectKind.Equals("BackupVersion", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(job.ResolvedDestination);


    private static long JobSize(TransferJob job) => Math.Max(0,
        job.SourceBytes > 0 ? job.SourceBytes :
        job.TotalBytes > 0 ? job.TotalBytes :
        job.BytesTransferred);
}
