using System.Globalization;
using System.Text.RegularExpressions;
using MatBu.Services.Repository;

namespace MatBu.Services.TimeMachine;

/// <summary>What the folder of an access takes of the disk, and when its Mac wrote and finished a backup last.</summary>
public sealed record FolderUsage
{
    public long Bytes { get; init; }
    public DateTimeOffset? LastWrite { get; init; }
    public DateTimeOffset? LastBackup { get; init; }
}

/// <summary>The folder of one access. A Mac puts a disk image into it: a folder with a list of its backups and thousands of files of equal size ("bands").</summary>
public static partial class TimeMachineFolder
{
    /// <summary>The Mac makes it at the start of its first backup, with an empty list, and adds every backup that is complete.</summary>
    private const string HistoryFile = "com.apple.TimeMachine.SnapshotHistory.plist";
    private const long LargestHistory = 16 * 1024 * 1024;
    private const string TestAttribute = "user.matbu.test";

    [GeneratedRegex(@"Snapshots</key>\s*<array\s*(/>|>\s*</array>)")] private static partial Regex EmptyHistory();
    [GeneratedRegex(@"SnapshotCompletionDate</key>\s*<date>([^<]+)</date>")] private static partial Regex CompletionDate();

    /// <summary>Reads what every file really takes, not how long it is: a Mac gives back space by punching holes into the bands.</summary>
    public static FolderUsage Measure(string folder, CancellationToken cancellationToken)
    {
        long bytes = 0, written = 0;
        DateTimeOffset? backup = null;
        var waiting = new Stack<(string Path, int Depth)>([(folder, 0)]);
        while (waiting.TryPop(out var next))
        {
            string[] entries;
            // Files come and go while a Mac is at it.
            try { entries = Directory.GetFileSystemEntries(next.Path); }
            catch (DirectoryNotFoundException) when (next.Depth > 0) { continue; }
            foreach (var path in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (UsageOf(path) is not { } entry) continue;
                bytes += entry.Bytes;
                if (entry.IsFolder)
                {
                    waiting.Push((path, next.Depth + 1));
                    continue;
                }
                written = Math.Max(written, entry.Modified);
                if (Path.GetFileName(path) == HistoryFile && ReadLastBackup(path, entry.Modified) is { } date && (backup is null || date > backup)) backup = date;
            }
        }
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? lastWrite = written == 0 ? null : new DateTimeOffset(FileTimes.ToUtc(written), TimeSpan.Zero);
        return new FolderUsage { Bytes = bytes, LastWrite = lastWrite > now ? now : lastWrite, LastBackup = backup > now ? now : backup };
    }

    private static (bool IsFolder, long Bytes, long Modified)? UsageOf(string path)
    {
        if (OperatingSystem.IsLinux())
            return LinuxFile.GetUsage(path) is { } usage ? (usage.Type == LinuxFileStatus.Folder, usage.AllocatedBytes, usage.Modified) : null;
        if (Directory.Exists(path)) return (true, 0, 0);
        var file = new FileInfo(path);
        return file.Exists ? (false, file.Length, FileTimes.From(file.LastWriteTimeUtc)) : null;
    }

    /// <summary>The newest date in the list of the Mac; null = no backup is complete yet; the time of the file itself when the list cannot be read.</summary>
    private static DateTimeOffset? ReadLastBackup(string path, long modified)
    {
        try
        {
            if (new FileInfo(path).Length <= LargestHistory)
            {
                var history = File.ReadAllText(path);
                if (EmptyHistory().IsMatch(history)) return null;
                var dates = CompletionDate().Matches(history)
                    .Select(match => DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : default).ToList();
                if (dates.Count > 0 && dates.Max() is var newest && newest != default) return newest.ToUniversalTime();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return new DateTimeOffset(FileTimes.ToUtc(modified), TimeSpan.Zero);
    }

    /// <summary>A Mac keeps its own metadata with every file, in extended attributes. Without them its backups fail in the middle.</summary>
    public static void RequireAttributes(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            LinuxFile.SetAttribute(folder, TestAttribute, [1]);
            LinuxFile.RemoveAttribute(folder, TestAttribute);
        }
        catch (IOException ex) when (ex.HResult == LinuxFile.NotSupported)
        {
            throw new IOException("Das Dateisystem dieses Ziels speichert keine erweiterten Attribute, und die braucht Time Machine. Geeignet sind zum Beispiel ext4, xfs, btrfs und ZFS, nicht aber eine eingehängte Netzwerkfreigabe.", ex);
        }
    }

    public static (long Free, long Total) SpaceOf(string folder)
    {
        // The mount the folder really lies on: DriveInfo of the path itself, not of its root ("/" for everything on Linux).
        var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(folder))! : folder);
        return (drive.AvailableFreeSpace, drive.TotalSize);
    }
}
