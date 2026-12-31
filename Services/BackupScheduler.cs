using MatBu.Data;
using MatBu.Models;

namespace MatBu.Services;

public sealed class BackupScheduler(PersistentStore store, ILogger<BackupScheduler> logger, GeneralSettingsStore generalSettings) : BackgroundService
{
    public const string RetryWaitingState = "Wartet auf Wiederholung";
    /// <summary>After a start the sources first get time to report what they have saved meanwhile.</summary>
    private static readonly TimeSpan WatchAfter = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The worker of a split installation leaves the schedule to the web container.
        if (MatBuRole.IsTransferWorker)
        {
            return;
        }

        logger.LogInformation("MatBu scheduler started with time zone {TimeZone}", generalSettings.ResolveTimeZone().Id);
        InitializePersistentSchedules();
        var watchFrom = DateTimeOffset.UtcNow + WatchAfter;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ScheduleDueTasks();
                if (DateTimeOffset.UtcNow >= watchFrom)
                    foreach (var task in SourceJobs.WarnAboutSilence(store, DateTimeOffset.UtcNow)) logger.LogWarning("Nothing has arrived from the source of task {TaskId} ({TaskName}) since {Date}", task.Id, task.Name, task.QuietSinceDate);
            }
            catch (Exception ex) { logger.LogError(ex, "Scheduled task check failed"); }
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    private void InitializePersistentSchedules()
    {
        var now = DateTimeOffset.UtcNow;
        store.Update(data =>
        {
            foreach (var task in data.Tasks)
            {
                task.MaxRetryAttempts = Math.Clamp(task.MaxRetryAttempts, 1, 20);
                task.RetryDelayMinutes = Math.Clamp(task.RetryDelayMinutes, 1, 1440);
                if (!task.Enabled || task.StartsAtSource) { task.NextRunDate = null; continue; }
                if (task.NextRunDate is null)
                    task.NextRunDate = BackupSchedule.GetNextOccurrenceUtc(task.Schedule, now, generalSettings.ResolveTimeZone());
            }
        });
    }

    internal void ScheduleDueTasks()
    {
        var now = DateTimeOffset.UtcNow;
        store.Update(data =>
        {
            // The date stays until the run begins: it tells a further attempt from a new start (BackupTaskExecutor.StartOrResumeJob).
            foreach (var task in data.Tasks.Where(task => task.State == RetryWaitingState && task.NextRetryDate <= now))
            {
                task.State = "Geplant";
                task.UpdateDate = now;
                logger.LogInformation("Task {TaskId} ({TaskName}) retry is due and was queued", task.Id, task.Name);
            }

            foreach (var task in data.Tasks.Where(task => task.Enabled && !task.StartsAtSource && task.NextRunDate <= now))
            {
                if (StartsAnew(task, data.Objects.FirstOrDefault(item => item.Id == task.SourceId)?.Kind))
                {
                    // A further attempt of the last start is still at it: this one follows as soon as it is through.
                    if (task.State == "Läuft" && data.TransferJobs.Where(job => job.TaskId == task.Id).MaxBy(job => job.Id) is { Attempt: > 1 }) continue;
                    if (task.NextRetryDate is not null)
                    {
                        (task.State, task.NextRetryDate) = ("Bereit", null);
                        // Cut off by a restart it still waits to go on, and would leave out what it has saved before.
                        if (data.TransferJobs.Where(job => job.TaskId == task.Id).MaxBy(job => job.Id) is { State: "Queued" } cutOff)
                            (cutOff.State, cutOff.Phase, cutOff.Error, cutOff.UpdateDate) = ("Abgebrochen", JobPhase.Cancelled, "MatBu wurde neu gestartet; der nächste geplante Lauf sichert alle Gäste.", now);
                    }
                }
                else if (task.State == RetryWaitingState)
                {
                    task.NextRunDate = BackupSchedule.GetNextOccurrenceUtc(task.Schedule, now, generalSettings.ResolveTimeZone());
                    continue;
                }

                if (task.State is not ("Geplant" or "Läuft"))
                {
                    task.State = "Geplant";
                    logger.LogInformation("Task {TaskId} ({TaskName}) scheduled for execution", task.Id, task.Name);
                }

                task.NextRunDate = BackupSchedule.GetNextOccurrenceUtc(task.Schedule, now, generalSettings.ResolveTimeZone());
                task.UpdateDate = now;
            }
        });
    }

    /// <summary>
    /// Proxmox straight into a repository: a further attempt leaves out the guests that this start has already saved. So every start is a run of its own, or
    /// those guests would never be saved again. The other jobs just go on with a run that failed.
    /// </summary>
    internal static bool StartsAnew(BackupTask task, ObjectKind? source) => task.Method == BackupMethod.Deduplicated && source == ObjectKind.Proxmox;
}
