using System.Text.Json;
using MatBu.Controls;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;

namespace MatBu.Logic;

/// <summary>The filter of the job list, named like the query of the page (Search, StatusFilter, LabelId, Sort, PageNumber).</summary>
public sealed record BackupTaskQuery(string? Search = null, string? StatusFilter = null, long? LabelId = null, string? Sort = null, int PageNumber = 1);

/// <summary>A job of the list with what its row shows: the route by name, its tags, the storage it takes and its latest restorable version.</summary>
public sealed record BackupTaskRow(
    BackupTask Task,
    string SourceName,
    string SourceInstanceName,
    string TargetName,
    string TargetInstanceName,
    IReadOnlyList<JobLabel> Labels,
    BackupStorageMetrics Storage,
    long? LatestVersionId,
    string? WaitsForMac = null,
    string? WaitingPhase = null)
{
    public string ScheduleText => BackupSchedule.Normalize(Task.Schedule);

    public string MethodSummary
    {
        get
        {
            var folders = SourceSelection.Parse(Task.SourceSelectionJson).Count;
            var selection = folders == 0 ? "gesamtes Object" : $"{folders} Ordner";
            return BackupMethodPolicy.IsChunked(Task.Method)
                ? $"{BackupMethodPolicy.Label(Task.Method)} · {Task.ChunkSizeMiB} MiB · {selection}"
                : $"{BackupMethodPolicy.Label(Task.Method)} · {selection}";
        }
    }

    /// <summary>A native Proxmox backup lives in the PBS; the file explorer of MatBu cannot open it.</summary>
    public bool HasExplorer => Task.Method != BackupMethod.ProxmoxNative;
}

/// <summary>What the job form offers to choose from: the objects (grouped by their instance) and the tags.</summary>
public sealed record BackupTaskFormOptions(IReadOnlyList<BackupObject> Objects, IReadOnlyList<MatBuInstance> Instances, IReadOnlyList<JobLabel> Labels)
{
    public static BackupTaskFormOptions Empty { get; } = new([], [], []);

    public IEnumerable<BackupObject> Sources => Objects.Where(item => item.Direction != ObjectDirection.Target);

    public IEnumerable<BackupObject> Targets => Objects.Where(item => item.Direction != ObjectDirection.Source);

    public IEnumerable<BackupObject> SourceOnly => Objects.Where(item => item.Direction == ObjectDirection.Source);

    public string InstanceName(long instanceId) => Instances.FirstOrDefault(instance => instance.Id == instanceId)?.Name ?? "Unbekannte Instanz";
}

/// <summary>
/// The schedule the way the form edits it: Interval (every <see cref="Interval"/> minutes or hours), Daily or Weekly at <see cref="Time"/>
/// on the <see cref="Weekdays"/> (names of <see cref="DayOfWeek"/>). The job itself keeps the normalized text ("Täglich · 02:00").
/// </summary>
public sealed record ScheduleChoice(string Kind, int Interval, string IntervalUnit, string Time, IReadOnlyList<string> Weekdays)
{
    public const string IntervalKind = "Interval";
    public const string DailyKind = "Daily";
    public const string WeeklyKind = "Weekly";

    public static ScheduleChoice From(string? schedule)
    {
        if (!BackupSchedule.TryParse(schedule, out var definition))
        {
            BackupSchedule.TryParse(BackupSchedule.Default, out definition);
        }

        var kind = definition.Kind switch
        {
            BackupScheduleKind.IntervalMinutes or BackupScheduleKind.IntervalHours => IntervalKind,
            BackupScheduleKind.Weekly => WeeklyKind,
            _ => DailyKind,
        };
        return new ScheduleChoice(
            kind,
            definition.IntervalValue > 0 ? definition.IntervalValue : 2,
            definition.Kind == BackupScheduleKind.IntervalMinutes ? "Minutes" : "Hours",
            definition.Time.ToString("HH:mm"),
            definition.EffectiveDays.Select(day => day.ToString()).ToList());
    }

    /// <summary>The normalized schedule text; a choice that makes no schedule is a <see cref="BizException"/> at the field Schedule.</summary>
    public string ToSchedule()
    {
        if (!BackupSchedule.TryBuild(Kind, Interval, IntervalUnit, Time, Weekdays, out var schedule, out var error))
        {
            throw new BizException(error ?? "Der Zeitplan ist ungültig.", nameof(BackupTask.Schedule));
        }

        return schedule;
    }
}

