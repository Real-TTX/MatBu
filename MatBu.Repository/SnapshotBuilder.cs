namespace MatBu.Services.Repository;

/// <summary>The sizes and times a run works with; tests make them smaller.</summary>
public sealed record SnapshotBuilderLimits
{
    /// <summary>For blocks on their way to the repository and the buffer files are read into.</summary>
    public long MemoryBytes { get; init; } = MemoryShare.Of(48L * 1024 * 1024);
    /// <summary>Batches of blocks that are sent at the same time.</summary>
    public int Senders { get; init; } = 4;
    /// <summary>So many blocks of a file stand in its entry; a longer file has them in lists.</summary>
    public int BlocksInEntry { get; init; } = 1024;
    public int BlocksInList { get; init; } = ChunkList.MaximumCount;
    /// <summary>The longest time the repository hears nothing of a run.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>The clock of the computer the files lie on; compared with their times.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>
/// Makes a version out of a source: goes through it side by side with the last version (both in the order of the manifest, so nothing is ever held in memory),
/// takes over what has not changed, reads the rest, and commits when every block is safe. An interrupted run is continued where it was.
/// <para>What is read: a file whose size, time, change time or inode differs; one that was changed around the time of the last run (its time proves nothing);
/// one the last version only has with a warning; one with blocks the repository lost; and in every run the n-th part of all others, so silent changes are found.</para>
/// <para>What is never done: concluding from something that cannot be read that it was deleted. An unreadable file or folder keeps what the last version had,
/// a source that is gone or suddenly empty ends the run.</para>
/// </summary>
public sealed class SnapshotBuilder(ILogger<SnapshotBuilder> logger)
{
    public SnapshotBuilderLimits Limits { get; init; } = new();

    /// <summary>
    /// Any exception means: there is no new version, and calling again (with a new session) continues. <see cref="SnapshotSourceException"/> comes from the
    /// source, <see cref="RepositoryException"/> from the repository; the messages of both are meant for the user.
    /// </summary>
    public async Task<SnapshotBuildResult> RunAsync(ISnapshotSource source, IRepositorySession session, MetadataCache cache, SnapshotBuildRequest request, IProgress<SnapshotProgress>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(request.StateFolder);
        if (session.Info.Completed is { } completed) return await FindCompletedAsync(completed, session, request, cancellationToken);
        await using var run = new SnapshotRun(source, session, cache, request, Limits, progress, logger, cancellationToken);
        return await run.ExecuteAsync();
    }

    /// <summary>The version is there, only the answer never arrived. The warnings and the guard against a shrunken source must not get lost with it.</summary>
    private static async Task<SnapshotBuildResult> FindCompletedAsync(SnapshotDocument completed, IRepositorySession session, SnapshotBuildRequest request, CancellationToken cancellationToken)
    {
        var result = new SnapshotBuildResult { Snapshot = SnapshotInfo.Of(completed), WasCompletedBefore = true, WarningCount = completed.Stats.Warnings };
        if (BuildCheckpoint.Load(request.StateFolder, request.Seal) is { } checkpoint && checkpoint.RunId == request.RunId && checkpoint.Group == request.Group)
        {
            BuildCheckpoint.Delete(request.StateFolder);
            if (checkpoint.Outcome is { } outcome)
            {
                new LastRun(completed.Id, outcome.Scan).Save(request.StateFolder);
                return result with { SourceShrank = outcome.SourceShrank, ParentFiles = outcome.ParentFiles, GoneFiles = outcome.GoneFiles, Warnings = outcome.Warnings, WarningCount = outcome.WarningCount };
            }
        }
        // Without the notes of that run the number of files has to do.
        if (completed.Parent.Length == 0 || await session.GetSnapshotAsync(completed.Parent, cancellationToken) is not { } parent) return result;
        var goneFiles = Math.Max(0, parent.Stats.Files - completed.Stats.Files);
        return result with { ParentFiles = parent.Stats.Files, GoneFiles = goneFiles, SourceShrank = HasShrunk(goneFiles, completed.Stats.Files, parent.Stats.Files) };
    }

    /// <summary>
    /// With few files a fifth of them says nothing, so there more than half has to be gone. And what is left has to be less than half: a folder whose few files get a
    /// new name every night loses all old ones in every run, and has not shrunk. Files that are there under another name with the same content do not count as gone.
    /// </summary>
    internal static bool HasShrunk(long goneFiles, long files, long parentFiles) =>
        goneFiles >= 20 && goneFiles * 5 >= parentFiles || goneFiles * 2 > parentFiles && files * 2 < parentFiles;
}
