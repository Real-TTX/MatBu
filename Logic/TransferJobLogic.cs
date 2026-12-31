using System.Globalization;
using MatBu.Models;
using MatBu.Services;

namespace MatBu.Logic;

/// <summary>
/// A run of the history with the names it shows: from the snapshot the run took when it started and, for runs older than the snapshot,
/// from the job, objects and instances of today.
/// </summary>
public sealed record TransferJobRow(
    TransferJob Job,
    string TaskName,
    IReadOnlyList<JobLabelSnapshot> Labels,
    string SourceObjectName,
    string TargetObjectName,
    string SourceInstanceName,
    string TargetInstanceName,
    string Destination);

/// <summary>The filter of the history: free text, a state (empty or "Alle" for every state), a tag and the sort ("updated" or "task").</summary>
public sealed record TransferJobFilter(string? Search = null, string? State = null, long? LabelId = null, string? Sort = null);

/// <summary>The runs of the history and the tags its filter offers.</summary>
public sealed record TransferJobHistory(IReadOnlyList<TransferJobRow> Rows, IReadOnlyList<JobLabel> Labels);

/// <summary>One end of a run's route as the run page shows it.</summary>
public sealed record RunEndpoint(string ObjectName, string Kind, string Location, string InstanceName);

/// <summary>A run with its steps and its route resolved for display.</summary>
/// <param name="LineLimitMbit">What the limits of the lines on its way allow it now, while it runs; null = no limit.</param>
public sealed record TransferJobDetail(
    TransferJob Job,
    IReadOnlyList<JobStep> Steps,
    string TaskName,
    RunEndpoint Source,
    RunEndpoint Target,
    bool IsCrossInstance,
    string ActualDestination,
    int? LineLimitMbit);

public enum CancelOutcome
{
    /// <summary>The run was asked to stop (or had been asked already); the executor ends it.</summary>
    Requested,

    NotFound,

    /// <summary>The run has ended: only one that runs or waits can be cancelled.</summary>
    NotRunning,
}

/// <summary>
/// The runs of the jobs (TransferJob): the history, one run with its steps, the live values of the pages and cancelling a running run.
/// Everyone reads the runs of their own computers; administrators and operators read all, cancel them or schedule a failed job again.
/// </summary>
public static class TransferJobLogic
{
    public const string Running = "Running";
    /// <summary>It waits for a Secondary that is out of contact, and goes on by itself.</summary>
    public const string Waiting = "Queued";
    public const string Completed = "Completed";
    public const string Failed = "Fehler";
    public const string Cancelled = "Abgebrochen";

    /// <summary>The states the history filters by.</summary>
    public static IReadOnlyList<string> States { get; } = [Running, Waiting, Completed, Failed, Cancelled];

    public static bool IsActive(string state) => state is Running or Waiting;

    /// <summary>A run that waits for its Secondary for longer than this is worth an alarm; it is no failure yet.</summary>
    public static readonly TimeSpan LongWait = TimeSpan.FromHours(1);

    /// <summary>A run that waits keeps the time at which it began to. One whose Secondary is back only waits for its turn.</summary>
    public static bool WaitsForLong(TransferJob job, DateTimeOffset now) => job.State == Waiting && job.Phase != JobPhase.Queued && now - job.UpdateDate >= LongWait;

    /// <summary>A restore writes into a target from a backup version; its source is that version, not an object.</summary>
    public static bool IsRestore(TransferJob job) => job.SourceObjectKind.Equals("BackupVersion", StringComparison.OrdinalIgnoreCase);

    /// <summary>A version in a repository that no job of this MatBu has made: Proxmox sent it on its own schedule, or it was read in from another MatBu.</summary>
    public static bool IsWithoutTask(TransferJob job) => job.TaskId == 0 && job.Method == BackupMethod.Deduplicated && job.SnapshotId > 0;

    /// <summary>A finished backup whose data is still there: a version that can be browsed and restored.</summary>
    public static bool IsBackupVersion(TransferJob job) =>
        (job.TaskId > 0 || IsWithoutTask(job)) &&
        !job.RetentionExpired &&
        job.State.Equals(Completed, StringComparison.OrdinalIgnoreCase) &&
        !IsRestore(job) &&
        !string.IsNullOrWhiteSpace(job.ResolvedDestination);

