using MatBu.Data;
using MatBu.Models;
using MatBu.Services;

namespace MatBu.Api;

/// <summary>The jobs (<c>/api/tasks</c>) and their runs (<c>/api/transfer-jobs</c>) for the live pages and for scripts (session cookie).</summary>
public static class TaskApi
{
    public static void MapTaskApi(this WebApplication app)
    {
        app.MapGet("/api/tasks", (HttpContext context, PersistentStore store) =>
        {
            var data = store.Read();
            var isAdmin = CurrentUser(context, store)?.Role == UserRole.Admin;
            foreach (var task in data.Tasks)
            {
                task.LabelIds = data.BackupTaskLabels.Where(item => item.BackupTaskId == task.Id).Select(item => item.JobLabelId).ToList();
                if (!isAdmin) { task.PreBackupCommand = ""; task.PostBackupCommand = ""; }
            }
            return Results.Ok(data.Tasks);
        });
        app.MapGet("/api/transfer-jobs", (PersistentStore store) => Results.Ok(store.Read().TransferJobs.OrderByDescending(x => x.UpdateDate)));
        app.MapGet("/api/transfer-jobs/{id:long}", (long id, PersistentStore store) =>
        {
            var data = store.Read();
            var job = data.TransferJobs.FirstOrDefault(x => x.Id == id);
            return job is null
                ? Results.NotFound()
                : Results.Ok(new
                {
                    job,
                    steps = data.JobSteps.Where(x => x.TransferJobId == id).OrderBy(x => x.Sequence)
                });
        });
        app.MapPost("/api/transfer-jobs/{id:long}/cancel", (long id, HttpContext context, PersistentStore store) =>
        {
            // Role gate is in-handler: the shared write-guard middleware only covers /api/tasks and /api/objects.
            var user = CurrentUser(context, store);
            if (user is null) return Results.Unauthorized();
            // Results.Forbid() throws when no auth scheme is registered (there is none); return an explicit 403.
            if (user.Role == UserRole.User) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var job = store.Read().TransferJobs.FirstOrDefault(x => x.Id == id);
            if (job is null) return Results.NotFound();
            if (job.State != "Running") return Results.Conflict(new { message = "Nur laufende Ausführungen können abgebrochen werden." });
            var applied = false;
            store.Update(data =>
            {
                var current = data.TransferJobs.FirstOrDefault(x => x.Id == id);
                if (current is null || current.State != "Running") return; // re-check inside the transaction (cancel-vs-completion race)
                current.CancelRequested = true;
                current.Phase = JobPhase.Cancelling;
                current.UpdateDate = DateTimeOffset.UtcNow;
                foreach (var command in data.SecondaryCommands.Where(c => c.TransferId == current.TransferId && c.State is "Queued" or "Running"))
                {
                    command.CancelRequested = true;
                    command.UpdateDate = DateTimeOffset.UtcNow;
                }
                applied = true;
            });
            return applied
                ? Results.Ok(new { message = "Abbruch angefordert." })
                : Results.Conflict(new { message = "Nur laufende Ausführungen können abgebrochen werden." });
        });
        app.MapPost("/api/tasks/{id:long}/run", (long id, PersistentStore store) =>
        {
            var task = store.Read().Tasks.FirstOrDefault(x => x.Id == id);
            if (task is null) return Results.NotFound();
            if (task.State == "Geplant") return Results.Conflict(new { message = "Der Task ist bereits zur Ausführung eingeplant." });
            store.Update(data =>
            {
                var current = data.Tasks.First(x => x.Id == id);
                current.State = "Geplant";
                current.NextRetryDate = null;
                current.UpdateDate = DateTimeOffset.UtcNow;
            });
            return Results.Ok(new { message = "Task wurde zur sofortigen Ausführung eingeplant." });
        });
        app.MapPost("/api/tasks", (BackupTask task, HttpContext context, PersistentStore store, GeneralSettingsStore generalSettings) =>
        {
            var isAdmin = CurrentUser(context, store)?.Role == UserRole.Admin;
            if (task.ConsistencyMode != BackupConsistencyMode.None && !isAdmin) return Results.Forbid();
            var consistencyError = ValidateConsistency(task);
            if (consistencyError is not null) return Results.BadRequest(new { message = consistencyError });
            if (!BackupSchedule.TryParse(task.Schedule, out _))
                return Results.BadRequest(new { message = "Der Zeitplan ist ungültig." });
            task.Schedule = BackupSchedule.Normalize(task.Schedule);
            task.SourceSelectionJson = SourceSelection.Serialize(SourceSelection.Parse(task.SourceSelectionJson));
            if (BackupMethodPolicy.IsChunked(task.Method) && task.ChunkSizeMiB is not (4 or 8 or 16 or 32))
                return Results.BadRequest(new { message = "Reverse Incremental benötigt 4, 8, 16 oder 32 MiB Chunkgröße." });
            if (BackupMethodPolicy.IsChunked(task.Method) || task.Method == BackupMethod.ProxmoxNative) task.Compression = BackupCompression.None;
            if (task.MaxRetryAttempts is < 1 or > 20 || task.RetryDelayMinutes is < 1 or > 1440)
                return Results.BadRequest(new { message = "Retry-Konfiguration ungültig: 1–20 Versuche und 1–1440 Minuten Basiswartezeit sind erlaubt." });
            var data = store.Read();
            var labelIds = task.LabelIds.Distinct().ToList();
            if (labelIds.Any(labelId => !data.JobLabels.Any(label => label.Id == labelId))) return Results.BadRequest(new { message = "Mindestens ein ausgewählter Tag existiert nicht." });
            var source = data.Objects.FirstOrDefault(x => x.Id == task.SourceId);
            var target = data.Objects.FirstOrDefault(x => x.Id == task.TargetId);
            if (source is null || target is null) return Results.BadRequest(new { message = "Quelle und Ziel müssen vorhandene Objekte sein." });
            if (source.Direction == ObjectDirection.Target) return Results.BadRequest(new { message = "Das ausgewählte Objekt kann nicht als Quelle verwendet werden." });
            if (target.Direction == ObjectDirection.Source) return Results.BadRequest(new { message = "Das ausgewählte Objekt kann nicht als Ziel verwendet werden." });
            if (source.Id == target.Id) return Results.BadRequest(new { message = "Quelle und Ziel müssen unterschiedlich sein." });
            var routeError = BackupRoutePolicy.Validate(task, source, target);
            if (routeError is not null) return Results.BadRequest(new { message = routeError });
            task.Id = store.NextId(data.Tasks.Select(x => x.Id));
            task.CreateDate = DateTimeOffset.UtcNow;
            task.UpdateDate = task.CreateDate;
            task.NextRunDate = task.Enabled ? BackupSchedule.GetNextOccurrenceUtc(task.Schedule, task.CreateDate, generalSettings.ResolveTimeZone()) : null;
            store.Update(current =>
            {
                current.Tasks.Add(task);
                var nextAssignmentId = store.NextId(current.BackupTaskLabels.Select(item => item.Id));
                foreach (var labelId in labelIds)
                    current.BackupTaskLabels.Add(new BackupTaskLabel { Id = nextAssignmentId++, BackupTaskId = task.Id, JobLabelId = labelId, CreateDate = task.CreateDate, UpdateDate = task.CreateDate });
            });
            return Results.Created($"/api/tasks/{task.Id}", task);
        });
        app.MapPut("/api/tasks/{id:long}", (long id, BackupTask task, HttpContext context, PersistentStore store, GeneralSettingsStore generalSettings) =>
        {
            var isAdmin = CurrentUser(context, store)?.Role == UserRole.Admin;
            if (!BackupSchedule.TryParse(task.Schedule, out _))
                return Results.BadRequest(new { message = "Der Zeitplan ist ungültig." });
            task.Schedule = BackupSchedule.Normalize(task.Schedule);
            task.SourceSelectionJson = SourceSelection.Serialize(SourceSelection.Parse(task.SourceSelectionJson));
            if (BackupMethodPolicy.IsChunked(task.Method) && task.ChunkSizeMiB is not (4 or 8 or 16 or 32))
                return Results.BadRequest(new { message = "Reverse Incremental benötigt 4, 8, 16 oder 32 MiB Chunkgröße." });
            if (BackupMethodPolicy.IsChunked(task.Method) || task.Method == BackupMethod.ProxmoxNative) task.Compression = BackupCompression.None;
            if (task.MaxRetryAttempts is < 1 or > 20 || task.RetryDelayMinutes is < 1 or > 1440)
                return Results.BadRequest(new { message = "Retry-Konfiguration ungültig: 1–20 Versuche und 1–1440 Minuten Basiswartezeit sind erlaubt." });
            var data = store.Read();
            var labelIds = task.LabelIds.Distinct().ToList();
            if (labelIds.Any(labelId => !data.JobLabels.Any(label => label.Id == labelId))) return Results.BadRequest(new { message = "Mindestens ein ausgewählter Tag existiert nicht." });
            if (!data.Tasks.Any(x => x.Id == id)) return Results.NotFound();
            var existingTask = data.Tasks.First(x => x.Id == id);
            if (!isAdmin)
            {
                if (existingTask.ConsistencyMode != task.ConsistencyMode || existingTask.ConsistencyContainerNames != task.ConsistencyContainerNames || existingTask.ConsistencyTimeoutSeconds != task.ConsistencyTimeoutSeconds)
                    return Results.Forbid();
                task.PreBackupCommand = existingTask.PreBackupCommand;
                task.PostBackupCommand = existingTask.PostBackupCommand;
            }
            var consistencyError = ValidateConsistency(task);
            if (consistencyError is not null) return Results.BadRequest(new { message = consistencyError });
            var source = data.Objects.FirstOrDefault(x => x.Id == task.SourceId);
            var target = data.Objects.FirstOrDefault(x => x.Id == task.TargetId);
            if (source is null || target is null) return Results.BadRequest(new { message = "Quelle und Ziel müssen vorhandene Objekte sein." });
            if (source.Direction == ObjectDirection.Target) return Results.BadRequest(new { message = "Das ausgewählte Objekt kann nicht als Quelle verwendet werden." });
            if (target.Direction == ObjectDirection.Source) return Results.BadRequest(new { message = "Das ausgewählte Objekt kann nicht als Ziel verwendet werden." });
            if (source.Id == target.Id) return Results.BadRequest(new { message = "Quelle und Ziel müssen unterschiedlich sein." });
            var routeError = BackupRoutePolicy.Validate(task, source, target);
            if (routeError is not null) return Results.BadRequest(new { message = routeError });
            store.Update(data =>
            {
                var target = data.Tasks.First(x => x.Id == id);
                var now = DateTimeOffset.UtcNow;
                target.Name = task.Name; target.SourceId = task.SourceId; target.TargetId = task.TargetId; target.Method = task.Method; target.Compression = task.Method == BackupMethod.Full ? task.Compression : BackupCompression.None; target.SourceSelectionJson = task.SourceSelectionJson; target.ChunkSizeMiB = task.ChunkSizeMiB; target.Schedule = task.Schedule; target.Retention = task.Retention; target.MaxRetryAttempts = task.MaxRetryAttempts; target.RetryDelayMinutes = task.RetryDelayMinutes; target.ConsistencyMode = task.ConsistencyMode; target.ConsistencyContainerNames = task.ConsistencyContainerNames; target.PreBackupCommand = task.PreBackupCommand; target.PostBackupCommand = task.PostBackupCommand; target.ConsistencyTimeoutSeconds = task.ConsistencyTimeoutSeconds; target.Enabled = task.Enabled; target.NextRunDate = task.Enabled ? BackupSchedule.GetNextOccurrenceUtc(task.Schedule, now, generalSettings.ResolveTimeZone()) : null; target.UpdateDate = now;
                data.BackupTaskLabels.RemoveAll(item => item.BackupTaskId == id);
                var nextAssignmentId = store.NextId(data.BackupTaskLabels.Select(item => item.Id));
                foreach (var labelId in labelIds)
                    data.BackupTaskLabels.Add(new BackupTaskLabel { Id = nextAssignmentId++, BackupTaskId = id, JobLabelId = labelId, CreateDate = target.UpdateDate, UpdateDate = target.UpdateDate });
            });
            if (!isAdmin) { task.PreBackupCommand = ""; task.PostBackupCommand = ""; }
            return Results.Ok(task);
        });
        app.MapDelete("/api/tasks/{id:long}", (long id, PersistentStore store) =>
        {
            var removed = false;
            store.Update(data =>
            {
                removed = data.Tasks.RemoveAll(x => x.Id == id) > 0;
                data.BackupTaskLabels.RemoveAll(item => item.BackupTaskId == id);
            });
            return removed ? Results.NoContent() : Results.NotFound();
        });
    }

