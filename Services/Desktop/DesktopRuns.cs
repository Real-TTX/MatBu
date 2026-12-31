using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services.Desktop;

/// <summary>What a run of a computer needs to begin or to go on.</summary>
/// <param name="State">"running", or "completed"/"cancelled" when there is nothing left to do for this run.</param>
public sealed record DesktopRunStart(string State, string SessionId = "", string Group = "", string RepositoryId = "", long UsedBytes = 0, long LimitBytes = 0, int RetentionDays = 0, int KeepAtLeast = 0);

public sealed record DesktopRunProgress(string? Phase, long BytesRead, long BytesDone, long BytesStored, long TotalBytes);

/// <summary>How a run ended on the computer. What it says about files goes to its owner only.</summary>
/// <param name="Outcome">"completed", "failed" or "cancelled".</param>
/// <param name="Reason">"source", "connection", "limit", "permission" or "other": what everybody who sees the run may know.</param>
public sealed record DesktopRunEnd(string? Outcome, string? Reason, string? Detail, IReadOnlyList<string>? Warnings, long WarningCount, long GoneFiles);

/// <summary>A request of a computer that cannot be fulfilled, with the reason for the person in front of it.</summary>
public sealed class DesktopException(string message, string code = "refused") : Exception(message)
{
    public string Code => code;
}

/// <summary>
/// The runs that computers start themselves, in the list of runs of the Primary. The computer reads and sends; what it has saved is looked up in the repository and not
/// taken from its word, and only MatBu deletes old versions.
/// </summary>
public sealed class DesktopRuns(PersistentStore store, RepositoryAccess repositories, RepositorySessionRegistry sessions, RepositoryCare care, ILogger<DesktopRuns> logger) : BackgroundService
{
    /// <summary>After this time without a word the computer is asleep or away. Nothing is lost: it goes on with the same run.</summary>
    internal static readonly TimeSpan Silence = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan GivenUpAfter = TimeSpan.FromDays(14);
    private const int ShownWarnings = 200;

