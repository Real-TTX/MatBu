using MatBu.Data;

namespace MatBu.Services;

public sealed record TransferCacheCleanupResult(int DeletedFiles, long ReclaimedBytes);

public sealed class TransferCacheMaintenanceService(
    ArchiveService archiveService,
    PersistentStore store,
    ILogger<TransferCacheMaintenanceService> logger,
    TransferSettingsStore? transferSettings = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan CommandRetention = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Cleanup();
        TrimHistory();
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            Cleanup();
            TrimHistory();
        }
    }

    private void Cleanup()
    {
        try
        {
            var retention = ResolveRetention();
            var result = CleanupExpiredFiles(archiveService.CacheDirectory, DateTime.UtcNow.Subtract(retention));
            if (result.DeletedFiles > 0)
                logger.LogInformation(
                    "Removed {Files} expired transfer cache files and reclaimed {Bytes} bytes",
                    result.DeletedFiles,
                    result.ReclaimedBytes);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Expired transfer cache cleanup failed");
        }
    }

    /// <summary>Protocol entries and finished commands only serve looking back; without a limit they make every backup write to a growing database.</summary>
    private void TrimHistory()
    {
        try
        {
            var settings = transferSettings?.Read() ?? TransferSettings.FromEnvironmentDefaults();
            var now = DateTimeOffset.UtcNow;
            var (steps, removedCommands) = store.TrimHistory(now.AddDays(-settings.HistoryRetentionDays), now - CommandRetention);
            if (steps + removedCommands > 0) logger.LogInformation("Removed {Steps} old protocol entries and {Commands} finished Secondary commands", steps, removedCommands);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Old protocol entries could not be removed");
        }
    }

    public static TransferCacheCleanupResult CleanupExpiredFiles(string cacheDirectory, DateTime cutoffUtc)
    {
        if (!Directory.Exists(cacheDirectory)) return new TransferCacheCleanupResult(0, 0);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory)) + Path.DirectorySeparatorChar;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var deleted = 0;
        long reclaimed = 0;
        foreach (var path in Directory.EnumerateFiles(cacheDirectory, "*", options))
        {
            var fullPath = Path.GetFullPath(path);
            if (!fullPath.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            try
            {
                var info = new FileInfo(fullPath);
                if (info.LastWriteTimeUtc >= cutoffUtc) continue;
                var length = info.Length;
                info.Delete();
                reclaimed += length;
                deleted++;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        foreach (var directory in Directory.EnumerateDirectories(cacheDirectory, "*", options).OrderByDescending(path => path.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new TransferCacheCleanupResult(deleted, reclaimed);
    }

    private TimeSpan ResolveRetention() =>
        TimeSpan.FromHours((transferSettings?.Read() ?? TransferSettings.FromEnvironmentDefaults()).CacheRetentionHours);
}
