using MatBu.Models;

namespace MatBu.Logic;

/// <summary>The health of the backups for monitoring software and the short summary of the API.</summary>
public static class MonitoringLogic
{
    /// <summary>
    /// Healthy when every object is reachable, no job is in its error state, no run failed in the last 24 hours and none has been waiting for its Secondary for more
    /// than an hour. Open with a session or with the monitoring token (header <c>X-MatBu-Token</c>).
    /// </summary>
    public static (bool Healthy, object Payload) Health(Biz biz, string? monitoringToken)
    {
        if (!biz.IsSignedIn && !biz.Store.IsMonitoringTokenValid(monitoringToken))
        {
            throw new SignInRequiredException();
        }

        var data = biz.Store.ReadOverview();
        var failureCutoff = DateTimeOffset.UtcNow.AddHours(-24);
        var unhealthyObjects = data.Objects.Where(BackupObjectLogic.HasFailedTest)
            .Select(item => new { item.Id, item.Name, status = item.Status.ToString(), item.Detail })
            .ToList();
        var failedJobs = data.TransferJobs.Count(job => job.State.Equals("Fehler", StringComparison.OrdinalIgnoreCase) && job.UpdateDate >= failureCutoff);
        var failedTasks = data.Tasks.Where(task => task.State.Equals("Fehler", StringComparison.OrdinalIgnoreCase))
            .Select(task => new { task.Id, task.Name, task.LastRun })
            .ToList();
        var waitingJobs = data.TransferJobs.Count(job => TransferJobLogic.WaitsForLong(job, DateTimeOffset.UtcNow));
        var healthy = unhealthyObjects.Count == 0 && failedJobs == 0 && failedTasks.Count == 0 && waitingJobs == 0;
        return (healthy, new
        {
            status = healthy ? "Healthy" : "Degraded",
            timestamp = DateTimeOffset.UtcNow,
            objects = new { total = data.Objects.Count, unhealthy = unhealthyObjects },
            tasks = new { failed = failedTasks },
            jobs = new
            {
                failed = failedJobs,
                failureWindowHours = 24,
                active = data.TransferJobs.Count(job => job.State == "Running"),
                waiting = waitingJobs,
            },
        });
    }

    public static object Summary(Biz biz)
    {
        biz.RequireSignedIn();
        var data = biz.Store.ReadOverview();
        return new
        {
            activeTasks = data.Tasks.Count(task => task.Enabled),
            healthyObjects = data.Objects.Count(item => item.Status == ObjectStatus.Healthy),
            attentionObjects = data.Objects.Count(BackupObjectLogic.HasFailedTest),
            lastBackup = data.Tasks.Where(task => task.LastRun is not null).OrderByDescending(task => task.LastRun).FirstOrDefault()?.LastRun,
        };
    }
}
