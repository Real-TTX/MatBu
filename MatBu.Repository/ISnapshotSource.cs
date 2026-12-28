namespace MatBu.Services.Repository;

/// <summary>An entry as a source delivers it; <see cref="Entry"/> has no content yet.</summary>
/// <param name="Error">Set when the entry is there but cannot be read (German, for the user). For a folder this means: nobody knows what lies in it.</param>
public sealed record SourceEntry(ManifestEntry Entry, string? Error = null);

/// <summary>Where files come from: a folder, an SMB share, a Docker volume. Opened for one run.</summary>
public interface ISnapshotSource : IAsyncDisposable
{
    SnapshotSourceInfo Info { get; }

    /// <summary>
    /// Everything that is to be saved, in the order of <see cref="ManifestOrder"/>, folder by folder, without ever holding more than one listing per level in
    /// memory. An error of a single entry is delivered with it; an exception means that the source as a whole is not there.
    /// </summary>
    IAsyncEnumerable<SourceEntry> ScanAsync(CancellationToken cancellationToken);

    Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken);

    /// <summary>The entry as it is now (without content); null when it is gone. Shows whether a file changed while it was being read.</summary>
    Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken);
}

public sealed record SnapshotBuildRequest
{
    public required string Group { get; init; }
    public required string RunId { get; init; }
    public SnapshotTaskInfo Task { get; init; } = new();
    public string InstanceName { get; init; } = "";
    public string MatBuVersion { get; init; } = "";
    /// <summary>A folder of this job on this computer for the state of an interrupted run; must not lie in the transfer cache (it is cleaned up there).</summary>
    public required string StateFolder { get; init; }
    /// <summary>Encrypts what is written there: the computer that reads the source also has the repository, and that is encrypted.</summary>
    public LocalSeal? Seal { get; init; }
    /// <summary>In every run the n-th part of the unchanged files is read completely anyway, so silent changes are found. 1 = always everything, 0 = never.</summary>
    public int FullReadRuns { get; init; } = 30;
    /// <summary>The size of the source as far as somebody adds it up beside the run, 0 as long as it is not known; only for the progress of a first version.</summary>
    public Func<long>? SourceBytes { get; init; }
    /// <summary>How often a run writes down how far it has come.</summary>
    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(60);
}

public sealed record SnapshotBuildResult
{
    public required SnapshotInfo Snapshot { get; init; }
    /// <summary>The version was completed by an earlier attempt of the same run; nothing was read now.</summary>
    public bool WasCompletedBefore { get; init; }
    /// <summary>The first 100 warnings, for the log of the job.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public long WarningCount { get; init; }
    /// <summary>At least 20 % of the files of the last version are gone, or more than half of a few: old versions must not be deleted until someone has looked.</summary>
    public bool SourceShrank { get; init; }
    public long ParentFiles { get; init; }
    /// <summary>Files of the last version that are neither at their place nor, with the same content, anywhere else.</summary>
    public long GoneFiles { get; init; }
}

/// <summary>How far a run is; <see cref="TotalBytes"/> is the size of the last version until the scan is through, and 0 while nothing says how much there is.</summary>
public sealed record SnapshotProgress(long Files, long Bytes, long TotalBytes, long ReadBytes, long SentBytes, long StoredBytes, string Current);

public sealed record RestoreProgress(long Files, long Bytes, long TotalBytes, long WrittenBytes, string Current);

public sealed record RestoreReport
{
    public long Files { get; init; }
    public long Folders { get; init; }
    public long Bytes { get; init; }
    /// <summary>Files that already had the right content.</summary>
    public long UnchangedFiles { get; init; }
    public long ErrorCount { get; init; }
    /// <summary>The first 100 errors (German).</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>Where files are written to when a version is restored.</summary>
public interface IRestoreTarget : IAsyncDisposable
{
    Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken);
    /// <summary>Writes a file beside its final name and renames it when it is complete. True: it already had this content and was left alone.</summary>
    Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken);
    Task WriteLinkAsync(ManifestEntry entry, CancellationToken cancellationToken);
    /// <summary>After everything lies in its place: times and rights of the folders.</summary>
    Task FinishAsync(CancellationToken cancellationToken);
}