    private sealed record Context(DesktopDevice Device, BackupTask Task, DesktopProfile Profile, BackupObject Target, MatBuInstance Instance)
    {
        public string Group => RepositoryRules.GroupOf(Task);
        public long Key => DesktopRules.SessionKeyOf(Device.Id);
        public string Folder => RepositoryRules.FolderOf(Target);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { EndSilentRuns(DateTimeOffset.UtcNow); }
            catch (Exception exception) { logger.LogError(exception, "Looking after the runs of computers failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Begins the run, or goes on with it when the computer has named it before.</summary>
    public async Task<DesktopRunStart> StartAsync(DesktopDevice device, string runId, CancellationToken cancellationToken)
    {
        RequireRunId(runId);
        var context = Find(device);
        var known = store.FindJobByTransferId(runId);
        if (known is not null && known.TaskId != context.Task.Id) throw new DesktopException("Dieser Lauf gehört zu einem anderen Computer.");
        if (known is { State: TransferJobLogic.Completed }) return new DesktopRunStart("completed");
        if (known is { State: TransferJobLogic.Cancelled } or { CancelRequested: true })
        {
            End(known.Id, TransferJobLogic.Cancelled, "");
            return new DesktopRunStart("cancelled");
        }

        // The session of an earlier attempt still holds the group.
        await sessions.ReleaseAllAsync(context.Key, SessionPurpose.Backup);
        var rule = RepositoryRules.RuleOf(context.Task);
        // Before the run as well: a person whose space is full gets room again as soon as versions are old enough.
        await DeleteOldVersionsAsync(context, rule, 0, cancellationToken);
        var session = await repositories.OpenAsync(context.Target, new SessionRequest
        {
            Purpose = SessionPurpose.Backup,
            Group = context.Group,
            RunId = runId,
            Owner = context.Profile.Token,
            OwnerLimit = context.Profile.LimitBytes
        }, cancellationToken);
        try
        {
            var info = session.Info;
            var jobId = Begin(context, runId, known, info);
            var sessionId = sessions.Register(session, context.Key);
            logger.LogInformation("Computer {Device} {Verb} run {Run} as job {Job}", device.Id, known is null ? "starts" : "goes on with", runId, jobId);
            return new DesktopRunStart("running", sessionId, context.Group, info.RepositoryId, info.OwnerBytes, info.OwnerLimit, rule.Days, rule.KeepAtLeast);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <returns>True when somebody has cancelled the run and the computer shall stop.</returns>
    public bool Report(DesktopDevice device, string runId, DesktopRunProgress progress)
    {
        var job = FindJob(device, runId);
        if (!TransferJobLogic.IsActive(job.State)) return true;
        store.UpdateJob(job.Id, current =>
        {
            if (!TransferJobLogic.IsActive(current.State)) return;
            var now = DateTimeOffset.UtcNow;
            var seconds = (now - current.UpdateDate).TotalSeconds;
            var done = Math.Max(0, progress.BytesDone);
            if (seconds >= 1) current.SpeedBytesPerSecond = (long)(Math.Max(0, done - current.BytesTransferred) / seconds);
            (current.BytesRead, current.BytesTransferred, current.BytesWritten, current.StoredBytes, current.TotalBytes) =
                (Math.Max(0, progress.BytesRead), done, Math.Max(0, progress.BytesStored), Math.Max(0, progress.BytesStored), Math.Max(0, progress.TotalBytes));
            current.State = TransferJobLogic.Running;
            if (!current.CancelRequested) current.Phase = progress.Phase switch { "scanning" => JobPhase.Preparing, "finishing" => JobPhase.Finalizing, _ => JobPhase.Reading };
            current.UpdateDate = now;
        });
        return store.FindJob(job.Id) is not { CancelRequested: false };
    }

    public async Task FinishAsync(DesktopDevice device, string runId, DesktopRunEnd end, CancellationToken cancellationToken)
    {
        var job = FindJob(device, runId);
        // The answer to the first message got lost.
        if (!TransferJobLogic.IsActive(job.State)) return;
        var context = Find(device, mustBeEnabled: false);
        await sessions.ReleaseAllAsync(context.Key, SessionPurpose.Backup);
        var version = end.Outcome == "completed" ? await FindVersionAsync(context, runId, cancellationToken) : null;
        if (end.Outcome == "completed" && version is null) throw new DesktopException("Zu diesem Lauf gibt es keine vollständige Version.", "incomplete");
        AppendHints(context, job.Id, end);
        if (version is null)
        {
            if (end.Outcome == "cancelled") End(job.Id, TransferJobLogic.Cancelled, "");
            else End(job.Id, TransferJobLogic.Failed, Explain(end.Reason));
            return;
        }

        var (info, usedBytes, parent) = version.Value;
        var goneFiles = parent is null ? 0 : Math.Max(end.GoneFiles, parent.Stats.Files - info.Stats.Files);
        var hasShrunk = parent is not null && SnapshotBuilder.HasShrunk(goneFiles, info.Stats.Files, parent.Stats.Files);
        Record(context, job.Id, info, usedBytes, end.WarningCount, hasShrunk);
        if (hasShrunk)
            store.AppendStep(job.Id, "Retention", "Warning", $"{RunFormat.Count(goneFiles)} von {RunFormat.Count(parent!.Stats.Files)} Dateien der letzten Version fehlen. Alte Versionen bleiben erhalten, bis die Aufbewahrung wieder freigegeben wird.", device.Name, "");
        else await DeleteOldVersionsAsync(context, RepositoryRules.RuleOf(context.Task), job.Id, cancellationToken);
        care.Wake(context.Target.Id);
    }

    /// <summary>A way to the files of one version, for the person it belongs to, from any of their computers.</summary>
    public async Task<(string SessionId, string VersionId)> OpenVersionAsync(DesktopDevice device, long jobId, CancellationToken cancellationToken)
    {
        var (job, version, target, profile) = store.Query(data =>
        {
            var found = data.TransferJobs.FirstOrDefault(item => item.Id == jobId && item.OwnerUserId == device.UserId && TransferJobLogic.IsRestorable(item));
            return (found,
                found is null ? null : data.BackupSnapshots.FirstOrDefault(item => item.TransferJobId == found.Id && item.State != RepositoryRules.Expired),
                found is null ? null : data.Objects.FirstOrDefault(item => item.Id == found.TargetObjectId),
                DesktopRules.ProfileOf(data, device.UserId));
        });
        if (job is null || version is null || target is null || profile is null) throw new DesktopException("Diese Version gibt es nicht mehr.", "gone");
        var session = await repositories.OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Read, Group = version.ManifestPath, SnapshotId = version.Token, Owner = profile.Token }, cancellationToken);
        return (sessions.Register(session, DesktopRules.SessionKeyOf(device.Id), SessionPurpose.Read), version.Token);
    }

    /// <summary>
    /// Computers that have gone quiet: asleep, switched off or without a network. The run waits for them, and one that nobody goes on with ends at last.
    /// </summary>
    internal void EndSilentRuns(DateTimeOffset now)
    {
        var quiet = store.Query(data => data.TransferJobs
            .Where(job => job.OwnerUserId > 0 && !TransferJobLogic.IsRestore(job) && (job.State == TransferJobLogic.Running || job.State == TransferJobLogic.Waiting) && job.UpdateDate < now - Silence).ToList());
        foreach (var job in quiet)
        {
            if (job.CancelRequested) End(job.Id, TransferJobLogic.Cancelled, "");
            else if (now - job.UpdateDate > GivenUpAfter) End(job.Id, TransferJobLogic.Failed, "Der Computer hat sich nicht mehr gemeldet.");
            else if (job.State == TransferJobLogic.Running)
                store.UpdateRun(job.Id, (current, task) =>
                {
                    // It keeps the time of the last word.
                    (current.State, current.Phase, current.SpeedBytesPerSecond) = (TransferJobLogic.Waiting, JobPhase.WaitingFor(current.SourceObjectName), 0);
                    if (task is not null) task.State = DesktopRules.Connected;
                });
        }
    }

    private Context Find(DesktopDevice device, bool mustBeEnabled = true) => store.Query(data =>
    {
        var profile = DesktopRules.ProfileOf(data, device.UserId);
        if (mustBeEnabled && DesktopRules.FindObstacle(data, profile) is { } obstacle) throw new DesktopException(obstacle, "not-allowed");
        var task = data.Tasks.FirstOrDefault(item => item.Id == device.TaskId);
        var target = task is null ? null : data.Objects.FirstOrDefault(item => item.Id == task.TargetId);
        var instance = target is null ? null : data.Instances.FirstOrDefault(item => item.Id == target.InstanceId);
        return profile is null || task is null || target is null || instance is null
            ? throw new DesktopException("Das Ziel deiner Sicherungen gibt es nicht mehr. Bitte frag deinen Admin.", "not-allowed")
            : new Context(device, task, profile, target, instance);
    });

    private TransferJob FindJob(DesktopDevice device, string runId)
    {
        RequireRunId(runId);
        return store.FindJobByTransferId(runId) is { } job && job.TaskId == device.TaskId && job.OwnerUserId == device.UserId ? job : throw new DesktopException("Diesen Lauf gibt es nicht.", "gone");
    }

    private static void RequireRunId(string runId)
    {
        if (!Guid.TryParseExact(runId, "N", out _)) throw new DesktopException("Die Kennung des Laufs ist ungültig.");
    }

    private long Begin(Context context, string runId, TransferJob? known, SessionInfo info)
    {
        long jobId = 0;
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var other in data.TransferJobs.Where(item => item.TaskId == context.Task.Id && item.TransferId != runId && TransferJobLogic.IsActive(item.State)).ToList())
                (other.State, other.Phase, other.CancelRequested, other.Error, other.UpdateDate) = (TransferJobLogic.Failed, JobPhase.Failed, false, "Der Computer hat neu begonnen.", now);
            var job = data.TransferJobs.FirstOrDefault(item => item.TransferId == runId);
            if (job is null)
            {
                job = new TransferJob
                {
                    Id = store.NextId(data.TransferJobs.Select(item => item.Id)),
                    TransferId = runId,
                    TaskId = context.Task.Id,
                    TaskToken = context.Task.Token,
                    TaskName = context.Task.Name,
                    Method = BackupMethod.Deduplicated,
                    OwnerUserId = context.Device.UserId,
                    SourceObjectId = context.Device.ObjectId,
                    SourceObjectKind = nameof(ObjectKind.DesktopClient),
                    CreateDate = now,
                    CreateUserId = context.Device.UserId
                };
                data.TransferJobs.Add(job);
            }
            else job.Attempt = Math.Max(1, job.Attempt) + 1;
            (job.State, job.Phase, job.Error, job.UpdateDate) = (TransferJobLogic.Running, JobPhase.Preparing, "", now);
            (job.SourceObjectName, job.SourceLocation, job.SourceInstanceName) = (context.Device.Name, context.Device.SystemVersion, context.Device.Name);
            (job.TargetObjectId, job.TargetObjectName, job.TargetObjectKind, job.TargetLocation) = (context.Target.Id, context.Target.Name, context.Target.Kind.ToString(), context.Target.Location);
            (job.TargetInstanceId, job.TargetInstanceName, job.ResolvedDestination) = (context.Instance.Id, context.Instance.Name, context.Folder);
            if (data.Tasks.FirstOrDefault(item => item.Id == context.Task.Id) is { } task) (task.State, task.UpdateDate) = ("Läuft", now);
            if (data.DesktopProfiles.FirstOrDefault(item => item.Id == context.Profile.Id) is { } profile) profile.UsedBytes = info.OwnerBytes;
            jobId = job.Id;
        });
        store.AppendStep(jobId, "Start", "Started", known is null ? "Der Computer sichert." : "Der Computer macht weiter, wo er aufgehört hat.", context.Device.Name, "", userId: context.Device.UserId);
        return jobId;
    }

