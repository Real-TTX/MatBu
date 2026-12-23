using System.Collections;

namespace MatBu.Services.Repository;

/// <summary>
/// People who back up their own computer (desktop client) share one repository without learning anything about each other: a session with an owner hears that a block
/// is missing unless it has sent that block itself, reads nothing else, and is told the size of everything as if it were alone.
/// </summary>
public sealed partial class RepositoryEngine
{
    /// <summary>"owner-run/&lt;group&gt;" = whose run <see cref="RememberRun"/> remembers there.</summary>
    private const string OwnerOfRun = "owner-run/";
    /// <summary>"owner-stale/&lt;owner&gt;": versions of this owner were deleted, and nobody has looked yet which of their blocks are still needed.</summary>
    private const string StaleOwner = "owner-stale/";

    /// <summary>Null when the session has no owner and everything counts.</summary>
    private bool[]? FindOwned(Session session, IReadOnlyList<ChunkId> ids) =>
        session.Request.Owner.Length == 0 ? null : _index.FindOwned(session.Request.Owner, ids, Today);

    private void RequireOwned(Session session, IReadOnlyList<ChunkId> ids)
    {
        // The same words whether somebody else has the block or nobody.
        if (session.Request.Owner.Length > 0 && _index.FindOwned(session.Request.Owner, ids, day: null).Contains(false))
            throw new RepositoryException("Dieser Block gehört nicht zu diesen Sicherungen.");
    }

    /// <summary>Answers how much is new for the owner, not for the repository: the difference would say that somebody else has the same file.</summary>
    private async Task<long> PutOwnedAsync(Session session, IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken)
    {
        var (owner, limit) = (session.Request.Owner, session.Request.OwnerLimit);
        foreach (var chunk in chunks) ChunkCodec.Verify(chunk);
        var today = Today;
        var owned = _index.FindOwned(owner, [.. chunks.Select(chunk => chunk.Id)], today);
        var used = _index.OwnerBytes(owner);
        var mine = new Dictionary<ChunkId, int>();
        long added = 0;
        try
        {
            for (var index = 0; index < chunks.Count; index++)
            {
                var chunk = chunks[index];
                var isNew = !owned[index] && !mine.ContainsKey(chunk.Id);
                if (isNew && limit > 0 && used + chunk.Data.Length > limit) throw new RepositoryLimitException($"Der Platz ist voll: {ByteSize(used)} von {ByteSize(limit)} sind belegt.");
                await WaitForRoomAsync(cancellationToken);
                bool isStored;
                lock (_gate)
                {
                    session.ThrowIfUnusable();
                    session.RememberRun();
                    isStored = Store(session, chunk, today);
                }
                if (isNew)
                {
                    mine.Add(chunk.Id, chunk.Data.Length);
                    used += chunk.Data.Length;
                }
                if (isNew || isStored) added += chunk.Data.Length;
            }
        }
        finally { _index.AddOwned(owner, [.. mine.Select(item => (item.Key, item.Value))], today); }
        return added;
    }

    private void RememberDeleted(SnapshotInfo version)
    {
        if (version.Owner.Length > 0) _index.SetMeta(StaleOwner + version.Owner, "1");
    }

    /// <summary>Under <c>_exclusive</c>, after versions were deleted: gives their owners the room back that no other version of theirs needs.</summary>
    private async Task ForgetUnusedOwnedAsync(CancellationToken cancellationToken)
    {
        foreach (var (owner, value) in _index.Metas(StaleOwner))
        {
            if (value.Length == 0) continue;
            var needed = new Dictionary<int, BitArray>();
            bool Seen(ChunkLocation location)
            {
                if (!needed.TryGetValue(location.PackNo, out var slots)) needed.Add(location.PackNo, slots = new BitArray(Math.Max(location.Slot + 1, _index.FindPack(location.PackNo)?.Count ?? 0)));
                if (location.Slot >= slots.Length) slots.Length = location.Slot + 1;
                var seen = slots[location.Slot];
                slots[location.Slot] = true;
                return seen;
            }

            // Nobody knows what a damaged version needs: everything stays with its owner until it is whole again or gone.
            var isKnown = true;
            foreach (var item in _index.Snapshots().Where(item => item.Info.Owner == owner))
            {
                try
                {
                    if (item.State == SnapshotState.Ok && LoadSnapshot(item.Info.Id) is { } snapshot) await FindPacksAsync(snapshot, Seen, cancellationToken);
                    else isKnown = false;
                }
                catch (RepositoryDamagedException) { isKnown = false; }
                if (!isKnown) break;
            }
            if (isKnown && _index.ForgetOwned(owner, ReliesSince(owner), (pack, slot) => needed.TryGetValue(pack, out var slots) && slot < slots.Length && slots[slot]))
                _index.SetMeta(StaleOwner + owner, "");
        }
    }

    /// <summary>The first day from which on a run of this owner that is not finished may have heard "is there". Never later than today: one may begin right now.</summary>
    private int ReliesSince(string owner)
    {
        var day = Today;
        lock (_gate)
            foreach (var session in _sessions.Where(session => session.Request.Purpose == SessionPurpose.Backup && session.Request.Owner == owner)) day = Math.Min(day, session.OpenedDay);
        foreach (var (group, value) in _index.Metas(OwnerOfRun))
            if (value == owner && _index.GetMeta("run/" + group)?.Split('|') is { Length: 3 } parts && long.TryParse(parts[1], out var started) && long.TryParse(parts[2], out var last)
                && Now - DateTimeOffset.FromUnixTimeSeconds(last) < TimeSpan.FromDays(60))
                day = Math.Min(day, RepositoryIndex.DayOf(DateTimeOffset.FromUnixTimeSeconds(started)));
        return day;
    }
}
