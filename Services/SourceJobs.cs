using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>
/// Jobs whose source starts itself (<see cref="BackupTask.StartsAtSource"/>): Proxmox with a schedule of its own, Macs with Time Machine, the computers of people. MatBu cannot start
/// them, so it watches whether they still come.
/// </summary>
public static class SourceJobs
{
    /// <summary>After how many quiet days a new job raises an alarm. A Mac or a computer may be switched off for a few days.</summary>
    public const int ProxmoxPatience = 2;
    public const int MacPatience = 7;
    public const int ComputerPatience = 7;
    public const int MaxPatience = 90;

    /// <summary>A guest that has failed counts until it was saved again, but not for longer: it may have been taken out of the schedule in Proxmox.</summary>
    private static readonly TimeSpan FailureCounts = TimeSpan.FromHours(24);

    private const string AlarmToken = "source/silent";

    /// <summary>What Proxmox has sent of one guest: such a run carries the group of the guest in the repository instead of the token of its job.</summary>
    public static bool IsGuest(TransferJob run) => run.TaskToken.StartsWith("pve/", StringComparison.Ordinal);

    /// <summary>A run that MatBu did not start, so there is nothing to go on with or to try again. The tokens of jobs have no slash.</summary>
    public static bool IsFromSource(TransferJob run) => run.Method == BackupMethod.TimeMachine || run.TaskToken.Contains('/');

    /// <summary>What the lists say instead of a schedule.</summary>
    public static string StarterOf(ObjectKind? source) => source switch
    {
        ObjectKind.Proxmox => "Proxmox startet",
        ObjectKind.Mac => "Der Mac startet",
        ObjectKind.DesktopClient => "Der Computer startet",
        _ => "Die Quelle startet"
    };

    /// <summary>The source signs in at MatBu, so this job needs an access: Macs always, Proxmox when it sends straight into a repository, whoever starts it.</summary>
    public static bool NeedsAccess(BackupTask task, BackupObject? source) =>
        task.OwnerUserId == 0 && (source?.Kind == ObjectKind.Mac || source?.Kind == ObjectKind.Proxmox && task.Method == BackupMethod.Deduplicated);

    /// <summary>The job that stands for what this source sends by itself to this target.</summary>
    public static BackupTask? Find(AppData data, long sourceId, long targetId) =>
        sourceId == 0 ? null : data.Tasks.FirstOrDefault(item => item.StartsAtSource && item.OwnerUserId == 0 && item.SourceId == sourceId && item.TargetId == targetId);

    /// <summary>The jobs an access stands for.</summary>
    public static List<BackupTask> JobsOf(AppData data, ProxmoxAccess access) =>
        access.SourceObjectId == 0 ? [] : [.. data.Tasks.Where(item => item.OwnerUserId == 0 && item.Method == BackupMethod.Deduplicated && item.SourceId == access.SourceObjectId && item.TargetId == access.ObjectId)];

    /// <summary>
    /// The versions of a guest stand in one place, whoever has started them. When two jobs save the same Proxmox to the same target, the longer retention applies, so that no job
    /// loses versions it wants to keep.
    /// </summary>
    public static void Apply(AppData data, ProxmoxAccess access)
    {
        var jobs = JobsOf(data, access);
        if (jobs.Count == 0) return;
        access.Enabled = jobs.Any(item => !item.StartsAtSource || item.Enabled);
        access.Retention = Longest(jobs.Select(item => item.Retention));
        access.KeepAtLeast = jobs.Max(item => item.KeepAtLeast);
        var copying = jobs.Where(item => item.CopyTargetId > 0).ToList();
        access.CopyTargetId = copying.FirstOrDefault()?.CopyTargetId ?? 0;
        access.CopyRetention = copying.All(item => item.CopyRetention.Length == 0) ? "" : Longest(copying.Select(item => item.CopyRetention.Length == 0 ? access.Retention : item.CopyRetention));

        static string Longest(IEnumerable<string> retentions) => retentions.MaxBy(RepositoryRules.DaysOf)!;
    }

    /// <summary>How long to wait for Proxmox by what it did so far: once a week is no reason for an alarm every third day. 0 when nothing ever came.</summary>
    public static int PatienceFor(IReadOnlyCollection<DateTimeOffset> backups, DateTimeOffset now)
    {
        if (backups.Count == 0) return 0;
        var recent = backups.Where(date => now - date < TimeSpan.FromDays(90)).Order().ToList();
        var longest = recent.Zip(recent.Skip(1), (one, next) => next - one).DefaultIfEmpty().Max();
        return Math.Clamp((int)Math.Ceiling(longest.TotalDays) + 1, ProxmoxPatience, MaxPatience);
    }

    /// <summary>From now on something is expected (again).</summary>
    public static void Watch(BackupTask task, DateTimeOffset now)
    {
        if (task.OverdueDate is not null && task.State == TransferJobLogic.Failed) task.State = task.LastRun is null ? "Bereit" : "Gesichert";
        (task.QuietSinceDate, task.OverdueDate) = (now, null);
    }

    /// <summary>A backup has arrived; its run is in the list already.</summary>
    public static void MarkArrived(AppData data, BackupTask task, DateTimeOffset created, DateTimeOffset now)
    {
        if (task.LastRun is null || created > task.LastRun) task.LastRun = created;
        if (task.QuietSinceDate is null || created > task.QuietSinceDate) task.QuietSinceDate = created;
        // One from long ago that was only found now ends no silence.
        if (now - created > TimeSpan.FromDays(Math.Max(1, task.WarnAfterDays))) return;
        task.OverdueDate = null;
        // Another guest may have failed a moment ago.
        var isMissingOne = data.TransferJobs.Where(item => item.TaskId == task.Id && IsGuest(item) && now - item.UpdateDate < FailureCounts)
            .GroupBy(item => item.TaskToken).Any(group => group.MaxBy(item => item.CreateDate)!.State == TransferJobLogic.Failed);
        (task.State, task.UpdateDate) = (isMissingOne ? TransferJobLogic.Failed : "Gesichert", now);
    }

