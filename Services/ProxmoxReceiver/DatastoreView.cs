using System.Collections.Concurrent;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>A disk, an archive or a small file of a version, as the lists of Proxmox name it.</summary>
internal sealed record ReceivedFile(string Name, long Size);

/// <summary>
/// What a Proxmox host asks about a datastore outside of a backup: versions, notes, protection, free space. It waits seven seconds for such an answer, and a
/// target may be asleep: everything comes from the index of the repository, through one session that stays open for a while.
/// </summary>
internal sealed class DatastoreView(ReceiverContext context, string datastore) : IAsyncDisposable
{
    private static readonly TimeSpan KeepOpen = TimeSpan.FromMinutes(5);
    /// <summary>Every Proxmox host asks for the space every ten seconds; the disks of the target must not run all day because of that.</summary>
    private static readonly TimeSpan SpaceAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SpacePatience = TimeSpan.FromSeconds(5);

    private sealed class Opened(IRepositorySession session)
    {
        public IRepositorySession Session => session;
        public int Users { get; set; }
        public bool IsDropped { get; set; }
        public long LastUse { get; set; }
    }

    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<ReceivedFile>> _files = [];
    private Opened? _opened;
    private RepositoryStatus? _status;
    private long _statusTime;
    private Task? _refresh;

    private string Prefix => $"pve/{datastore}/";

    // ---- Session ------------------------------------------------------------------------------------------------------------------