    private static AppUser? CurrentUser(HttpContext context, PersistentStore store)
    {
        var data = store.Read();
        var session = data.UserSessions.FirstOrDefault(item => item.Token == context.Request.Cookies["matbu_session"] && item.ExpiresDate > DateTimeOffset.UtcNow);
        return session is null ? null : data.Users.FirstOrDefault(item => item.Id == session.UserId);
    }

    private static string? ValidateConsistency(BackupTask task)
    {
        task.ConsistencyContainerNames = task.ConsistencyContainerNames?.Trim() ?? "";
        task.PreBackupCommand = task.PreBackupCommand?.Trim() ?? "";
        task.PostBackupCommand = task.PostBackupCommand?.Trim() ?? "";
        if (!Enum.IsDefined(task.ConsistencyMode)) return "Der Konsistenzmodus ist ungültig.";
        if (task.ConsistencyMode == BackupConsistencyMode.None) return null;
        if (task.Method != BackupMethod.Full) return "Anwendungskonsistenz ist derzeit nur für Full-Backups verfügbar.";
        if (task.ConsistencyTimeoutSeconds is < 5 or > 900) return "Der Hook-Timeout muss zwischen 5 und 900 Sekunden liegen.";
        var containers = task.ConsistencyContainerNames.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (task.ConsistencyMode == BackupConsistencyMode.DockerPause && containers.Length == 0) return "Docker Pause benötigt mindestens einen Container.";
        if (task.ConsistencyMode == BackupConsistencyMode.DockerExec && containers.Length != 1) return "Docker Exec benötigt genau einen Container.";
        if (task.ConsistencyMode == BackupConsistencyMode.DockerExec && string.IsNullOrWhiteSpace(task.PreBackupCommand) && string.IsNullOrWhiteSpace(task.PostBackupCommand)) return "Docker Exec benötigt mindestens ein Pre- oder Post-Kommando.";
        return null;
    }
}