    /// <summary>A version that can be opened. Of a run of Proxmox these are the guests it has saved, whether or not it got through to its end.</summary>
    public static bool IsRestorable(TransferJob job) =>
        IsBackupVersion(job) ||
        job is { Method: BackupMethod.Deduplicated, SourceObjectKind: nameof(ObjectKind.Proxmox), TaskId: > 0, SnapshotId: > 0, RetentionExpired: false } &&
        !string.IsNullOrWhiteSpace(job.ResolvedDestination);

    /// <summary>The runs, newest change first; only those of <paramref name="ids"/> and in <paramref name="state"/> (several separated by commas) when given (the live pages ask for what they show).</summary>
    public static IReadOnlyList<TransferJob> List(Biz biz, IReadOnlyCollection<long>? ids = null, string? state = null)
    {
        biz.RequireSignedIn();
        var query = biz.Store.ReadOverview().TransferJobs.Where(job => biz.MaySee(job.OwnerUserId)).Select(biz.WithoutPlaces);
        if (ids is not null)
        {
            var wanted = ids.ToHashSet();
            query = query.Where(job => wanted.Contains(job.Id));
        }

        if (!string.IsNullOrWhiteSpace(state))
        {
            var states = state.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            query = query.Where(job => states.Contains(job.State));
        }

        return query.OrderByDescending(job => job.UpdateDate).ToList();
    }

    /// <summary>The history: every run that matches <paramref name="filter"/>, sorted as asked.</summary>
    public static TransferJobHistory History(Biz biz, TransferJobFilter filter)
    {
        biz.RequireSignedIn();
        var data = biz.Store.ReadOverview();
        var names = new RouteNames(data);
        var rows = data.TransferJobs.Where(job => biz.MaySee(job.OwnerUserId)).Select(biz.WithoutPlaces).Select(names.Row);

        if (filter.LabelId is { } labelId)
        {
            rows = rows.Where(row => row.Labels.Any(label => label.Id == labelId));
        }

        var search = filter.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            rows = rows.Where(row => Matches(row, search));
        }