    /// <summary>A session that was kept may have been lost meanwhile (the repository was closed and opened again); then the same is done once more with a new one.</summary>
    private async Task<T> UseAsync<T>(Func<IRepositorySession, Task<T>> action, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (opened, isNew) = await OpenAsync(cancellationToken);
            var isLost = false;
            try { return await action(opened.Session); }
            catch (Exception ex) when (attempt == 1 && !isNew && !cancellationToken.IsCancellationRequested)
            {
                context.Logger.LogDebug(ex, "The kept session of datastore {Datastore} is replaced", datastore);
                isLost = true;
            }
            finally { await CloseAsync(opened, isLost); }
        }
    }

    private async Task<(Opened Opened, bool IsNew)> OpenAsync(CancellationToken cancellationToken)
    {
        await _opening.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
                if (_opened is { IsDropped: false } known)
                {
                    known.Users++;
                    return (known, false);
                }
            var session = await context.Backend.OpenSessionAsync(datastore, new SessionRequest { Purpose = SessionPurpose.Manage, Quick = true }, cancellationToken);
            lock (_gate) _opened = new Opened(session) { Users = 1 };
            return (_opened, true);
        }
        finally { _opening.Release(); }
    }

    private async Task CloseAsync(Opened opened, bool isLost)
    {
        bool isUnused;
        lock (_gate)
        {
            opened.Users--;
            opened.LastUse = context.Options.Clock.GetTimestamp();
            opened.IsDropped |= isLost;
            if (opened.IsDropped && ReferenceEquals(_opened, opened)) _opened = null;
            isUnused = opened is { Users: 0, IsDropped: true };
        }
        if (isUnused) await DisposeSessionAsync(opened);
    }

    /// <summary>Called from time to time: lets go of a session nobody has used for a while.</summary>
    public async Task CloseIdleAsync(bool now = false)
    {
        Opened? idle = null;
        lock (_gate)
        {
            if (_opened is { } opened && (now || opened.Users == 0 && context.Options.Clock.GetElapsedTime(opened.LastUse) > KeepOpen))
            {
                opened.IsDropped = true;
                _opened = null;
                if (opened.Users == 0) idle = opened;
            }
        }
        if (idle is not null) await DisposeSessionAsync(idle);
    }

    private async Task DisposeSessionAsync(Opened opened)
    {
        try { await opened.Session.DisposeAsync(); }
        catch (Exception ex) { context.Logger.LogDebug(ex, "The session of datastore {Datastore} could not be closed", datastore); }
    }

    // ---- Versions -----------------------------------------------------------------------------------------------------------------

    /// <summary>Newest first; type and id null = all guests of this datastore.</summary>
    public Task<IReadOnlyList<SnapshotInfo>> ListAsync(string? type, string? id, CancellationToken cancellationToken) => UseAsync<IReadOnlyList<SnapshotInfo>>(async session =>
    {
        var isOne = type is not null && id is not null;
        var versions = await session.ListSnapshotsAsync(isOne ? BackupTarget.GroupOf(datastore, type!, id!) : null, cancellationToken);
        if (isOne) return versions;
        var start = type is null ? Prefix : $"{Prefix}{type}/";
        return [.. versions.Where(version => version.Group.StartsWith(start, StringComparison.Ordinal) && (id is null || version.Group.EndsWith("/" + id, StringComparison.Ordinal)))];
    }, cancellationToken);

    /// <summary>"vm/100" out of the name of the group.</summary>
    public (string Type, string Id) GuestOf(SnapshotInfo version)
    {
        var guest = version.Group[Prefix.Length..];
        var slash = guest.IndexOf('/');
        return slash < 0 ? ("host", guest) : (guest[..slash], guest[(slash + 1)..]);
    }

    public async Task<SnapshotInfo> FindAsync(string type, string id, long time, CancellationToken cancellationToken) =>
        (await ListAsync(type, id, cancellationToken)).FirstOrDefault(version => version.BackupTime == time)
        ?? throw new ReceiverException($"Die Version von {type}/{id} vom {DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(time, 0, 253402300799)):dd.MM.yyyy HH:mm:ss} UTC gibt es in MatBu nicht (mehr).");

    /// <summary>What a version consists of never changes, so it is asked for only once.</summary>
    public async Task<IReadOnlyList<ReceivedFile>> FilesAsync(SnapshotInfo version, CancellationToken cancellationToken)
    {
        if (_files.TryGetValue(version.Id, out var known)) return known;
        SnapshotDocument? snapshot;
        try { snapshot = await UseAsync(session => session.GetSnapshotAsync(version.Id, cancellationToken), cancellationToken); }
        catch (RepositoryDamagedException) { return []; }
        IReadOnlyList<ReceivedFile> files = [.. (snapshot?.Proxmox?.Archives ?? []).Select(archive => new ReceivedFile(archive.Name, archive.Size))];
        if (snapshot is not null) _files[version.Id] = files;
        return files;
    }

    /// <summary>Forgets the files of versions that are gone; <paramref name="all"/> are the versions of the whole datastore.</summary>
    public void Trim(IReadOnlyList<SnapshotInfo> all)
    {
        if (_files.Count <= all.Count) return;
        var ids = all.Select(version => version.Id).ToHashSet();
        foreach (var id in _files.Keys) if (!ids.Contains(id)) _files.TryRemove(id, out _);
    }

    public Task MarkAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken) => UseAsync(async session =>
    {
        await session.MarkSnapshotAsync(snapshotId, notes, isProtected, cancellationToken);
        return true;
    }, cancellationToken);

    /// <summary>
    /// Small files of a new version are read once right away: the next backup asks for them while its guest stands still, and then they must lie on this
    /// computer.
    /// </summary>
    public async Task WarmUpAsync(SnapshotInfo version, CancellationToken cancellationToken)
    {
        try
        {
            await UseAsync(async session =>
            {
                if (await session.GetSnapshotAsync(version.Id, cancellationToken) is not { Proxmox: { } guest }) return true;
                _files[version.Id] = [.. guest.Archives.Select(archive => new ReceivedFile(archive.Name, archive.Size))];
                var parts = guest.Archives.Where(archive => archive.Form == ProxmoxIndex.Blob && ProxmoxBackupSession.IsSmallBlob(archive.Size)).SelectMany(archive => archive.Parts).ToList();
                await foreach (var _ in new RepositoryReader(session, context.Cache).ReadAsync(parts, isMetadata: true, cancellationToken)) { }
                return true;
            }, cancellationToken);
        }
        catch (Exception ex) { context.Logger.LogDebug(ex, "The small files of version {Snapshot} could not be read ahead", version.Id); }
    }

    // ---- Space --------------------------------------------------------------------------------------------------------------------

    /// <summary>The last known state; it is refreshed in the background, so only the very first call has to wait for the target.</summary>
    public async Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        Task refresh;
        lock (_gate)
        {
            if (_status is null || context.Options.Clock.GetElapsedTime(_statusTime) > SpaceAge)
                if (_refresh is null or { IsCompleted: true }) _refresh = Task.Run(RefreshStatusAsync, CancellationToken.None);
            if (_status is { } known) return known;
            refresh = _refresh!;
        }
        try { await refresh.WaitAsync(SpacePatience, cancellationToken); }
        catch (TimeoutException) { throw new ReceiverException("Das Ziel antwortet gerade nicht.", status: StatusCodes.Status503ServiceUnavailable); }
        lock (_gate) return _status!;
    }

    private async Task RefreshStatusAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        RepositoryStatus status;
        try { status = await UseAsync(session => session.GetStatusAsync(timeout.Token), timeout.Token); }
        catch (Exception ex)
        {
            context.Logger.LogWarning("The state of datastore {Datastore} is unknown: {Message}", datastore, ex.Message);
            throw;
        }
        lock (_gate)
        {
            // A target that does not say how much room it has at the moment has not become smaller.
            if (status.TotalBytes is null && _status is { TotalBytes: not null } last) status = status with { TotalBytes = last.TotalBytes, FreeBytes = last.FreeBytes };
            _status = status;
            _statusTime = context.Options.Clock.GetTimestamp();
        }
    }

    public async ValueTask DisposeAsync() => await CloseIdleAsync(now: true);
}
