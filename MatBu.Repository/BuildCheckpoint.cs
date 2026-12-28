using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MatBu.Services.Repository;

/// <summary>When a run looked at the source (nanoseconds since 1970).</summary>
internal readonly record struct ScanWindow(long From, long To)
{
    private const long Tolerance = 2_000_000_000;

    /// <summary>
    /// A file that was changed while (or just before) a run looked at it may have been changed once more without a new time, because times are not exact
    /// everywhere: that it looks unchanged proves nothing. The change time decides where there is one, because no program can set it.
    /// </summary>
    public bool Contains(ManifestEntry entry)
    {
        var time = entry.Changed != 0 ? entry.Changed : entry.Modified;
        return time >= From - Tolerance && time <= To + Tolerance;
    }
}

/// <summary>What a run has finished: whole parts of its manifest, and the lines after the last part. What lies before the end of an earlier piece counts from there.</summary>
internal sealed record CheckpointPiece
{
    public long RunNumber { get; init; }
    public ScanWindow Scan { get; init; }
    public IReadOnlyList<ManifestRef> Manifest { get; init; } = [];
    public byte[] Lines { get; init; } = [];
}

/// <summary>A file that was being read: its complete lists are stored blocks, so this stays small however long the file is.</summary>
internal sealed record CheckpointFile
{
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public long Modified { get; init; }
    public long Changed { get; init; }
    public ulong FileId { get; init; }
    public ScanWindow Scan { get; init; }
    /// <summary>The end of the last complete block.</summary>
    public long Offset { get; init; }
    public IReadOnlyList<ChunkId> Lists { get; init; } = [];
    public IReadOnlyList<ChunkRef> Rest { get; init; } = [];
}

/// <summary>What the caller has to learn even when the answer to the commit is lost.</summary>
internal sealed record CheckpointOutcome
{
    public ScanWindow Scan { get; init; }
    public bool SourceShrank { get; init; }
    public long ParentFiles { get; init; }
    public long GoneFiles { get; init; }
    public long WarningCount { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// "progress.json" in the state folder of a job: how far a run has come, written after everything it names lies safely in the repository. Line 1 is the
/// content, line 2 its SHA-256; a file that does not fit is ignored, because without it a run only takes longer. It holds names of files, so it may be sealed.
/// </summary>
internal sealed record BuildCheckpoint
{
    private const string FileName = "progress.json";
    private const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public string RepositoryId { get; init; } = "";
    public string Group { get; init; } = "";
    public string RunId { get; init; } = "";
    public string ParentId { get; init; } = "";
    public long ReadBytes { get; init; }
    public long NewBytes { get; init; }
    public long StoredBytes { get; init; }
    /// <summary>The newest first; older ones hold what the newer run had not reached yet when it was interrupted as well.</summary>
    public IReadOnlyList<CheckpointPiece> Pieces { get; init; } = [];
    public IReadOnlyList<CheckpointFile> Files { get; init; } = [];
    public CheckpointOutcome? Outcome { get; init; }

    public static BuildCheckpoint? Load(string stateFolder, LocalSeal? seal = null) => StateFile.Load<BuildCheckpoint>(stateFolder, FileName, seal) is { Version: CurrentVersion } checkpoint ? checkpoint : null;
    public void Save(string stateFolder, LocalSeal? seal = null) => StateFile.Save(stateFolder, FileName, this, seal);
    public static void Delete(string stateFolder) => File.Delete(Path.Combine(stateFolder, FileName));
}

/// <summary>"last-run.json": when the newest version of this computer looked at the source.</summary>
internal sealed record LastRun(string SnapshotId, ScanWindow Scan)
{
    private const string FileName = "last-run.json";

    public static LastRun? Load(string stateFolder) => StateFile.Load<LastRun>(stateFolder, FileName);
    public void Save(string stateFolder) => StateFile.Save(stateFolder, FileName, this);
}

internal static class StateFile
{
    /// <summary>Null when it is not there, damaged, not readable or sealed with another key.</summary>
    public static T? Load<T>(string folder, string name, LocalSeal? seal = null) where T : class
    {
        try
        {
            var file = File.ReadAllBytes(Path.Combine(folder, name));
            var bytes = (seal is null ? file : seal.Open(file, name)).AsSpan();
            var end = bytes.IndexOf((byte)'\n');
            if (end <= 0 || !Encoding.ASCII.GetString(bytes[(end + 1)..]).Trim().Equals(Convert.ToHexStringLower(SHA256.HashData(bytes[..end])), StringComparison.Ordinal)) return null;
            return RepositoryJson.FromBytes<T>(bytes[..end]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidDataException) { return null; }
    }

    public static void Save<T>(string folder, string name, T value, LocalSeal? seal = null)
    {
        var json = RepositoryJson.ToBytes(value);
        byte[] content = [.. json, (byte)'\n', .. Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(json))), (byte)'\n'];
        var path = Path.Combine(folder, name);
        var partial = path + ".partial";
        using (var output = File.Create(partial))
        {
            output.Write(seal is null ? content : seal.Seal(content, name));
            output.Flush(flushToDisk: true);
        }
        File.Move(partial, path, overwrite: true);
        PosixFile.FlushFolder(folder);
    }
}
