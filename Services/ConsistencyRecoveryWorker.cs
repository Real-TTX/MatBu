namespace MatBu.Services;

/// <summary>
/// On a Secondary: finishes the Docker consistency leases (paused containers, post hooks) a crashed run left behind. On a Primary the job
/// executor does this itself once it holds the executor lock (<see cref="DockerVolumeBackupWorker"/>).
/// </summary>
public sealed class ConsistencyRecoveryWorker(DockerConsistencyService consistency, ILogger<ConsistencyRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!MatBuRole.IsSecondary)
        {
            return;
        }

        try
        {
            await consistency.RecoverPendingAsync(stoppingToken);
            logger.LogInformation("Docker consistency recovery check completed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "Docker consistency recovery check failed"); }
    }
}
