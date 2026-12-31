using MatBu.Models;
using MatBu.Services;

namespace MatBu.Logic;

/// <summary>The runs of one day of the activity chart.</summary>
public sealed record DashboardActivityDay(
    DateOnly Date,
    string Label,
    int CompletedBackups,
    int CompletedRestores,
    int FailedJobs,
    long TransferredBytes)
{
    public int Total => CompletedBackups + CompletedRestores + FailedJobs;
}

/// <summary>An instance and whether it counts as online (the primary always; a secondary that reported in the last 30 seconds).</summary>
public sealed record DashboardInstance(MatBuInstance Instance, bool Online);

/// <summary>A job with the space its versions take; <see cref="CanBrowse"/> when its files can be browsed (not for Proxmox native backups).</summary>
public sealed record DashboardTask(BackupTask Task, BackupStorageMetrics Storage, bool CanBrowse);

/// <summary>A job whose source starts itself and has been silent for too long.</summary>
/// <param name="ComputerId">The computer of a person, else 0.</param>
public sealed record DashboardSilence(BackupTask Task, string Text, long ComputerId);

/// <summary>Everything the dashboard shows, read at one moment.</summary>
/// <param name="ActiveJobs">The runs that are at work and those that wait for a Secondary.</param>
public sealed record DashboardOverview(
    IReadOnlyList<TransferJob> ActiveJobs,
    IReadOnlyList<TransferJob> RecentJobs,
    IReadOnlyList<DashboardActivityDay> ActivityDays,
    IReadOnlyList<DashboardInstance> Instances,
    IReadOnlyList<BackupObject> ObjectsNeedingAttention,
    IReadOnlyList<DashboardTask> Tasks,
    int ObjectCount,
    int HealthyObjects,
    int CompletedBackups24Hours,
    int FailedJobs24Hours,
    long TransferredBytes24Hours)
{
    public IReadOnlyList<DashboardSilence> Silent { get; init; } = [];

    public int AttentionObjectCount => ObjectCount - HealthyObjects;

    public int OnlineInstances => Instances.Count(item => item.Online);

    /// <summary>The highest bar of the activity chart (at least 1, so an empty week draws no division by zero).</summary>
    public int MaxActivityValue => Math.Max(1, ActivityDays.Select(day => day.Total).DefaultIfEmpty(0).Max());
}

/// <summary>The figures and lists of the dashboard, for administrators and operators; the role User has the page of its own computers instead.</summary>
public static class DashboardLogic
{
    public const int RecentRunCount = 6;
    public const int TaskCount = 6;
    public const int AttentionObjectLimit = 3;

    private static readonly string[] DayNames = ["So", "Mo", "Di", "Mi", "Do", "Fr", "Sa"];

    /// <summary>What an administrator has to enter again because MatBu cannot read it any more.</summary>
    public static IReadOnlyList<string> LostHints(Biz biz)
    {
        if (!biz.IsAdmin) return [];
        var hints = new List<string>();
        var (objects, secondaries) = biz.Store.UnreadableSecrets();
        if (objects.Count > 0) hints.Add($"Das Passwort ist nicht mehr lesbar. Bitte neu eingeben: {string.Join(", ", objects)}");
        if (secondaries.Count > 0) hints.Add($"Das Token ist nicht mehr lesbar. Bitte neu erzeugen: {string.Join(", ", secondaries)}");
        foreach (var (key, label) in SettingsLogic.StoredAreas)
            if (SettingsLogic.LostHint(biz, key) is { } hint) hints.Add($"{label}: {hint}");
        return hints;
    }

    public static DashboardOverview Overview(Biz biz) => Overview(biz, DateTimeOffset.Now);

    /// <summary>The dashboard as of <paramref name="now"/> (the days of the chart are local days of the server).</summary>
    public static DashboardOverview Overview(Biz biz, DateTimeOffset now)
    {
        biz.RequireEditor();
        // The overview tables only: the chunk and file catalogs that a full read also loads are not needed here.
        var data = biz.Store.ReadOverview();
        var cutoff = now.AddHours(-24);
        var onlineCutoff = now.ToUniversalTime().AddSeconds(-30);
        var objects = data.Objects.Where(item => item.OwnerUserId == 0).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var healthyObjects = objects.Count(item => item.Status == ObjectStatus.Healthy);

        var tasks = data.Tasks
            .Where(item => item.OwnerUserId == 0)
            .OrderByDescending(item => item.UpdateDate)
            .Take(TaskCount)
            .Select(task => new DashboardTask(
                task,
                BackupStorageMetricsCalculator.Calculate(data, task.Id, task.Token),
                BackupTaskRow.HasReadableVersions(task)))
            .ToList();

        var instances = data.Instances
            .OrderBy(item => item.Role)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => new DashboardInstance(item, IsOnline(item, onlineCutoff)))
            .ToList();

        var runs = data.TransferJobs;
        return new DashboardOverview(
            runs.Where(item => TransferJobLogic.IsActive(item.State)).OrderByDescending(item => item.UpdateDate).ToList(),
            runs.OrderByDescending(item => item.UpdateDate).Take(RecentRunCount).ToList(),
            Activity(runs, now),
            instances,
            objects.Where(item => item.Status != ObjectStatus.Healthy).Take(AttentionObjectLimit).ToList(),
            tasks,
            objects.Count,
            healthyObjects,
            runs.Count(item => TransferJobLogic.IsBackupVersion(item) && item.UpdateDate >= cutoff),
            runs.Count(item => item.State == TransferJobLogic.Failed && item.UpdateDate >= cutoff),
            runs.Where(item => item.State == TransferJobLogic.Completed && item.UpdateDate >= cutoff).Sum(item => item.BytesTransferred))
        {
            Silent = [.. data.Tasks.Where(item => item is { StartsAtSource: true, OverdueDate: not null } && (item.Enabled || item.OwnerUserId > 0)).OrderBy(item => item.QuietSinceDate).ToList()
                .Select(item => new DashboardSilence(item, SourceJobs.Describe(item, now), item.OwnerUserId > 0 ? data.DesktopDevices.FirstOrDefault(device => device.TaskId == item.Id)?.Id ?? 0 : 0))]
        };
    }

    public static bool IsOnline(MatBuInstance instance, DateTimeOffset onlineCutoff) =>
        instance.Role == InstanceRole.Primary ||
        (instance.Enabled && instance.Status == InstanceStatus.Online && instance.LastSeenDate >= onlineCutoff);

    private static IReadOnlyList<DashboardActivityDay> Activity(IReadOnlyList<TransferJob> runs, DateTimeOffset now)
    {
        var byDay = runs.ToLookup(item => DateOnly.FromDateTime(item.UpdateDate.InAppZone().Date));
        var today = DateOnly.FromDateTime(now.InAppZone().Date);
        var days = new List<DashboardActivityDay>();
        for (var offset = 6; offset >= 0; offset--)
        {
            var date = today.AddDays(-offset);
            var dayRuns = byDay[date].ToList();
            days.Add(new DashboardActivityDay(
                date,
                $"{DayNames[(int)date.DayOfWeek]} {date:dd.MM}",
                dayRuns.Count(TransferJobLogic.IsBackupVersion),
                dayRuns.Count(item => item.State == TransferJobLogic.Completed && TransferJobLogic.IsRestore(item)),
                dayRuns.Count(item => item.State == TransferJobLogic.Failed),
                dayRuns.Where(item => item.State == TransferJobLogic.Completed).Sum(item => item.BytesTransferred)));
        }

        return days;
    }
}