/// <summary>A job as the form edits it: the job, its tags, the chosen folders of the source and the schedule in its parts.</summary>
public sealed record BackupTaskEdit(BackupTask Task, IReadOnlyList<long> LabelIds, IReadOnlyList<string> SourcePaths, ScheduleChoice Schedule);

public enum RunNowResult
{
    Planned,
    AlreadyPlanned,
    NotFound,
}

/// <summary>
/// The backup jobs: list, form, save, delete and "run now". Only administrators and operators see, create, change, run
/// and delete them. The Docker consistency control and the pre/post commands (they run inside containers) are for administrators only:
/// nobody else sees the commands or changes the consistency settings.
/// </summary>
public static class BackupTaskLogic
{
    public const int MaxNameLength = 200;
    public const string SortByName = "name";
    public const string SortByUpdated = "updated";
    public const string PlannedState = "Geplant";

    /// <summary>The states a job goes through (the status filter of the list).</summary>
    public static IReadOnlyList<string> States { get; } = ["Bereit", PlannedState, "Läuft", "Wartet auf Wiederholung", "Gesichert", "Fehler", "Abgebrochen"];

    /// <summary>The chunk sizes of the block based methods.</summary>
    public static IReadOnlyList<int> ChunkSizesMiB { get; } = [4, 8, 16, 32];

    /// <summary>How many versions a deduplicated job may be told to keep at least.</summary>
    public const int MaxKeepAtLeast = 1000;

    /// <summary>The retention periods the form offers (a job may keep another one that was set through the API).</summary>
    public static IReadOnlyList<string> RetentionChoices { get; } = ["30 Tage", "12 Monate", "8 Wochen"];

    private static readonly ObjectKind[] BrowsableKinds = [ObjectKind.LocalFolder, ObjectKind.Smb, ObjectKind.DockerVolume, ObjectKind.Proxmox];

    /// <summary>One page of the job list after search, status, tag and sort.</summary>
    public static PagedList<BackupTaskRow> List(Biz biz, BackupTaskQuery query)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        var tasks = data.Tasks.Where(IsPlanned);
        if (query.LabelId is { } labelId)
        {
            var taskIds = data.BackupTaskLabels.Where(item => item.JobLabelId == labelId).Select(item => item.BackupTaskId).ToHashSet();
            tasks = tasks.Where(task => taskIds.Contains(task.Id));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            tasks = tasks.Where(task => task.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query.StatusFilter) && query.StatusFilter != "Alle")
        {
            tasks = tasks.Where(task => task.State.Equals(query.StatusFilter, StringComparison.OrdinalIgnoreCase));
        }

        tasks = query.Sort == SortByUpdated
            ? tasks.OrderByDescending(task => task.UpdateDate)
            : tasks.OrderBy(task => task.Name, StringComparer.CurrentCultureIgnoreCase);

        var page = PagedList<BackupTask>.Create(tasks, query.PageNumber);
        var shownIds = page.Items.Select(task => task.Id).ToHashSet();
        var objects = data.Objects.ToDictionary(item => item.Id);
        var instanceNames = data.Instances.ToDictionary(instance => instance.Id, instance => instance.Name);
        var labels = data.JobLabels.ToDictionary(label => label.Id);
        var latestVersions = data.TransferJobs
            .Where(job => shownIds.Contains(job.TaskId) && TransferJobLogic.IsRestorable(job))
            .GroupBy(job => job.TaskId)
            .ToDictionary(group => group.Key, group => group.MaxBy(job => job.CreateDate)!.Id);

        // A run that bridges an outage still counts as running for the first half hour.
        var waiting = data.TransferJobs
            .Where(job => job.State == TransferJobLogic.Waiting || job.State == TransferJobLogic.Running && (job.Phase == JobPhase.WaitingFor(job.SourceInstanceName) || job.Phase == JobPhase.WaitingFor(job.TargetInstanceName)))
            .ToLookup(job => job.TaskId, job => job.Phase);

        string ObjectName(long id) => objects.TryGetValue(id, out var item) ? item.Name : $"Object #{id}";
        string InstanceName(long objectId) => !objects.TryGetValue(objectId, out var item)
            ? "Unbekannt"
            : instanceNames.GetValueOrDefault(item.InstanceId, "Unbekannte Instanz");