    private async Task<(SnapshotInfo Info, long UsedBytes, SnapshotInfo? Parent)?> FindVersionAsync(Context context, string runId, CancellationToken cancellationToken)
    {
        await using var session = await repositories.OpenAsync(context.Target, new SessionRequest { Purpose = SessionPurpose.Read, Group = context.Group, Owner = context.Profile.Token }, cancellationToken);
        var versions = await session.ListSnapshotsAsync(context.Group, cancellationToken);
        if (versions.FirstOrDefault(item => item.RunId == runId) is not { } version) return null;
        return (version, session.Info.OwnerBytes, versions.Where(item => item.CreatedUtc < version.CreatedUtc).MaxBy(item => item.CreatedUtc));
    }

    private void Record(Context context, long jobId, SnapshotInfo version, long usedBytes, long warningCount, bool hasShrunk)
    {
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            var job = data.TransferJobs.First(item => item.Id == jobId);
            var stored = data.BackupSnapshots.FirstOrDefault(item => item.Token == version.Id) ?? ProxmoxReceiver.ProxmoxRuns.AddSnapshot(data, store, job, version, data.Repositories.FirstOrDefault(item => item.ObjectId == context.Target.Id)?.RepositoryId ?? "", now);
            var stats = version.Stats;
            (job.SnapshotId, job.SourceBytes, job.TotalBytes, job.BytesTransferred) = (stored.Id, stats.Bytes, stats.Bytes, stats.Bytes);
            (job.BytesRead, job.BytesWritten, job.StoredBytes, job.ReusedBytes) = (stats.ReadBytes, stats.StoredBytes, stats.StoredBytes, Math.Max(0, stats.Bytes - stats.NewBytes));
            (job.WarningCount, job.CreateDate, job.CancelRequested, job.SpeedBytesPerSecond) = (Math.Max(0, warningCount), version.CreatedUtc, false, 0);
            (job.State, job.Phase, job.Error, job.UpdateDate) = (TransferJobLogic.Completed, JobPhase.Completed, "", now);
            if (data.Tasks.FirstOrDefault(item => item.Id == context.Task.Id) is { } task)
            {
                (task.State, task.LastRun, task.UpdateDate, task.QuietSinceDate, task.OverdueDate) = ("Gesichert", now, now, now, null);
                if (hasShrunk) task.RetentionHold = true;
            }
            if (data.DesktopProfiles.FirstOrDefault(item => item.Id == context.Profile.Id) is { } profile) profile.UsedBytes = usedBytes;
        });
        store.AppendStep(jobId, "Abschluss", "Completed", $"{RunFormat.Count(version.Stats.Files)} Dateien, {RunFormat.Bytes(version.Stats.Bytes)}. Neu gespeichert: {RunFormat.Bytes(version.Stats.StoredBytes)}.",
            context.Instance.Name, context.Folder, version.Stats.StoredBytes, version.Stats.Bytes, context.Device.UserId);
    }

    private void AppendHints(Context context, long jobId, DesktopRunEnd end)
    {
        if (!string.IsNullOrWhiteSpace(end.Detail)) Add(end.Detail);
        foreach (var warning in (end.Warnings ?? []).Where(item => !string.IsNullOrWhiteSpace(item)).Take(ShownWarnings)) Add(warning);

        void Add(string text) => store.AppendStep(jobId, Ownership.HintStage, "Warning", text.Length > 1000 ? text[..1000] : text, context.Device.Name, "", userId: context.Device.UserId);
    }

    private static string Explain(string? reason) => reason switch
    {
        "source" => "Auf dem Computer konnte nicht alles gelesen werden.",
        "connection" => "Die Verbindung ist abgebrochen.",
        "limit" => "Der Speicherplatz dieser Person ist voll. Es kommt nichts Neues dazu, bis ein Admin mehr Platz gibt.",
        "permission" => "Der Computer erlaubt MatBu den Zugriff auf die Dateien nicht.",
        _ => "Der Computer konnte die Sicherung nicht abschließen."
    };

    private void End(long jobId, string state, string error)
    {
        var isNew = false;
        store.UpdateRun(jobId, (job, task) =>
        {
            isNew = job.State != state;
            var now = DateTimeOffset.UtcNow;
            (job.State, job.Phase, job.Error) = (state, state == TransferJobLogic.Failed ? JobPhase.Failed : JobPhase.Cancelled, error);
            (job.CancelRequested, job.SpeedBytesPerSecond, job.UpdateDate) = (false, 0, now);
            if (task is not null) (task.State, task.UpdateDate) = (state == TransferJobLogic.Failed ? "Fehler" : "Abgebrochen", now);
        });
        if (isNew) store.AppendStep(jobId, "Abschluss", state == TransferJobLogic.Failed ? "Failed" : "Cancelled", error.Length > 0 ? error : "Die Sicherung wurde abgebrochen.", "Primary", "");
    }

    /// <summary>What the rule of the person no longer keeps, as after every other run. It never fails the run.</summary>
    private async Task DeleteOldVersionsAsync(Context context, RetentionRule rule, long jobId, CancellationToken cancellationToken)
    {
        if (rule.Hold) return;
        try
        {
            await using var session = await repositories.OpenAsync(context.Target, new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
            var result = await session.MaintainAsync(new MaintenanceRequest { Retention = new Dictionary<string, RetentionRule> { [context.Group] = rule } }, cancellationToken);
            if (result.DeletedVersionIds.Count == 0) return;
            store.Update(data => RepositoryRules.MarkDeleted(data, result.DeletedVersionIds, DateTimeOffset.UtcNow));
            if (jobId > 0) store.AppendStep(jobId, "Retention", "Completed", $"{result.DeletedVersionIds.Count} alte Version(en) gelöscht.", context.Instance.Name, context.Folder);
        }
        catch (RepositoryNotFoundException) { }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Old versions of computer {Device} could not be deleted", context.Device.Id);
        }
    }
}
