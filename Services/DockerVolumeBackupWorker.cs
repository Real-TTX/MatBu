using MatBu.Data;
using MatBu.Models;
using MatBu.Services.TimeMachine;

namespace MatBu.Services;

/// <summary>
/// Runs the jobs the scheduler (or "Jetzt ausführen") marked as <c>Geplant</c>. On a Primary exactly one process per data folder does this:
/// the one that holds the <see cref="JobExecutorLock"/>. A Secondary never runs jobs of its own; it executes the commands of its Primary. Neither does the second
/// container of a split installation: a Secondary reaches a repository only through the process that answers its requests.
/// </summary>
public sealed class DockerVolumeBackupWorker(
    PersistentStore store,
    BackupTaskExecutor executor,
    SecondaryCommandService commands,
    DockerConsistencyService consistency,
    IHostEnvironment environment,
    ILogger<DockerVolumeBackupWorker> logger) : BackgroundService
{
    /// <summary>Since when a job waits for a Mac that is writing into its source.</summary>
    private readonly Dictionary<long, DateTimeOffset> _waitingForMac = [];
    /// <summary>Tests shorten it.</summary>
    internal TimeSpan CyclePause { get; set; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (MatBuRole.IsSecondary)
        {
            return;
        }

        if (MatBuRole.IsTransferWorker)
        {
            logger.LogInformation("The jobs run in the web container; this second container is no longer needed");
            return;
        }

        using var executorLock = await JobExecutorLock.AcquireAsync(MatBuRole.DataPath(environment), logger, stoppingToken);
        logger.LogInformation("MatBu job executor started");

        // Only the executor pauses containers or runs hooks, so only it finishes what an executor that crashed left behind.
        await RecoverConsistencyLeasesAsync(stoppingToken);
        RecoverInterruptedJobs();
        var running = new Dictionary<long, (JobRoute Route, Task Work)>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var ended in running.Where(item => item.Value.Work.IsCompleted).Select(item => item.Key).ToList()) running.Remove(ended);
                RecoverInterruptedJobs(running.Keys);
                foreach (var job in executor.FindUnwantedWaits().Where(job => !running.ContainsKey(job.TaskId)))
                    running.Add(job.TaskId, (new JobRoute(true, job.SourceInstanceId, 0), Task.Run(() => CancelAsync(job), CancellationToken.None)));
                foreach (var (task, route, absent) in PlannedJobs())
                {
                    // Planned again while it still runs: it starts anew when it is through.
                    if (running.ContainsKey(task.Id)) continue;
                    if (absent is not null) executor.LetWait(task, absent);
                    else if (JobLanes.MayStart(route, RoutesAtWork(running.Values.Select(item => item.Route)))) running.Add(task.Id, (route, Task.Run(() => RunAsync(task, stoppingToken), CancellationToken.None)));
                    // Its Secondary is back, now it only waits for its turn.
                    else foreach (var job in store.FindJobs("Queued").Where(job => job.TaskId == task.Id && job.Phase != JobPhase.Queued)) store.UpdateJob(job.Id, item => item.Phase = JobPhase.Queued);
                }
                // When a job is through, the next one does not wait for the whole cycle.
                await Task.WhenAny([Task.Delay(CyclePause, stoppingToken), .. running.Values.Select(item => item.Work)]);
                await Task.Delay(CyclePause / 5, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Transfer worker cycle failed");
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
        // The lock is given back only when nothing runs any more.
        await Task.WhenAll(running.Values.Select(item => item.Work));
    }

    /// <summary>
    /// What may start now, or could if the Secondary named with it were not out of contact. A job whose source a Mac is backing up to at the moment stays planned, and
    /// keeps nobody else waiting.
    /// </summary>
    internal List<(BackupTask Task, JobRoute Route, MatBuInstance? Absent)> PlannedJobs()
    {
        var now = DateTimeOffset.UtcNow;
        var planned = store.Query(data => data.Tasks.Where(task => task.State == "Geplant").ToList().Select(task =>
        {
            var route = new JobRoute(task.Method == BackupMethod.Deduplicated, InstanceOf(data, task.SourceId), InstanceOf(data, task.TargetId));
            var absent = data.Instances.FirstOrDefault(item => (item.Id == route.SourceInstanceId || item.Id == route.TargetInstanceId) && !commands.IsInContact(item));
            return (Task: task, Route: route, Absent: absent, Writer: TimeMachineRules.FindWriter(data, task, now)?.Name);
        }).ToList());
        foreach (var id in _waitingForMac.Keys.Where(id => planned.All(item => item.Task.Id != id || item.Writer is null)).ToList()) _waitingForMac.Remove(id);
        return [.. planned.Where(item => MayStart(item.Task, item.Writer, now)).Select(item => (item.Task, item.Route, item.Absent))];
    }

    /// <summary>A run that bridges an outage reads and writes nothing meanwhile and keeps no other one waiting. The older methods share their caches all the same.</summary>
    private List<JobRoute> RoutesAtWork(IEnumerable<JobRoute> running)
    {
        var away = store.Query(data => data.Instances.Where(commands.IsAway).Select(item => item.Id).ToHashSet());
        return [.. running.Where(route => !route.Deduplicated || !away.Contains(route.SourceInstanceId) && !away.Contains(route.TargetInstanceId))];
    }

    private bool MayStart(BackupTask task, string? writer, DateTimeOffset now)
    {
        if (writer is null) return true;
        if (_waitingForMac.TryAdd(task.Id, now)) logger.LogInformation("Task {TaskId} ({TaskName}) waits until the backup of Mac {Access} is through", task.Id, task.Name, writer);
        return now - _waitingForMac[task.Id] >= TimeMachineRules.LongestWait;
    }

    private static long InstanceOf(AppData data, long objectId) => data.Objects.FirstOrDefault(item => item.Id == objectId)?.InstanceId ?? 0;

    private async Task CancelAsync(TransferJob job)
    {
        try { await executor.CancelJobAsync(job); }
        catch (Exception ex) { logger.LogWarning(ex, "Waiting run {JobId} could not be ended", job.Id); }
    }

    private async Task RunAsync(BackupTask task, CancellationToken stoppingToken)
    {
        // Bridge the persisted cancel flag (set by a request) to prompt in-process cancellation: a 1s watcher fires this job's linked token when a
        // running job of this task has CancelRequested.
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var watch = new Timer(_ =>
        {
            try
            {
                if (store.IsCancelRequested(task.Id)) jobCts.Cancel();
            }
            catch { /* watcher is best-effort */ }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        try { await executor.ExecuteAsync(task, jobCts.Token); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "Task {TaskId} execution failed", task.Id); }
    }

    private async Task RecoverConsistencyLeasesAsync(CancellationToken stoppingToken)
    {
        try
        {
            await consistency.RecoverPendingAsync(stoppingToken);
            logger.LogInformation("Docker consistency recovery check completed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Docker consistency recovery check failed");
        }
    }

    /// <summary>
    /// Puts right what says that it is running although nobody works on it. After a start that is what the end of MatBu interrupted, later on what could not be
    /// written when a run ended, because the disk was full.
    /// </summary>
    /// <param name="running">The jobs that really are running; null at the start, when there are none.</param>
    internal void RecoverInterruptedJobs(IReadOnlyCollection<long>? running = null)
    {
        bool IsLost(BackupTask task) => task.State == "Läuft" && task.OwnerUserId == 0 && running?.Contains(task.Id) != true;
        if (running is not null && !store.Query(data => data.Tasks.Any(IsLost))) return;
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var job in data.TransferJobs.Where(job => job.State == "Running" && job.OwnerUserId == 0 && (running is null || data.Tasks.Any(task => task.Id == job.TaskId && IsLost(task)))))
            {
                var task = data.Tasks.FirstOrDefault(task => task.Id == job.TaskId);

                // A run that was cancelled before the restart must stay cancelled, not silently auto-resume.
                if (job.CancelRequested)
                {
                    job.State = "Abgebrochen";
                    job.Phase = JobPhase.Cancelled;
                    job.CancelRequested = false;
                    job.Error = "";
                    job.UpdateDate = now;
                    if (task is not null)
                    {
                        task.State = "Abgebrochen";
                        task.NextRetryDate = null;
                        task.UpdateDate = now;
                    }
                    data.JobSteps.Add(new JobStep
                    {
                        Id = store.NextId(data.JobSteps.Select(step => step.Id)),
                        TransferJobId = job.Id,
                        Sequence = data.JobSteps.Where(step => step.TransferJobId == job.Id).Select(step => step.Sequence).DefaultIfEmpty().Max() + 1,
                        Stage = "Recovery",
                        State = "Cancelled",
                        Message = "Unterbrochener Lauf hatte einen ausstehenden Abbruch; er wurde endgültig abgebrochen statt fortgesetzt.",
                        InstanceName = "Worker",
                        Location = job.CheckpointPath,
                        BytesTransferred = job.BytesTransferred,
                        TotalBytes = job.TotalBytes,
                        CreateDate = now,
                        UpdateDate = now
                    });
                    continue;
                }

                if (task is not null && running is null)
                {
                    // It has not failed, it goes on at once or when its Secondary has called again. Waiting costs no attempt, so the one that was cut off is counted here.
                    (job.State, job.Phase, job.Error) = ("Queued", JobPhase.Queued, "");
                    job.Attempt = Math.Max(1, job.Attempt) + 1;
                    job.SpeedBytesPerSecond = job.ReadSpeedBytesPerSecond = job.WriteSpeedBytesPerSecond = 0;
                }
                else
                {
                    job.State = "Fehler";
                    job.Error = task is null
                        ? "Worker wurde neu gestartet; die zugehörige Job-Konfiguration wurde inzwischen gelöscht und der Lauf kann nicht fortgesetzt werden."
                        : "Das Ergebnis des Laufs konnte nicht gespeichert werden. Bitte prüfen, ob der Datenträger von MatBu voll ist.";
                }
                job.UpdateDate = now;

                // This one ran to its end, so it was an attempt like any other.
                if (task is not null && running is not null) BackupTaskExecutor.PlanRetry(task, job.Attempt);
                else if (task is not null)
                {
                    task.State = "Geplant";
                    // It goes on with this run and is no new start.
                    task.NextRetryDate = now;
                    task.UpdateDate = now;
                }

                data.JobSteps.Add(new JobStep
                {
                    Id = store.NextId(data.JobSteps.Select(step => step.Id)),
                    TransferJobId = job.Id,
                    Sequence = data.JobSteps.Where(step => step.TransferJobId == job.Id).Select(step => step.Sequence).DefaultIfEmpty().Max() + 1,
                    Stage = "Recovery",
                    State = task is null || running is not null ? "Failed" : "Resumed",
                    Message = task is null
                        ? "Unterbrochener Lauf erkannt; die zugehörige Job-Konfiguration existiert nicht mehr und der Lauf wurde endgültig beendet."
                        : running is null ? "Unterbrochener Lauf erkannt und automatisch zur Wiederaufnahme eingeplant." : job.Error,
                    InstanceName = "Worker",
                    Location = job.CheckpointPath,
                    BytesTransferred = job.BytesTransferred,
                    TotalBytes = job.TotalBytes,
                    CreateDate = now,
                    UpdateDate = now
                });
            }

            foreach (var task in data.Tasks.Where(IsLost))
            {
                var last = data.TransferJobs.Where(job => job.TaskId == task.Id).MaxBy(job => job.Id)?.State;
                task.State = last switch { "Completed" => "Gesichert", "Abgebrochen" => "Abgebrochen", _ => "Geplant" };
                task.NextRetryDate = task.State == "Geplant" ? now : null;
                task.UpdateDate = now;
                logger.LogInformation("Task {TaskId} ({TaskName}) was not running any more and is now {State}", task.Id, task.Name, task.State);
            }
        });
    }
}
