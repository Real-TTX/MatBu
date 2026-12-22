using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>How jobs and Proxmox accesses of MatBu map to groups and retention rules of a repository.</summary>
public static class RepositoryRules
{
    public static string GroupOf(BackupTask task) => "task/" + task.Token;

    /// <summary>The groups a Proxmox access writes ("pve/&lt;name&gt;/vm/100").</summary>
    public static string PrefixOf(ProxmoxAccess access) => $"pve/{access.Name}/";

    public static RetentionRule RuleOf(BackupTask task) => new(DaysOf(task.Retention), Math.Max(1, task.KeepAtLeast)) { Hold = task.RetentionHold };

    public static RetentionRule RuleOf(ProxmoxAccess access) => new(DaysOf(access.Retention), Math.Max(1, access.KeepAtLeast));

    public static RetentionRule CopyRuleOf(BackupTask task) => RuleOf(task) with { Days = DaysOf(string.IsNullOrWhiteSpace(task.CopyRetention) ? task.Retention : task.CopyRetention) };

    public static RetentionRule CopyRuleOf(ProxmoxAccess access) => RuleOf(access) with { Days = DaysOf(string.IsNullOrWhiteSpace(access.CopyRetention) ? access.Retention : access.CopyRetention) };

    /// <summary>"8 Wochen" → 56, by the calendar for months.</summary>
    public static int DaysOf(string retention)
    {
        var now = DateTimeOffset.UtcNow;
        return Math.Max(1, (int)Math.Round((now - BackupRetentionService.GetCutoff(retention, now)).TotalDays));
    }

    /// <summary>Versions that are gone from the repository can no longer be opened from the list of runs.</summary>
    public static void MarkDeleted(AppData data, IEnumerable<string> versionIds, DateTimeOffset now)
    {
        var ids = versionIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return;
        var snapshots = data.BackupSnapshots.Where(item => item.Method == BackupMethod.Deduplicated && ids.Contains(item.Token)).ToList();
        foreach (var snapshot in snapshots) (snapshot.State, snapshot.UpdateDate) = ("Expired", now);
        var jobs = snapshots.Select(item => item.TransferJobId).ToHashSet();
        foreach (var job in data.TransferJobs.Where(item => jobs.Contains(item.Id) && !item.RetentionExpired))
        {
            job.RetentionExpired = true;
            job.UpdateDate = now;
        }
    }
}
