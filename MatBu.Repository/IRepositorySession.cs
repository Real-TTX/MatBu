namespace MatBu.Services.Repository;

public enum SessionPurpose
{
    /// <summary>Writes one version of a group; only one at a time per group.</summary>
    Backup,
    /// <summary>Reads (restore, explorer, copy). The version named in the request stays while the session lives.</summary>
    Read,
    /// <summary>Lists, deletes, cleans up and checks.</summary>
    Manage
}

public sealed record SessionRequest
{
    public SessionPurpose Purpose { get; init; }
    /// <summary>Backup: the group the new version belongs to.</summary>
    public string Group { get; init; } = "";
    /// <summary>Backup: the run; a second session of the same run finds the version the first one may already have completed.</summary>
    public string RunId { get; init; } = "";
    /// <summary>Read: the version that must not be deleted meanwhile.</summary>
    public string SnapshotId { get; init; } = "";
    /// <summary>Backup: do not look at the target while opening (a Proxmox guest stands still during that time); the last look is good enough and the commit looks again.</summary>
    public bool Quick { get; init; }
    /// <summary>Backup: brings versions of another repository with their id and time. Without this the repository gives both itself, whatever it is told.</summary>
    public bool IsCopy { get; init; }
    /// <summary>
    /// Whose computer this is (desktop client). Such a session sees, reads and is told only what belongs to this owner; for every other block it hears "missing", whether
    /// somebody else has it or not. Only the server sets it, never the computer. Empty for MatBu itself and its Secondaries.
    /// </summary>
    public string Owner { get; init; } = "";
    /// <summary>With an <see cref="Owner"/>: how many bytes all their versions may occupy; 0 = no limit.</summary>
    public long OwnerLimit { get; init; }
}

public sealed record SessionInfo
{
    public string RepositoryId { get; init; } = "";
    /// <summary>The newest version of the group.</summary>
    public SnapshotDocument? Parent { get; init; }
    /// <summary>Every block of <see cref="Parent"/> is there: its entries may be taken over without asking for each block.</summary>
    public bool ParentIntact { get; init; }
    /// <summary>The version this very run completed before its answer got lost.</summary>
    public SnapshotDocument? Completed { get; init; }
    /// <summary>With an owner: what their blocks occupy, as if nobody else had any of them, and the limit (0 = none).</summary>
    public long OwnerBytes { get; init; }
    public long OwnerLimit { get; init; }
}

/// <summary>
/// One interface for every way to a repository: in this process (<see cref="RepositoryEngine"/>), at the Primary, or behind a Secondary that only makes
/// outgoing connections. Every operation may be repeated with the same input, so a lost answer never matters. Blocks are checked on both sides:
/// the repository checks what it gets, the reader checks what comes back.
/// </summary>
public interface IRepositorySession : IAsyncDisposable
{
    SessionInfo Info { get; }

    /// <summary>Every operation costs a round trip over a line, so it pays to have several on their way.</summary>
    bool IsRemote => false;

    /// <summary>So many bytes at once make a put that does not take too long over this line.</summary>
    int PreferredPutLength => int.MaxValue;

    /// <summary>For each block whether the repository lacks it. The others are kept from cleanup from now on.</summary>
    Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Hands blocks over; they are safe only after <see cref="FlushAsync"/> or <see cref="CommitAsync"/>. Returns the stored bytes that were new. Their memory belongs to the caller
    /// again as soon as the call has ended.
    /// </summary>
    Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken);

    /// <summary>Everything handed over so far is written, read back and has its name at the target.</summary>
    Task FlushAsync(CancellationToken cancellationToken);

    /// <summary>Flushes, checks that every block the version names is there, and writes the version. The answer carries the final date.</summary>
    Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken);

    /// <summary>Blocks in their stored form, unchecked, in the order asked. May answer with fewer than asked for (at least one) to keep answers small.</summary>
    Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken);

    /// <summary>Newest first; <paramref name="group"/> null = all groups.</summary>
    Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken);

    /// <summary>The versions that were deleted here on purpose; a copy job must not bring them back.</summary>
    Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken);

    Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken);

    /// <summary>Deletes versions by hand, also the newest and damaged ones. The space becomes free at the next cleanup.</summary>
    Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken);

    /// <summary>Note and protection of a version (null = unchanged). A protected one is never deleted by retention.</summary>
    Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken);

    Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken);

    Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken);

    /// <summary>Keeps the session alive while the source is only being read.</summary>
    Task KeepAliveAsync(CancellationToken cancellationToken);
}
