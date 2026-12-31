using System.Security.Cryptography;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services.TimeMachine;

/// <summary>One access as the server that serves it needs it. Travels to a Secondary.</summary>
public sealed record TimeMachineShare
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    /// <summary>The NT hash of the password, 32 hexadecimal digits.</summary>
    public string PasswordHash { get; init; } = "";
    /// <summary>The folder of the target object.</summary>
    public string Location { get; init; } = "";
    public long LimitBytes { get; init; }
    /// <summary>The folder was there before, so it is not made again when it is missing.</summary>
    public bool HasFolder { get; init; }

    public string Folder => TimeMachineRules.FolderOf(Location, Name);
}

/// <summary>Everything a Time Machine server has to know; without an access it does not run at all.</summary>
public sealed record TimeMachineSettings
{
    /// <summary>How the server is called in the network.</summary>
    public string ServerName { get; init; } = "MatBu";
    public int Port { get; init; } = TimeMachineRules.DefaultPort;
    public IReadOnlyList<TimeMachineShare> Shares { get; init; } = [];

    /// <summary>Changes whenever something in the settings does.</summary>
    public string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(RepositoryJson.ToBytes(this)));
}

/// <summary>What the server knows about one access.</summary>
public sealed record TimeMachineFigures
{
    public string Name { get; init; } = "";
    public bool HasFolder { get; init; }
    public long UsedBytes { get; init; }
    public long DiskFreeBytes { get; init; }
    public long DiskTotalBytes { get; init; }
    public DateTimeOffset? LastBackupDate { get; init; }
    public DateTimeOffset? LastWriteDate { get; init; }
    public bool IsConnected { get; init; }
    /// <summary>Why a Mac cannot use it; "" = it can.</summary>
    public string Message { get; init; } = "";
}

/// <summary>The answer of a server to its settings, and what it reports afterwards whenever something has changed.</summary>
public sealed record TimeMachineState
{
    public bool IsRunning { get; init; }
    public int Port { get; init; }
    public string Error { get; init; } = "";
    public IReadOnlyList<TimeMachineFigures> Shares { get; init; } = [];
}

/// <summary>What is the same for the pages, the server and the jobs.</summary>
public static class TimeMachineRules
{
    public const int DefaultPort = 445;
    /// <summary>Every Mac sees this one name; behind it is the folder of the access it signed in with.</summary>
    public const string ShareName = "MatBu";
    public const string ParentFolder = "MatBu/time-machine";

    /// <summary>How the server of an instance is called in the network, and in the list of Time Machine on a Mac.</summary>
    public static string ServerNameOf(string instanceName) => $"MatBu {instanceName}";

    /// <summary>A backup writes all the time; a Mac that has only opened the share in the Finder does not.</summary>
    private static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(10);
    /// <summary>A server that has not been heard of for so long says nothing about now.</summary>
    private static readonly TimeSpan TrustFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OldestFigure = TimeSpan.FromMinutes(5);
    /// <summary>The first backup of a Mac may take days; a job does not wait for that.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(24);

    public static string FolderOf(string location, string name) => $"{location.TrimEnd('/', '\\')}/{ParentFolder}/{name}";

    /// <summary>The Mac gets to see its limit, but never more than the disk really has.</summary>
    public static long FreeFor(long limitBytes, long usedBytes, long diskFreeBytes) => Math.Max(0, Math.Min(limitBytes - usedBytes, diskFreeBytes));

    /// <summary>
    /// How long the figure of a connected Mac holds. Counting may keep the disk busy for a tenth of the time; but when the free space of the disk, which costs nothing to ask for,
    /// has moved by a good part of what the Mac has left, the figure is counted anew at once: the Mac must neither run past its limit nor be told "full" after it has made room.
    /// </summary>
    public static TimeSpan FigureHolds(TimeSpan countingTook, TimeSpan atLeast, long leftBytes, long diskChange)
    {
        const long noticeable = 100_000_000;
        var hasMoved = Math.Abs(diskChange) > Math.Max(noticeable, leftBytes / 10);
        var pause = hasMoved ? countingTook : countingTook * 10;
        return pause < atLeast ? atLeast : pause < OldestFigure || atLeast > OldestFigure ? pause : OldestFigure;
    }

    public static bool IsBackingUp(TimeMachineAccess access, DateTimeOffset now) =>
        access is { Enabled: true, IsConnected: true } && access.LastWriteDate > now - QuietAfter && access.ServerDate > now - TrustFor;

    /// <summary>The access whose Mac is writing at this moment into what the job is to read. A copy of a disk image that is being written to is worth nothing.</summary>
    public static TimeMachineAccess? FindWriter(AppData data, BackupTask task, DateTimeOffset now) => AccessesIn(data, task).FirstOrDefault(item => IsBackingUp(item, now));

    /// <summary>The accesses whose folders the job reads.</summary>
    public static IEnumerable<TimeMachineAccess> AccessesIn(AppData data, BackupTask task)
    {
        if (data.Objects.FirstOrDefault(item => item.Id == task.SourceId) is not { Kind: ObjectKind.LocalFolder } source) yield break;
        var location = Clean(source.Location);
        var selection = SourceSelection.Parse(task.SourceSelectionJson);
        IReadOnlyList<string> roots = selection.Count == 0 ? [location] : [.. selection.Select(path => $"{location}/{path}")];
        foreach (var access in data.TimeMachineAccesses)
        {
            if (data.Objects.FirstOrDefault(item => item.Id == access.ObjectId) is not { } target || target.InstanceId != source.InstanceId) continue;
            var folder = Clean(FolderOf(target.Location, access.Name));
            if (roots.Any(root => IsWithin(folder, root) || IsWithin(root, folder))) yield return access;
        }

        static string Clean(string path) => path.Replace('\\', '/').TrimEnd('/');
        static bool IsWithin(string path, string parent) => path.Equals(parent, StringComparison.Ordinal) || path.StartsWith(parent + "/", StringComparison.Ordinal);
    }

    /// <summary>Takes over what a server says about its accesses. An instance speaks only for the targets that lie at it.</summary>
    public static void Record(PersistentStore store, long instanceId, TimeMachineState state)
    {
        store.Update(data =>
        {
            var targets = data.Objects.Where(item => item.InstanceId == instanceId).Select(item => item.Id).ToHashSet();
            var now = DateTimeOffset.UtcNow;
            foreach (var figures in state.Shares)
            {
                if (data.TimeMachineAccesses.FirstOrDefault(item => item.Name == figures.Name && targets.Contains(item.ObjectId)) is not { Enabled: true } access) continue;
                (access.ServerMessage, access.ServerDate) = (figures.Message.Length > 0 ? figures.Message : state.Error, now);
                access.IsReady = state.IsRunning && access.ServerMessage.Length == 0;
                access.IsConnected = figures.IsConnected;
                access.HasFolder |= figures.HasFolder;
                // A folder that cannot be reached says nothing about what is in it.
                if (figures.DiskTotalBytes == 0) continue;
                (access.UsedBytes, access.DiskFreeBytes, access.DiskTotalBytes) = (figures.UsedBytes, figures.DiskFreeBytes, figures.DiskTotalBytes);
                if (figures.LastBackupDate is { } date && !(date <= access.LastBackupDate)) SourceJobs.RecordMac(data, store, access, date, now);
                (access.LastBackupDate, access.LastWriteDate) = (figures.LastBackupDate, figures.LastWriteDate);
            }
        });
    }
}