        var rows = page.Items.Select(task => new BackupTaskRow(
                Redact(biz, task),
                ObjectName(task.SourceId),
                InstanceName(task.SourceId),
                ObjectName(task.TargetId),
                InstanceName(task.TargetId),
                data.BackupTaskLabels
                    .Where(item => item.BackupTaskId == task.Id && labels.ContainsKey(item.JobLabelId))
                    .Select(item => labels[item.JobLabelId])
                    .OrderBy(label => label.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                BackupStorageMetricsCalculator.Calculate(data, task.Id, task.Token),
                latestVersions.TryGetValue(task.Id, out var versionId) ? versionId : null,
                task.State == PlannedState ? TimeMachineRules.FindWriter(data, task, Biz.Now)?.Name : null,
                waiting[task.Id].FirstOrDefault()))
            .ToList();

        return new PagedList<BackupTaskRow>
        {
            Items = rows,
            PageNumber = page.PageNumber,
            TotalPages = page.TotalPages,
            TotalItems = page.TotalItems,
            PageSize = page.PageSize,
        };
    }

    /// <summary>All jobs with their tag ids (the API).</summary>
    public static IReadOnlyList<BackupTask> All(Biz biz)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        var tasks = data.Tasks.Where(IsPlanned).ToList();
        foreach (var task in tasks)
        {
            task.LabelIds = LabelIdsOf(data, task.Id);
            Redact(biz, task);
        }