    /// <summary>
    /// Time Machine saves every hour; one run stands for everything a Mac has saved on one day. It cannot be opened here: what is in it only the Mac can read.
    /// </summary>
    public static void RecordMac(AppData data, PersistentStore store, TimeMachineAccess access, DateTimeOffset date, DateTimeOffset now)
    {
        if (Find(data, access.SourceObjectId, access.ObjectId) is not { } task || data.Objects.FirstOrDefault(item => item.Id == access.ObjectId) is not { } target) return;
        var run = data.TransferJobs.Where(item => item.TaskId == task.Id && item.Method == BackupMethod.TimeMachine && item.State == TransferJobLogic.Completed).MaxBy(item => item.CreateDate);
        if (run is null || run.CreateDate.InAppZone().Date != date.InAppZone().Date)
        {
            run = NewRun(data, store, task, target, date, now);
            (run.State, run.Phase, run.TaskToken) = (TransferJobLogic.Completed, JobPhase.Completed, task.Token);
            data.TransferJobs.Add(run);
        }
        (run.CreateDate, run.UpdateDate, run.SourceBytes, run.TotalBytes) = (date, now, access.UsedBytes, access.UsedBytes);
        MarkArrived(data, task, date, now);
    }

    /// <summary>Raises an alarm for each job of which nothing has arrived for too long, once until something arrives. It goes out through the notifications like a failed run.</summary>
    public static IReadOnlyList<BackupTask> WarnAboutSilence(PersistentStore store, DateTimeOffset now)
    {
        if (store.Query(data => FindSilent(data, now)).Count == 0) return [];
        var overdue = new List<BackupTask>();
        store.Update(data =>
        {
            foreach (var task in FindSilent(data, now))
            {
                (task.OverdueDate, task.State, task.UpdateDate) = (now, TransferJobLogic.Failed, now);
                overdue.Add(task);
                if (data.Objects.FirstOrDefault(item => item.Id == task.TargetId) is not { } target) continue;
                var alarm = NewRun(data, store, task, target, now, now);
                (alarm.State, alarm.Phase, alarm.OwnerUserId, alarm.TaskToken) = (TransferJobLogic.Failed, JobPhase.Failed, task.OwnerUserId, AlarmToken);
                alarm.Error = $"{Describe(task, now)} {Advise(data.Objects.FirstOrDefault(item => item.Id == task.SourceId)?.Kind)}";
                data.TransferJobs.Add(alarm);
            }
        });
        return overdue;
    }

    /// <summary>"Seit 3 Tagen ist nichts mehr angekommen."</summary>
    public static string Describe(BackupTask task, DateTimeOffset now)
    {
        var days = Math.Max(1, (int)(now - (task.QuietSinceDate ?? now)).TotalDays);
        var since = days == 1 ? "Seit einem Tag" : $"Seit {days} Tagen";
        return task.LastRun is null ? $"{since} wartet der Job auf die erste Sicherung." : $"{since} ist nichts mehr angekommen.";
    }

    private static string Advise(ObjectKind? source) => source switch
    {
        ObjectKind.Proxmox => "Bitte in Proxmox unter „Datacenter → Backup“ nachsehen.",
        ObjectKind.Mac => "Bitte am Mac in den Einstellungen von Time Machine nachsehen.",
        _ => "Bitte am Computer nachsehen, ob MatBu dort noch läuft."
    };

    private static List<BackupTask> FindSilent(AppData data, DateTimeOffset now)
    {
        var watched = data.Tasks.Where(item => item.StartsAtSource && item.WarnAfterDays > 0 && item.OverdueDate == null).ToList()
            .Where(item => item.QuietSinceDate is { } since && now - since > TimeSpan.FromDays(item.WarnAfterDays) && item.State != "Läuft" && (item.Enabled || item.OwnerUserId > 0)).ToList();
        if (watched.All(item => item.OwnerUserId == 0)) return watched;
        // MatBu never enables the job of a computer; what counts is whether the computer is still connected.
        var connected = data.DesktopDevices.Where(item => item.TokenHash.Length > 0).Select(item => item.TaskId).ToHashSet();
        return [.. watched.Where(item => item.OwnerUserId == 0 || connected.Contains(item.Id))];
    }

    private static TransferJob NewRun(AppData data, PersistentStore store, BackupTask task, BackupObject target, DateTimeOffset created, DateTimeOffset now)
    {
        var source = data.Objects.FirstOrDefault(item => item.Id == task.SourceId);
        return new TransferJob
        {
            Id = store.NextId(data.TransferJobs.Select(item => item.Id)), TaskId = task.Id, TaskName = task.Name, TransferId = Guid.NewGuid().ToString("N"), Method = task.Method,
            SourceObjectId = task.SourceId, SourceObjectName = source?.Name ?? task.Name, SourceObjectKind = source?.Kind.ToString() ?? "", SourceInstanceName = source?.Name ?? task.Name,
            TargetObjectId = target.Id, TargetObjectName = target.Name, TargetObjectKind = target.Kind.ToString(), TargetLocation = target.Location,
            TargetInstanceId = target.InstanceId, TargetInstanceName = data.Instances.FirstOrDefault(item => item.Id == target.InstanceId)?.Name ?? "", CreateDate = created, UpdateDate = now
        };
    }
}
