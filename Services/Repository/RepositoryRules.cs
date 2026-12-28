using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>How jobs and Proxmox accesses of MatBu map to groups and retention rules of a repository.</summary>
public static class RepositoryRules
{
    /// <summary>The state of a version in the lists of MatBu that is gone from its repository.</summary>
    public const string Expired = "Expired";
    public const string RestoreInterrupted = "MatBu wurde während des Restores beendet. Noch einmal gestartet, mit demselben Unterordner, bleibt liegen, was schon da ist.";

    public static string GroupOf(BackupTask task) => "task/" + task.Token;

    /// <summary>Where the repository of a target object lies, for people to read.</summary>
    public static string FolderOf(BackupObject target) => $"{target.Location.TrimEnd('/', '\\')}/{LocalRepositoryStorage.RepositoryFolder}";

    public const string OnlyThroughRepository = "Dieses Ziel ist verschlüsselt und nimmt nur die Methode „Deduplizierend“.";
    public const string NoRestoreIntoEncrypted = "Dieses Ziel ist verschlüsselt. Bitte in ein anderes Ziel wiederherstellen.";

    /// <summary>Only a repository may be written there, everything else would be readable. Also while the key of the repository that lies there is missing.</summary>
    public static bool IsEncrypted(AppData data, BackupObject target) => FindKey(data, target) is not null;

    /// <summary>
    /// What MatBu knows of the key of a target; null when it is not encrypted. The key belongs to the place: an object without one of its own uses that of another object for
    /// the same folder, or it would write readable data there. One with <see cref="TargetKey.IsKeyMissing"/> says that a person still has to enter it.
    /// </summary>
    public static TargetKey? FindKey(AppData data, BackupObject target)
    {
        if (data.TargetKeys.Count == 0) return null;
        var ids = ObjectsAt(data, target).Select(item => item.Id).Append(target.Id).ToHashSet();
        return data.TargetKeys.Where(item => item.ObjectId > 0 && ids.Contains(item.ObjectId)).OrderByDescending(item => item.HasKey).ThenByDescending(item => item.ObjectId == target.Id).ThenBy(item => item.Id).FirstOrDefault();
    }

    /// <summary>All objects that name this place, the given one included.</summary>
    public static IEnumerable<BackupObject> ObjectsAt(AppData data, BackupObject place) => data.Objects.Where(item => IsSamePlace(item, place));

    public static bool IsSamePlace(BackupObject one, BackupObject other)
    {
        if (one.Id > 0 && one.Id == other.Id) return true;
        return one.InstanceId == other.InstanceId && RepositoryAccess.CanHoldRepository(one.Kind) && RepositoryAccess.CanHoldRepository(other.Kind) && KeyOf(one) == KeyOf(other);

        static string KeyOf(BackupObject item) => RepositoryHost.KeyOf(new RepositoryTarget { Kind = item.Kind, Location = item.Location });
    }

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
        foreach (var snapshot in snapshots) (snapshot.State, snapshot.UpdateDate) = (Expired, now);
        // A run with several guests of Proxmox has a version of each; it can be opened as long as one of them is left.
        var jobs = snapshots.Select(item => item.TransferJobId).ToHashSet();
        jobs.ExceptWith(data.BackupSnapshots.Where(item => jobs.Contains(item.TransferJobId) && item.State != Expired).Select(item => item.TransferJobId).ToList());
        foreach (var job in data.TransferJobs.Where(item => jobs.Contains(item.Id) && !item.RetentionExpired))
        {
            job.RetentionExpired = true;
            job.UpdateDate = now;
        }
    }

    /// <summary>The other way round: these are in the repository after all, so they appear in the lists again. The caller sets their state.</summary>
    public static void MarkPresent(AppData data, IReadOnlyList<BackupSnapshot> snapshots, DateTimeOffset now)
    {
        foreach (var snapshot in snapshots) (snapshot.State, snapshot.UpdateDate) = ("Completed", now);
        var jobs = snapshots.Select(item => item.TransferJobId).ToHashSet();
        foreach (var job in data.TransferJobs.Where(item => jobs.Contains(item.Id) && item.RetentionExpired)) (job.RetentionExpired, job.UpdateDate) = (false, now);
    }
}
