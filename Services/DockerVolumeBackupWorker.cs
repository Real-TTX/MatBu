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
    DockerConsistencyService consistency,
    IHostEnvironment environment,
    ILogger<DockerVolumeBackupWorker> logger) : BackgroundService
{
    /// <summary>Since when a job waits for a Mac that is writing into its source.</summary>
    private readonly Dictionary<long, DateTimeOffset> _waitingForMac = [];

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
                foreach (var (task, route) in PlannedJobs())
                {
                    // Planned again while it still runs: it starts anew when it is through.
                    if (running.ContainsKey(task.Id) || !JobLanes.MayStart(route, [.. running.Values.Select(item => item.Route)])) continue;
                    running.Add(task.Id, (route, Task.Run(() => RunAsync(task, stoppingToken), CancellationToken.None)));
                }
                // When a job is through, the next one does not wait for the whole cycle.
                await Task.WhenAny([Task.Delay(TimeSpan.FromSeconds(5), stoppingToken), .. running.Values.Select(item => item.Work)]);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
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

    /// <summary>What may start now. A job whose source a Mac is backing up to at the moment stays planned, and keeps nobody else waiting.</summary>
    internal List<(BackupTask Task, JobRoute Route)> PlannedJobs()
    {
        var now = DateTimeOffset.UtcNow;
        var planned = store.Query(data => data.Tasks.Where(task => task.State == "Geplant").ToList().Select(task =>
            (Task: task, Route: new JobRoute(task.Method == BackupMethod.Deduplicated, InstanceOf(data, task.SourceId), InstanceOf(data, task.TargetId)), Writer: TimeMachineRules.FindWriter(data, task, now)?.Name)).ToList());
        foreach (var id in _waitingForMac.Keys.Where(id => planned.All(item => item.Task.Id != id || item.Writer is null)).ToList()) _waitingForMac.Remove(id);
        return [.. planned.Where(item => MayStart(item.Task, item.Writer, now)).Select(item => (item.Task, item.Route))];
    }

    private bool MayStart(BackupTask task, string? writer, DateTimeOffset now)
    {
        if (writer is null) return true;
        if (_waitingForMac.TryAdd(task.Id, now)) logger.LogInformation("Task {TaskId} ({TaskName}) waits until the backup of Mac {Access} is through", task.Id, task.Name, writer);
        return now - _waitingForMac[task.Id] >= TimeMachineRules.LongestWait;
    }

    private static long InstanceOf(AppData data, long objectId) => data.Objects.FirstOrDefault(item => item.Id == objectId)?.InstanceId ?? 0;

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

    internal void RecoverInterruptedJobs()
    {
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var job in data.TransferJobs.Where(job => job.State == "Running"))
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

                job.State = "Fehler";
                job.Error = task is null
                    ? "Worker wurde neu gestartet; die zugehörige Job-Konfiguration wurde inzwischen gelöscht und der Lauf kann nicht fortgesetzt werden."
                    : "Worker wurde neu gestartet; der Lauf wird automatisch vom vorhandenen Checkpoint fortgesetzt.";
                job.UpdateDate = now;

                if (task is not null)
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
                    State = task is null ? "Failed" : "Resumed",
                    Message = task is null
                        ? "Unterbrochener Lauf erkannt; die zugehörige Job-Konfiguration existiert nicht mehr und der Lauf wurde endgültig beendet."
                        : "Unterbrochener Lauf erkannt und automatisch zur Wiederaufnahme eingeplant.",
                    InstanceName = "Worker",
                    Location = job.CheckpointPath,
                    BytesTransferred = job.BytesTransferred,
                    TotalBytes = job.TotalBytes,
                    CreateDate = now,
                    UpdateDate = now
                });
            }
        });
    }
}