        if (IsFilterValue(filter.State))
        {
            rows = rows.Where(row => row.Job.State.Equals(filter.State!.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        rows = filter.Sort == "task"
            ? rows.OrderBy(row => row.TaskName, StringComparer.OrdinalIgnoreCase).ThenByDescending(row => row.Job.UpdateDate)
            : rows.OrderByDescending(row => row.Job.UpdateDate);

        var labels = data.JobLabels.OrderBy(label => label.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new TransferJobHistory(rows.ToList(), labels);
    }

    /// <summary>One run with its steps in their order, or null.</summary>
    public static TransferJobDetail? Get(Biz biz, long id)
    {
        biz.RequireSignedIn();
        var data = biz.Store.ReadRun(id);
        var job = data.TransferJobs.FirstOrDefault(item => item.Id == id && biz.MaySee(item.OwnerUserId));
        if (job is null)
        {
            return null;
        }

        job = biz.WithoutPlaces(job);
        if (!biz.CanEdit) foreach (var step in data.JobSteps) step.Location = "";
        var steps = data.JobSteps.Where(step => step.TransferJobId == id && biz.MayRead(step, job.OwnerUserId)).OrderBy(step => step.Sequence).ToList();
        var task = data.Tasks.FirstOrDefault(item => item.Id == job.TaskId);
        var source = data.Objects.FirstOrDefault(item => item.Id == (job.SourceObjectId != 0 ? job.SourceObjectId : task?.SourceId ?? 0));
        var target = data.Objects.FirstOrDefault(item => item.Id == (job.TargetObjectId != 0 ? job.TargetObjectId : task?.TargetId ?? 0));
        var sourceInstanceId = job.SourceInstanceId != 0 ? job.SourceInstanceId : source?.InstanceId ?? 0;
        var targetInstanceId = job.TargetInstanceId != 0 ? job.TargetInstanceId : target?.InstanceId ?? 0;
        string? InstanceName(long instanceId) => data.Instances.FirstOrDefault(item => item.Id == instanceId)?.Name;

        var actualDestination = !string.IsNullOrWhiteSpace(job.ResolvedDestination)
            ? job.ResolvedDestination
            : job.State == Completed && !string.IsNullOrWhiteSpace(job.CheckpointPath) ? job.CheckpointPath : "Noch nicht geschrieben";

        return new TransferJobDetail(
            job,
            steps,
            FirstOf(job.TaskName, task?.Name, $"Job #{job.TaskId}"),
            new RunEndpoint(
                FirstOf(job.SourceObjectName, source?.Name, "Unbekannte Quelle"),
                job.OwnerUserId > 0 ? "Computer" : FirstOf(job.SourceObjectKind, source?.Kind.ToString(), "—"),
                FirstOf(job.SourceLocation, source?.Location, "—"),
                FirstOf(job.SourceInstanceName, InstanceName(sourceInstanceId), "Unbekannte Instanz")),
            new RunEndpoint(
                FirstOf(job.TargetObjectName, target?.Name, "Unbekanntes Ziel"),
                FirstOf(job.TargetObjectKind, target?.Kind.ToString(), "—"),
                FirstOf(job.TargetLocation, biz.CanEdit ? target?.Location : null, "—"),
                FirstOf(job.TargetInstanceName, InstanceName(targetInstanceId), "Unbekannte Instanz")),
            sourceInstanceId > 0 && targetInstanceId > 0 && sourceInstanceId != targetInstanceId,
            actualDestination,
            job.State == Running && sourceInstanceId != targetInstanceId ? LimitOf(job, data.Instances, sourceInstanceId, targetInstanceId) : null);
    }

    private static int? LimitOf(TransferJob job, IReadOnlyList<MatBuInstance> instances, long sourceInstanceId, long targetInstanceId)
    {
        // Proxmox sends straight to the receiver of the MatBu that has the target (ProxmoxAccessWorker), never over the line between the two.
        if (job.Method == BackupMethod.Deduplicated && job.SourceObjectKind == nameof(ObjectKind.Proxmox)) return null;
        var now = DateTimeOffset.UtcNow.InAppZone();
        int? At(long instanceId, LineDirection direction) => instances.FirstOrDefault(item => item.Id == instanceId) is { } site ? LineLimitRules.At(site, direction, now) : null;
        var (fromSource, toTarget) = (At(sourceInstanceId, LineDirection.FromSite), At(targetInstanceId, LineDirection.ToSite));
        return fromSource < toTarget ? fromSource : toTarget ?? fromSource;
    }

    /// <summary>
    /// Asks a run that runs or waits to stop: the executor and the commands of its secondary instances end it. The state is checked again inside the
    /// write, so a run that completes in the same moment is not marked as cancelling.
    /// </summary>
    public static CancelOutcome Cancel(Biz biz, long id)
    {
        biz.RequireSignedIn();
        var job = biz.Store.ReadOverview().TransferJobs.FirstOrDefault(item => item.Id == id);
        if (!biz.Owns(job?.OwnerUserId ?? 0)) biz.RequireEditor();
        if (job is null)
        {
            return CancelOutcome.NotFound;
        }

        if (!IsActive(job.State))
        {
            return CancelOutcome.NotRunning;
        }

        var applied = false;
        biz.Store.Update(data =>
        {
            var current = data.TransferJobs.FirstOrDefault(item => item.Id == id);
            if (current is null || !IsActive(current.State))
            {
                return;
            }

            current.CancelRequested = true;
            current.Phase = JobPhase.Cancelling;
            biz.Stamp(current, created: false);
            foreach (var command in data.SecondaryCommands.Where(command => command.TransferId == current.TransferId && command.State is "Queued" or "Running"))
            {
                command.CancelRequested = true;
                biz.Stamp(command, created: false);
            }

            applied = true;
        });
        return applied ? CancelOutcome.Requested : CancelOutcome.NotRunning;
    }

    /// <summary>Whether MatBu can start the job of this run again; what a source sends by itself only the source can.</summary>
    public static bool CanRetry(TransferJob job) => job.State == Failed && job.TaskId > 0 && job.OwnerUserId == 0 && !SourceJobs.IsFromSource(job);

    /// <summary>Schedules the job of a failed run to run again at once (the scheduler starts it and resumes from the checkpoint).</summary>
    public static void RetryTask(Biz biz, long taskId)
    {
        biz.RequireEditor();
        if (biz.Store.ReadOverview().Tasks.FirstOrDefault(task => task.Id == taskId && task.OwnerUserId == 0) is not { } known)
        {
            throw new BizException("Den Job gibt es nicht mehr.");
        }

        BackupTaskLogic.RequireStartable(known);

        biz.Store.Update(data =>
        {
            var task = data.Tasks.FirstOrDefault(item => item.Id == taskId);
            if (task is null)
            {
                return;
            }

            task.State = "Geplant";
            task.NextRetryDate = null;
            biz.Stamp(task, created: false);
        });
    }

    /// <summary>Whether a filter value filters at all ("Alle" is the old value of "every state").</summary>
    public static bool IsFilterValue(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Trim().Equals("Alle", StringComparison.OrdinalIgnoreCase);

    public static string FirstOf(string? first, string? second, string fallback) =>
        !string.IsNullOrWhiteSpace(first) ? first : !string.IsNullOrWhiteSpace(second) ? second : fallback;

    private static bool Matches(TransferJobRow row, string search) =>
        row.TaskName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        row.SourceObjectName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        row.TargetObjectName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        row.SourceInstanceName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        row.TargetInstanceName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        row.Destination.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        row.Job.Id.ToString(CultureInfo.InvariantCulture) == search.TrimStart('#') ||
        row.Labels.Any(label => label.Name.Contains(search, StringComparison.OrdinalIgnoreCase));

    /// <summary>Resolves the names of a run's route from its snapshot, falling back to the job, objects and instances of today.</summary>
    private sealed class RouteNames
    {
        private readonly Dictionary<long, BackupTask> _tasks;
        private readonly Dictionary<long, BackupObject> _objects;
        private readonly Dictionary<long, MatBuInstance> _instances;
        private readonly Dictionary<long, IReadOnlyList<JobLabelSnapshot>> _labelsByTask;

        public RouteNames(AppData data)
        {
            _tasks = data.Tasks.ToDictionary(item => item.Id);
            _objects = data.Objects.ToDictionary(item => item.Id);
            _instances = data.Instances.ToDictionary(item => item.Id);
            var labels = data.JobLabels.ToDictionary(label => label.Id);
            _labelsByTask = data.BackupTaskLabels
                .Where(item => labels.ContainsKey(item.JobLabelId))
                .GroupBy(item => item.BackupTaskId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<JobLabelSnapshot>)group
                        .Select(item => labels[item.JobLabelId])
                        .OrderBy(label => label.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(label => new JobLabelSnapshot(label.Id, label.Name, JobLabelSnapshots.NormalizeColor(label.Color)))
                        .ToList());
        }

        public TransferJobRow Row(TransferJob job)
        {
            var task = _tasks.GetValueOrDefault(job.TaskId);
            var source = _objects.GetValueOrDefault(job.SourceObjectId != 0 ? job.SourceObjectId : task?.SourceId ?? 0);
            var target = _objects.GetValueOrDefault(job.TargetObjectId != 0 ? job.TargetObjectId : task?.TargetId ?? 0);
            var snapshotLabels = JobLabelSnapshots.Parse(job.LabelSnapshotJson);
            return new TransferJobRow(
                job,
                FirstOf(job.TaskName, task?.Name, $"Job #{job.TaskId}"),
                snapshotLabels.Count > 0 ? snapshotLabels : _labelsByTask.GetValueOrDefault(job.TaskId) ?? [],
                FirstOf(job.SourceObjectName, source?.Name, "Unbekannte Quelle"),
                FirstOf(job.TargetObjectName, target?.Name, "Unbekanntes Ziel"),
                FirstOf(job.SourceInstanceName, InstanceName(source), "Unbekannte Instanz"),
                FirstOf(job.TargetInstanceName, InstanceName(target), "Unbekannte Instanz"),
                FirstOf(job.ResolvedDestination, job.TargetLocation, target?.Location ?? "—"));
        }

        private string? InstanceName(BackupObject? item) => item is null ? null : _instances.GetValueOrDefault(item.InstanceId)?.Name;
    }
}
