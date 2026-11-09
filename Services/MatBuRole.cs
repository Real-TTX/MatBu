namespace MatBu.Services;

/// <summary>
/// What this process of MatBu is, from its environment. A container without any variable is a complete Primary: web, scheduler,
/// notifications and the jobs (<see cref="JobExecutorLock"/> makes sure only one process per data folder runs the jobs, so a second
/// container on the same volume never runs a job twice).
/// <list type="bullet">
/// <item><c>MATBU_INSTANCE_ROLE=Secondary</c>: a remote instance that executes the commands of its Primary, never jobs of its own.</item>
/// <item><c>MATBU_DOCKER_WORKER=true</c>: the second container of a split installation (Mattiverse): no scheduler and no notifications;
/// it runs the jobs whenever it holds the executor lock.</item>
/// </list>
/// <c>MATBU_ALL_IN_ONE</c> of older compose files is no longer needed and is ignored.
/// </summary>
public static class MatBuRole
{
    public static bool IsSecondary =>
        string.Equals(Environment.GetEnvironmentVariable("MATBU_INSTANCE_ROLE"), "Secondary", StringComparison.OrdinalIgnoreCase);

    public static bool IsTransferWorker =>
        string.Equals(Environment.GetEnvironmentVariable("MATBU_DOCKER_WORKER"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder of the database, the keys, the settings and the caches (<c>MATBU_DATA_PATH</c>, else <c>data</c> beside the app).</summary>
    public static string DataPath(IHostEnvironment environment) =>
        Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? Path.Combine(environment.ContentRootPath, "data");
}

/// <summary>
/// The right to run the jobs of one data folder: an exclusive lock on <c>executor.lock</c> that the process holds while it lives. Two
/// containers on the same volume (web and worker of a split installation, or an old compose next to a new one) would otherwise start the same
/// job twice and overwrite each other's archives. The second process waits and takes over when the first one stops; the operating system
/// frees the lock of a process that crashed.
/// </summary>
public sealed class JobExecutorLock : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private readonly FileStream _lock;

    private JobExecutorLock(FileStream heldLock) => _lock = heldLock;

    public static async Task<JobExecutorLock> AcquireAsync(string dataPath, ILogger logger, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(dataPath);
        var path = Path.Combine(dataPath, "executor.lock");
        var waitingLogged = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new JobExecutorLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException)
            {
                if (!waitingLogged)
                {
                    logger.LogInformation("Another MatBu process runs the jobs of {DataPath}; this one takes over when that process stops", dataPath);
                    waitingLogged = true;
                }
            }

            await Task.Delay(RetryInterval, cancellationToken);
        }
    }

    public void Dispose() => _lock.Dispose();
}