        return tasks;
    }

    /// <summary>A job that people set up here. Those of computers (<see cref="BackupTask.OwnerUserId"/>) come and go with the computer and stand on its page.</summary>
    private static bool IsPlanned(BackupTask task) => task.OwnerUserId == 0;

    /// <summary>The job with its tag ids, or null.</summary>
    public static BackupTask? Get(Biz biz, long id)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        var task = data.Tasks.FirstOrDefault(item => item.Id == id && IsPlanned(item));
        if (task is null)
        {
            return null;
        }

        task.LabelIds = LabelIdsOf(data, id);
        return Redact(biz, task);
    }

    /// <summary>A job for the form (<paramref name="id"/> null: the defaults of a new one), or null when it does not exist.</summary>
    public static BackupTaskEdit? GetForEdit(Biz biz, long? id)
    {
        biz.RequireEditor();
        var task = id is null ? NewTask() : Get(biz, id.Value);
        if (task is null)
        {
            return null;
        }

        if (BackupMethodPolicy.IsChunked(task.Method) && !ChunkSizesMiB.Contains(task.ChunkSizeMiB))
        {
            task.ChunkSizeMiB = 8;
        }

        task.Schedule = BackupSchedule.Normalize(task.Schedule);
        return new BackupTaskEdit(task, task.LabelIds, SourceSelection.Parse(task.SourceSelectionJson), ScheduleChoice.From(task.Schedule));
    }

    /// <summary>The objects, instances and tags the form offers.</summary>
    public static BackupTaskFormOptions FormOptions(Biz biz)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        return new BackupTaskFormOptions(
            data.Objects.Where(item => item.OwnerUserId == 0).ToList(),
            data.Instances.OrderBy(instance => instance.Role).ThenBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            data.JobLabels.OrderBy(label => label.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>The form's way to <see cref="Save(Biz, long?, BackupTask)"/>: the schedule from its parts, the folders as a list.</summary>
    public static BackupTask Save(Biz biz, long? id, BackupTaskEdit edit)
    {
        biz.RequireEditor();
        var input = edit.Task;
        input.Schedule = edit.Schedule.ToSchedule();
        input.SourceSelectionJson = SourceSelection.Serialize(edit.SourcePaths);
        input.LabelIds = edit.LabelIds.ToList();
        return Save(biz, id, input);
    }

    /// <summary>
    /// Creates (<paramref name="id"/> null) or changes a job after checking every rule, and answers the stored job. The tags come from
    /// <see cref="BackupTask.LabelIds"/>; state, token and run dates are not taken from <paramref name="input"/>. A broken rule is a
    /// <see cref="BizException"/> at the property of <see cref="BackupTask"/> it concerns.
    /// </summary>
    public static BackupTask Save(Biz biz, long? id, BackupTask input)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        var existing = id is null ? null : data.Tasks.FirstOrDefault(task => task.Id == id && IsPlanned(task)) ?? throw new BizException("Den Job gibt es nicht mehr.");
        var values = Validate(biz, data, existing, input);
        var labelIds = (input.LabelIds ?? []).Distinct().ToList();
        if (labelIds.Any(labelId => data.JobLabels.All(label => label.Id != labelId)))
        {
            throw new BizException("Mindestens ein ausgewählter Tag existiert nicht.", nameof(BackupTask.LabelIds));
        }

        var timeZone = biz.Service<GeneralSettingsStore>().ResolveTimeZone();
        BackupTask? saved = null;
        biz.Store.Update(current =>
        {
            var task = existing is null ? null : current.Tasks.FirstOrDefault(item => item.Id == existing.Id) ?? throw new BizException("Den Job gibt es nicht mehr.");
            if (task is null)
            {
                task = new BackupTask { Id = biz.Store.NextId(current.Tasks.Select(item => item.Id)) };
                biz.Stamp(task, created: true);
                current.Tasks.Add(task);
            }
            else
            {
                biz.Stamp(task, created: false);
            }

            CopyEditableFields(values, task);
            task.NextRunDate = task.Enabled ? BackupSchedule.GetNextOccurrenceUtc(task.Schedule, task.UpdateDate, timeZone) : null;
            AssignLabels(biz, current, task.Id, labelIds);
            saved = task;
        });

        saved!.LabelIds = labelIds;
        return Redact(biz, saved);
    }

    /// <summary>Deletes a job and its tag assignments; false when there was none.</summary>
    public static bool Delete(Biz biz, long id)
    {
        biz.RequireEditor();
        var removed = false;
        biz.Store.Update(current =>
        {
            removed = current.Tasks.RemoveAll(task => task.Id == id && IsPlanned(task)) > 0;
            if (removed) current.BackupTaskLabels.RemoveAll(item => item.BackupTaskId == id);
        });
        return removed;
    }

    /// <summary>Plans the job for an immediate run (the executor picks up jobs in the state "Geplant").</summary>
    public static RunNowResult RunNow(Biz biz, long id)
    {
        biz.RequireEditor();
        var task = biz.Store.Read().Tasks.FirstOrDefault(item => item.Id == id && IsPlanned(item));
        if (task is null)
        {
            return RunNowResult.NotFound;
        }

        if (task.State == PlannedState)
        {
            return RunNowResult.AlreadyPlanned;
        }

        var result = RunNowResult.NotFound;
        biz.Store.Update(current =>
        {
            var planned = current.Tasks.FirstOrDefault(item => item.Id == id);
            if (planned is null)
            {
                return;
            }

            if (planned.State == PlannedState)
            {
                result = RunNowResult.AlreadyPlanned;
                return;
            }

            planned.State = PlannedState;
            planned.NextRetryDate = null;
            biz.Stamp(planned, created: false);
            result = RunNowResult.Planned;
        });
        return result;
    }

    /// <summary>
    /// Somebody has looked at the source that had lost a large part of its files, and it is right that way: old versions are deleted again.
    /// </summary>
    public static bool ReleaseRetention(Biz biz, long id)
    {
        biz.RequireEditor();
        var released = false;
        biz.Store.Update(current =>
        {
            if (current.Tasks.FirstOrDefault(item => item.Id == id) is not { RetentionHold: true } task)
            {
                return;
            }

            task.RetentionHold = false;
            biz.Stamp(task, created: false);
            released = true;
        });
        return released;
    }

    /// <summary>The folders of a source for the folder picker of the form; on a secondary instance the secondary reads them.</summary>
    public static async Task<SourceBrowseResult> BrowseSourceAsync(Biz biz, long objectId, string? path, CancellationToken cancellationToken)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        var source = data.Objects.FirstOrDefault(item => item.Id == objectId) ?? throw new BizException("Das Quell-Object wurde nicht gefunden.");
        var instance = data.Instances.FirstOrDefault(item => item.Id == source.InstanceId) ?? throw new BizException("Die zugeordnete Instanz wurde nicht gefunden.");
        if (!BrowsableKinds.Contains(source.Kind))
        {
            throw new BizException("Für diesen Quelltyp ist keine Ordnerauswahl verfügbar.");
        }

        try
        {
            var credential = biz.Store.GetSmbCredential(source.Id);
            if (instance.Role == InstanceRole.Primary)
            {
                return await biz.Service<SourceBrowserService>().BrowseAsync(source, path, credential, cancellationToken);
            }

            var commands = biz.Service<SecondaryCommandService>();
            var request = new SourceBrowseRequest(source.Kind, source.Location, path ?? "", credential?.Username, credential?.Password);
            var commandId = commands.Queue(instance.Id, SecondaryCommandKind.BrowseSource, Guid.NewGuid().ToString("N"), request);
            var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
            if (command.State != "Completed")
            {
                throw new BizException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte den Ordner nicht laden." : command.Error);
            }

            return JsonSerializer.Deserialize<SourceBrowseResult>(command.ResultJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new BizException("Die Secondary lieferte keine Ordnerliste.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new BizException(exception.Message);
        }
    }

    /// <summary>The defaults of a new job.</summary>
    public static BackupTask NewTask() => new()
    {
        Method = BackupMethod.Deduplicated,
        ChunkSizeMiB = 8,
        Compression = BackupCompression.None,
        KeepAtLeast = 3,
    };

    /// <summary>Checks <paramref name="input"/> and answers its editable values, normalized (trimmed, the options of the method only).</summary>
    private static BackupTask Validate(Biz biz, AppData data, BackupTask? existing, BackupTask input)
    {
        var values = new BackupTask();
        CopyEditableFields(input, values);

        values.Name = (values.Name ?? string.Empty).Trim();
        if (values.Name.Length == 0)
        {
            throw new BizException("Bitte gib dem Job einen Namen.", nameof(BackupTask.Name));
        }

        if (values.Name.Length > MaxNameLength)
        {
            throw new BizException($"Der Name darf höchstens {MaxNameLength} Zeichen lang sein.", nameof(BackupTask.Name));
        }

        ValidateRoute(data, values);
        ValidateMethod(values);
        ValidateRepository(data, values);
        ValidateConsistency(biz, existing, values);

        if (!BackupSchedule.TryParse(values.Schedule, out _))
        {
            throw new BizException("Der Zeitplan ist ungültig.", nameof(BackupTask.Schedule));
        }

        values.Schedule = BackupSchedule.Normalize(values.Schedule);
        values.SourceSelectionJson = SourceSelection.Serialize(SourceSelection.Parse(values.SourceSelectionJson));
        values.Retention = string.IsNullOrWhiteSpace(values.Retention) ? RetentionChoices[0] : values.Retention.Trim();

        if (values.MaxRetryAttempts is < 1 or > 20)
        {
            throw new BizException("Es sind 1 bis 20 Versuche erlaubt. Mit 1 ist die automatische Wiederholung deaktiviert.", nameof(BackupTask.MaxRetryAttempts));
        }

        if (values.RetryDelayMinutes is < 1 or > 1440)
        {
            throw new BizException("Die Basis-Wartezeit muss zwischen 1 und 1440 Minuten liegen.", nameof(BackupTask.RetryDelayMinutes));
        }

        return values;
    }

    private static void ValidateRoute(AppData data, BackupTask values)
    {
        var source = data.Objects.FirstOrDefault(item => item.Id == values.SourceId)
            ?? throw new BizException("Bitte eine vorhandene Quelle auswählen.", nameof(BackupTask.SourceId));
        var target = data.Objects.FirstOrDefault(item => item.Id == values.TargetId)
            ?? throw new BizException("Bitte ein vorhandenes Ziel auswählen.", nameof(BackupTask.TargetId));
        if (source.Direction == ObjectDirection.Target)
        {
            throw new BizException("Das ausgewählte Object kann nicht als Quelle verwendet werden.", nameof(BackupTask.SourceId));
        }

        if (target.Direction == ObjectDirection.Source)
        {
            throw new BizException("Das ausgewählte Object kann nicht als Ziel verwendet werden.", nameof(BackupTask.TargetId));
        }

        if (source.Id == target.Id)
        {
            throw new BizException("Quelle und Ziel müssen unterschiedlich sein.", nameof(BackupTask.TargetId));
        }

        if (!Enum.IsDefined(values.Method))
        {
            throw new BizException("Bitte eine gültige Backup-Methode auswählen.", nameof(BackupTask.Method));
        }

        var routeError = BackupRoutePolicy.Validate(values, source, target);
        if (routeError is not null)
        {
            throw new BizException(routeError, nameof(BackupTask.Method));
        }

        if (values.Method != BackupMethod.Deduplicated && RepositoryRules.IsEncrypted(data, target))
        {
            throw new BizException(RepositoryRules.OnlyThroughRepository, nameof(BackupTask.Method));
        }
    }

    /// <summary>Only the options of the chosen method count: chunk size for the block based ones, compression for Full.</summary>
    private static void ValidateMethod(BackupTask values)
    {
        if (values.Method == BackupMethod.Full)
        {
            values.ChunkSizeMiB = 0;
            if (!Enum.IsDefined(values.Compression))
            {
                throw new BizException("Bitte ein gültiges Kompressionsprofil auswählen.", nameof(BackupTask.Compression));
            }

            return;
        }

        values.Compression = BackupCompression.None;
        if (values.Method is BackupMethod.ProxmoxNative or BackupMethod.Deduplicated)
        {
            values.ChunkSizeMiB = 0;
            return;
        }

        if (!BackupMethodPolicy.IsChunked(values.Method)) throw BackupMethodPolicy.Unknown(values.Method);
        if (!ChunkSizesMiB.Contains(values.ChunkSizeMiB))
        {
            throw new BizException("Für blockbasierte Methoden sind 4, 8, 16 oder 32 MiB erlaubt.", nameof(BackupTask.ChunkSizeMiB));
        }
    }

    /// <summary>What only deduplicated jobs have: the number of versions that always stay, and a second repository that gets a copy.</summary>
    private static void ValidateRepository(AppData data, BackupTask values)
    {
        values.CopyRetention = values.CopyRetention?.Trim() ?? string.Empty;
        // Guests of Proxmox lie in the repository beside those Proxmox sends by itself; how long they stay and where a copy goes is set at the access.
        var isProxmox = data.Objects.First(item => item.Id == values.SourceId).Kind == ObjectKind.Proxmox;
        if (values.Method != BackupMethod.Deduplicated || isProxmox)
        {
            values.KeepAtLeast = 1;
            values.CopyTargetId = 0;
            values.CopyRetention = string.Empty;
            return;
        }

        if (values.KeepAtLeast is < 1 or > MaxKeepAtLeast)
        {
            throw new BizException($"Es bleiben immer 1 bis {MaxKeepAtLeast} Versionen erhalten.", nameof(BackupTask.KeepAtLeast));
        }

        if (values.CopyTargetId == 0)
        {
            values.CopyRetention = string.Empty;
            return;
        }

        var target = data.Objects.First(item => item.Id == values.TargetId);
        var copy = data.Objects.FirstOrDefault(item => item.Id == values.CopyTargetId)
            ?? throw new BizException("Bitte ein vorhandenes zweites Ziel auswählen.", nameof(BackupTask.CopyTargetId));
        if (copy.Direction == ObjectDirection.Source)
        {
            throw new BizException("Das ausgewählte Object kann nicht als Ziel verwendet werden.", nameof(BackupTask.CopyTargetId));
        }

        var error = BackupRoutePolicy.ValidateCopy(data.Objects.First(item => item.Id == values.SourceId), target, copy);
        if (error is not null)
        {
            throw new BizException(error, nameof(BackupTask.CopyTargetId));
        }
    }

    /// <summary>
    /// Only administrators change the consistency settings and see or set the hook commands. Anyone else must send the settings the job has
    /// (none for a new job) and keeps its commands, whatever was sent.
    /// </summary>
    private static void ValidateConsistency(Biz biz, BackupTask? existing, BackupTask values)
    {
        values.ConsistencyContainerNames = values.ConsistencyContainerNames?.Trim() ?? string.Empty;
        values.PreBackupCommand = values.PreBackupCommand?.Trim() ?? string.Empty;
        values.PostBackupCommand = values.PostBackupCommand?.Trim() ?? string.Empty;
        if (!Enum.IsDefined(values.ConsistencyMode))
        {
            throw new BizException("Bitte einen gültigen Konsistenzmodus auswählen.", nameof(BackupTask.ConsistencyMode));
        }

        if (!biz.IsAdmin)
        {
            var unchanged = existing is null
                ? values.ConsistencyMode == BackupConsistencyMode.None
                : existing.ConsistencyMode == values.ConsistencyMode &&
                  (existing.ConsistencyContainerNames ?? string.Empty).Trim() == values.ConsistencyContainerNames &&
                  existing.ConsistencyTimeoutSeconds == values.ConsistencyTimeoutSeconds;
            if (!unchanged)
            {
                throw new ForbiddenException("Nur Administratoren dürfen die Docker-Konsistenzsteuerung ändern.");
            }

            values.PreBackupCommand = existing?.PreBackupCommand ?? string.Empty;
            values.PostBackupCommand = existing?.PostBackupCommand ?? string.Empty;
        }

        if (values.ConsistencyMode == BackupConsistencyMode.None)
        {
            return;
        }

        if (values.Method != BackupMethod.Full)
        {
            throw new BizException("Docker-Konsistenzsteuerung ist derzeit nur für Full-Backups verfügbar.", nameof(BackupTask.ConsistencyMode));
        }

        if (values.ConsistencyTimeoutSeconds is < 5 or > 900)
        {
            throw new BizException("Der Hook-Timeout muss zwischen 5 und 900 Sekunden liegen.", nameof(BackupTask.ConsistencyTimeoutSeconds));
        }

        var containers = values.ConsistencyContainerNames.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.ConsistencyMode == BackupConsistencyMode.DockerPause && containers.Length == 0)
        {
            throw new BizException("Gib mindestens einen zu pausierenden Container an.", nameof(BackupTask.ConsistencyContainerNames));
        }

        if (values.ConsistencyMode == BackupConsistencyMode.DockerExec)
        {
            if (containers.Length != 1)
            {
                throw new BizException("Docker Exec benötigt genau einen Container.", nameof(BackupTask.ConsistencyContainerNames));
            }

            if (values.PreBackupCommand.Length == 0 && values.PostBackupCommand.Length == 0)
            {
                throw new BizException("Gib mindestens ein Pre- oder Post-Kommando an.", nameof(BackupTask.PreBackupCommand));
            }
        }
    }

    /// <summary>What a person sets on a job; state, token, run dates and the audit columns stay with the system.</summary>
    private static void CopyEditableFields(BackupTask from, BackupTask to)
    {
        to.Name = from.Name;
        to.SourceId = from.SourceId;
        to.TargetId = from.TargetId;
        to.Method = from.Method;
        to.Compression = from.Compression;
        to.ChunkSizeMiB = from.ChunkSizeMiB;
        to.SourceSelectionJson = from.SourceSelectionJson;
        to.Schedule = from.Schedule;
        to.Retention = from.Retention;
        to.KeepAtLeast = from.KeepAtLeast;
        to.CopyTargetId = from.CopyTargetId;
        to.CopyRetention = from.CopyRetention;
        to.MaxRetryAttempts = from.MaxRetryAttempts;
        to.RetryDelayMinutes = from.RetryDelayMinutes;
        to.Enabled = from.Enabled;
        to.ConsistencyMode = from.ConsistencyMode;
        to.ConsistencyContainerNames = from.ConsistencyContainerNames;
        to.ConsistencyTimeoutSeconds = from.ConsistencyTimeoutSeconds;
        to.PreBackupCommand = from.PreBackupCommand;
        to.PostBackupCommand = from.PostBackupCommand;
    }

    /// <summary>Keeps the assignments that stay (with their audit columns), removes the dropped ones and adds the new ones.</summary>
    private static void AssignLabels(Biz biz, AppData data, long taskId, IReadOnlyCollection<long> labelIds)
    {
        data.BackupTaskLabels.RemoveAll(item => item.BackupTaskId == taskId && !labelIds.Contains(item.JobLabelId));
        var assigned = data.BackupTaskLabels.Where(item => item.BackupTaskId == taskId).Select(item => item.JobLabelId).ToHashSet();
        var missing = labelIds.Where(labelId => !assigned.Contains(labelId)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var nextId = biz.Store.NextId(data.BackupTaskLabels.Select(item => item.Id));
        foreach (var labelId in missing)
        {
            var assignment = new BackupTaskLabel { Id = nextId++, BackupTaskId = taskId, JobLabelId = labelId };
            biz.Stamp(assignment, created: true);
            data.BackupTaskLabels.Add(assignment);
        }
    }

    private static List<long> LabelIdsOf(AppData data, long taskId) =>
        data.BackupTaskLabels.Where(item => item.BackupTaskId == taskId).Select(item => item.JobLabelId).ToList();

    /// <summary>The hook commands run inside containers: only administrators see them.</summary>
    private static BackupTask Redact(Biz biz, BackupTask task)
    {
        if (!biz.IsAdmin)
        {
            task.PreBackupCommand = string.Empty;
            task.PostBackupCommand = string.Empty;
        }

        return task;
    }
}
