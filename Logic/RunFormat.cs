using System.Globalization;
using MatBu.Models;

namespace MatBu.Logic;

/// <summary>
/// How the pages of the runs (dashboard, history, run, protocol, restore) show sizes, speeds, durations and states: the same words and
/// units everywhere, German numbers whatever the culture of the server, and the same output as the live scripts (jobs-live.js,
/// job-detail-live.js), so a value does not change its look when the script takes it over.
/// </summary>
public static class RunFormat
{
    // MatBu runs with invariant globalization (no culture data at all): the German punctuation of numbers is set by hand.
    private static readonly NumberFormatInfo GermanNumbers = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = ".",
    };

    public static string Bytes(long value) => value switch
    {
        >= 1024L * 1024 * 1024 * 1024 => $"{Number(value / 1024d / 1024d / 1024d / 1024d, 2)} TiB",
        >= 1024L * 1024 * 1024 => $"{Number(value / 1024d / 1024d / 1024d, 2)} GiB",
        >= 1024L * 1024 => $"{Number(value / 1024d / 1024d, 1)} MiB",
        >= 1024 => $"{Number(value / 1024d, 1)} KiB",
        _ => $"{Math.Max(0, value)} B",
    };

    /// <summary>As a Mac and the label of a disk count it: 1000 GB are 1 TB.</summary>
    public static string DecimalBytes(long value) => value switch
    {
        >= 1_000_000_000_000 => $"{Number(value / 1e12, 2)} TB",
        >= 1_000_000_000 => $"{Number(value / 1e9, 1)} GB",
        >= 1_000_000 => $"{Number(value / 1e6, 0)} MB",
        > 0 => "unter 1 MB",
        _ => "0 GB",
    };

    public static string Speed(long bytesPerSecond) => bytesPerSecond switch
    {
        <= 0 => "—",
        >= 1024 * 1024 => $"{Number(bytesPerSecond / 1024d / 1024d, 1)} MB/s",
        _ => $"{Number(bytesPerSecond / 1024d, 1)} KB/s",
    };

    public static string Number(double value, int decimals) => value.ToString("N" + decimals, GermanNumbers);

    public static string Percent(double value) => $"{Number(value, 1)}%";

    /// <summary>
    /// The bytes that are through the whole pipeline: written, but never more than were transferred. A deduplicated run counts what it has compared with the
    /// target (<see cref="TransferJob.BytesTransferred"/>); of that it writes only what is new, so the written bytes say nothing about how far it is.
    /// </summary>
    public static long CompletedBytes(TransferJob job) =>
        job.Method == BackupMethod.Deduplicated ? job.BytesTransferred
        : job.BytesWritten > 0 ? Math.Min(job.BytesTransferred, job.BytesWritten) : job.BytesTransferred;

    /// <summary>How far a run is, from 0 to 100 (of its total bytes).</summary>
    public static int Progress(TransferJob job) => Share(CompletedBytes(job), job.TotalBytes);

    /// <summary>
    /// The overall progress of the run page, as job-detail-live.js computes it: the stage at the front decides, each in its own unit
    /// (written or transferred bytes of the stored estimate, read bytes of the source estimate); a completed run is at 100.
    /// </summary>
    public static int OverallProgress(TransferJob job, bool isCrossInstance)
    {
        if (job.State == "Completed") return 100;
        if (job.Method == BackupMethod.Deduplicated) return Progress(job);
        var estimate = job.EstimatedStoredBytes > 0 ? job.EstimatedStoredBytes : job.TotalBytes;
        if (job.BytesWritten > 0) return Share(job.BytesWritten, estimate);
        if (isCrossInstance && job.BytesTransferred > 0) return Share(job.BytesTransferred, estimate);
        return job.BytesRead > 0 ? Share(job.BytesRead, job.EstimatedSourceBytes) : 0;
    }

    /// <summary>A first version is read before its size is known: no percentage then, neither 0 nor 100.</summary>
    public static bool IsSizeUnknown(TransferJob job) => job.Method == BackupMethod.Deduplicated && job.State == "Running" && job.TotalBytes <= 0;

    public static string Percentage(TransferJob job, int progress) => IsSizeUnknown(job) ? "—" : $"{progress}%";

    // Proxmox reads and sends on its own; a guest has figures once it is through.
    private const string ProxmoxAtWork = "Proxmox sichert selbst, die Zahlen folgen je Gast";
    private static bool IsFromProxmox(TransferJob job) => job.SourceObjectKind == nameof(ObjectKind.Proxmox);

    /// <summary>"1,2 GiB / 80,0 GiB" of a deduplicated run.</summary>
    public static string Compared(TransferJob job) => IsSizeUnknown(job)
        ? IsFromProxmox(job) ? ProxmoxAtWork : $"{Bytes(ComparedBytes(job))}, der Umfang wird noch gezählt"
        : $"{Bytes(ComparedBytes(job))} / {Bytes(Math.Max(ComparedBytes(job), job.TotalBytes))}";

    /// <summary>How much of the source a deduplicated run has compared with the target.</summary>
    public static long ComparedBytes(TransferJob job) => Math.Max(job.BytesTransferred, job.State == "Completed" || IsFromProxmox(job) ? job.SourceBytes : 0);

    /// <summary>How much of it was new there. Runs that are not finished know it only from their progress.</summary>
    public static long NewBytes(TransferJob job) => Math.Max(job.BytesWritten, job.StoredBytes);

    /// <summary>The figures of a run in one line.</summary>
    public static string Pipeline(TransferJob job)
    {
        if (job.Method != BackupMethod.Deduplicated) return $"Gelesen {Bytes(job.BytesRead)} · übertragen {Bytes(job.BytesTransferred)} · geschrieben {Bytes(job.BytesWritten)}";
        if (TransferJobLogic.IsRestore(job)) return $"Wiederhergestellt {Bytes(job.BytesTransferred)}";
        if (ComparedBytes(job) == 0 && IsFromProxmox(job) && TransferJobLogic.IsActive(job.State)) return ProxmoxAtWork;
        var read = job.BytesRead > 0 ? $" · gelesen {Bytes(job.BytesRead)}" : "";
        return $"Verglichen {Bytes(ComparedBytes(job))}{read} · neu gespeichert {Bytes(NewBytes(job))}";
    }

    /// <summary>"3 Hinweise": files a run could not save as they are.</summary>
    public static string Warnings(TransferJob job) => job.WarningCount == 1 ? "1 Hinweis" : $"{Number(job.WarningCount, 0)} Hinweise";

    /// <summary>"15.003", whatever the culture is.</summary>
    public static string Count(long value) => Number(value, 0);

    public static int Share(long value, long total) => total <= 0 ? 0 : (int)Math.Clamp(value * 100 / total, 0, 100);

    /// <summary>What is left of a run: its end for a finished one, else the time at the current speed.</summary>
    public static string Remaining(TransferJob job)
    {
        switch (job.State)
        {
            case "Fehler" or "Failed":
                return "Fehlgeschlagen";
            case "Abgebrochen" or "Cancelled":
                return "Abgebrochen";
            case "Completed":
                return "Fertig";
        }

        var completed = CompletedBytes(job);
        if (job.TotalBytes <= 0)
        {
            return "—";
        }

        if (completed >= job.TotalBytes)
        {
            return "Fertig";
        }

        return job.SpeedBytesPerSecond <= 0 ? "—" : Duration((double)(job.TotalBytes - completed) / job.SpeedBytesPerSecond);
    }

    public static string Duration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0)
        {
            return "—";
        }

        var rest = (long)Math.Ceiling(seconds);
        var days = rest / 86400;
        rest %= 86400;
        var hours = rest / 3600;
        rest %= 3600;
        var minutes = rest / 60;
        rest %= 60;
        if (days > 0) return $"{days}T {hours}Std";
        if (hours > 0) return $"{hours}Std {minutes}Min";
        return minutes > 0 ? $"{minutes}Min {rest}Sek" : $"{rest}Sek";
    }

    /// <summary>The colour class of a run's state badge.</summary>
    public static string StateClass(string state) => state switch
    {
        "Fehler" or "Failed" or "Abgebrochen" or "Cancelled" => "offline",
        "Running" or "Queued" or "Geplant" => "warning",
        _ => "",
    };

    /// <summary>The colour class of a step's state badge.</summary>
    public static string StepStateClass(string state) => state switch
    {
        "Failed" or "Cancelled" => "offline",
        "Started" or "Queued" or "Resumed" => "warning",
        _ => "",
    };

    public static string CompressionName(BackupCompression value) => value switch
    {
        BackupCompression.Fast => "Brotli schnell",
        BackupCompression.Balanced => "Brotli ausgewogen",
        BackupCompression.Maximum => "Brotli maximal",
        _ => "Unkomprimiert",
    };

    public static string ConsistencyName(BackupConsistencyMode value) => value switch
    {
        BackupConsistencyMode.DockerPause => "Docker Pause",
        BackupConsistencyMode.DockerExec => "Docker Pre-/Post-Hook",
        _ => "Crash-konsistent",
    };

    /// <summary>Stored bytes as a share of the source bytes ("42,0%").</summary>
    public static string CompressionRate(TransferJob job) => job.SourceBytes <= 0 ? "—" : Percent(job.StoredBytes * 100d / job.SourceBytes);

    /// <summary>Reused bytes as a share of the source bytes (incremental methods).</summary>
    public static string Efficiency(TransferJob job) =>
        job.SourceBytes <= 0 ? "—" : Percent(Math.Clamp(job.ReusedBytes * 100d / job.SourceBytes, 0d, 100d));

    public static string SnapshotLabel(TransferJob job) => job.SnapshotId <= 0 ? "—" : job.SnapshotId.ToString(CultureInfo.InvariantCulture);

    /// <summary>"14:05:03" in the time zone of the settings (AppTime; the live scripts use the same).</summary>
    public static string Time(DateTimeOffset value) => value.InAppZone().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>"09.11.26 14:05:03" in the time zone of the settings (AppTime; the live scripts use the same).</summary>
    public static string Timestamp(DateTimeOffset value) => value.InAppZone().ToString("dd.MM.yy HH:mm:ss", CultureInfo.InvariantCulture);
}
