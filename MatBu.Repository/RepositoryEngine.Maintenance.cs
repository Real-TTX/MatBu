using System.Buffers;
using System.Collections;
using System.Runtime.CompilerServices;

namespace MatBu.Services.Repository;

/// <summary>Deleting versions, freeing space, checking. Nothing is removed at once: it goes to "trash/" for three days, so a mistake can be undone.</summary>
public sealed partial class RepositoryEngine
{
    /// <summary>How long a pack nobody needs stays: a run that was interrupted finds its blocks again.</summary>
    private const int KeepUnusedDays = 14;
    private const int KeepTrashDays = 3;
    private const int CompactAfterDays = 7;
    private const long SmallPack = 8L * 1024 * 1024;
    private const int SmallPackGroup = 32;
    private const long CompactLimit = 10L * 1024 * 1024 * 1024;

    private async Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken)
    {
        // Checking alone changes nothing at the target.
        if (_options.ReadOnly && (request.Retention.Count > 0 || request.Cleanup || request.FreeNow)) throw new RepositoryException("Das Repository ist nur zum Lesen geöffnet.");
        var messages = new List<string>();
        var deleted = new List<string>();
        int removed = 0, rewritten = 0, checkedPacks = 0, damaged = 0;
        long freed = 0;

        await EnterAsync(cancellationToken);
        try
        {
            if (!_options.ReadOnly) await EnsureOwnerAsync(cancellationToken);
            if (request.CheckPart > 0 && _unreadablePacks.Count > 0)
            {
                _unreadablePacks.Clear();
                await ReconcileAsync(cancellationToken);
            }
            await ReconcileIfOldAsync(cancellationToken);
            if (!_options.ReadOnly && EnsureClock(messages))
            {
                if (request.Retention.Count > 0) deleted.AddRange(await ApplyRetentionAsync(request.Retention, cancellationToken));
                await ForgetUnusedOwnedAsync(cancellationToken);
                if (request.Cleanup || request.FreeNow) (removed, freed) = await CleanUpAsync(request.FreeNow, messages, cancellationToken);
            }
        }
        finally { _exclusive.Release(); }

        // Long parts do not hold the lock all the time: a backup that finishes meanwhile must not wait for hours.
        if ((request.Cleanup || request.FreeNow) && messages.Count == 0)
        {
            var (count, bytes) = await CompactAsync(request.FreeNow, messages, cancellationToken);
            rewritten = count;
            freed += bytes;
            if (messages.Count == 0) _index.SetMetaTime("last-cleanup", Now);
        }
        if (request.CheckPart > 0)
        {
            (checkedPacks, damaged) = await CheckPacksAsync(request.CheckPart, cancellationToken);
            await CheckSnapshotFilesAsync(cancellationToken);
        }
        // Also when nothing new was found: a restore may have met the damage before, or a later backup may have brought back what a damaged version was missing.
        await EnterAsync(cancellationToken);
        try { await RefreshSnapshotStatesAsync(cancellationToken); }
        finally { _exclusive.Release(); }

        return new MaintenanceResult
        {
            DeletedVersions = deleted.Count,
            DeletedVersionIds = deleted,
            RemovedPacks = removed,
            RewrittenPacks = rewritten,
            FreedBytes = freed,
            CheckedPacks = checkedPacks,
            DamagedPacks = damaged,
            DamagedVersions = [.. _index.Snapshots().Where(item => item.State != SnapshotState.Ok).Select(item => item.Info.Id)],
            Messages = messages
        };
    }

    /// <summary>With a clock that went backwards everything would look young, with one that is far ahead everything old.</summary>
    private bool EnsureClock(List<string> messages)
    {
        var last = _index.GetMetaTime("last-clock");
        if (last is { } known && (Now < known.AddDays(-1) || Now > known.AddDays(400)))
        {
            messages.Add($"Die Uhr dieses Computers ist gesprungen (zuletzt {known:dd.MM.yyyy HH:mm} UTC, jetzt {Now:dd.MM.yyyy HH:mm} UTC). Diesmal wurde nichts gelöscht.");
            _index.SetMetaTime("last-clock", Now);
            return false;
        }
        _index.SetMetaTime("last-clock", Now);
        return true;
    }

    // ---- Versions -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Per group (a job, a guest), never per run: a guest whose backups fail keeps its last good version however old it is. Damaged versions do not count
    /// as kept ones.
    /// </summary>
    private async Task<IReadOnlyList<string>> ApplyRetentionAsync(IReadOnlyDictionary<string, RetentionRule> rules, CancellationToken cancellationToken)
    {
        var deleted = new List<string>();
        foreach (var (group, rule) in rules)
        {
            if (rule.Hold || rule.Days <= 0) continue;
            var kept = 0;
            foreach (var item in _index.Snapshots(group))
            {
                var isKept = kept < Math.Max(1, rule.KeepAtLeast);
                if (item.State == SnapshotState.Ok) kept++;
                if (isKept || item.Info.Protected || Now - item.Info.CreatedUtc <= TimeSpan.FromDays(rule.Days) || IsInUse(item.Info.Id)) continue;
                await DeleteSnapshotAsync(item, cancellationToken);
                deleted.Add(item.Info.Id);
            }
        }
        return deleted;
    }

    private bool IsInUse(string snapshotId)
    {
        lock (_gate) return _sessions.Any(session => session.Request.SnapshotId == snapshotId || session.ParentId == snapshotId);
    }

    private async Task<int> DeleteByHandAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken)
    {
        if (_options.ReadOnly) throw new RepositoryException("Das Repository ist nur zum Lesen geöffnet.");
        await EnterAsync(cancellationToken);
        try
        {
            await EnsureOwnerAsync(cancellationToken);
            var count = 0;
            foreach (var item in _index.Snapshots().Where(item => snapshotIds.Contains(item.Info.Id)))
            {
                if (item.Info.Protected) throw new RepositoryException($"Die Version vom {item.Info.CreatedUtc:dd.MM.yyyy HH:mm} UTC ist geschützt. Bitte zuerst den Schutz aufheben.");
                if (IsInUse(item.Info.Id)) throw new RepositoryException($"Die Version vom {item.Info.CreatedUtc:dd.MM.yyyy HH:mm} UTC wird gerade benutzt (Wiederherstellung, Kopie oder laufende Sicherung).");
                await DeleteSnapshotAsync(item, cancellationToken);
                count++;
            }
            return count;
        }
        finally { _exclusive.Release(); }
    }

    private async Task DeleteSnapshotAsync(IndexedSnapshot item, CancellationToken cancellationToken)
    {
        await RetryAsync(() => _storage.MoveAsync("snapshots/" + item.FileName, TrashPath(item.FileName), cancellationToken), cancellationToken);
        _index.RemoveSnapshot(item.Info.Id, item.Info.Group, Now, remember: true);
        RememberDeleted(item.Info);
        _logger.LogInformation("Version {Snapshot} ({Group}) of repository {Repository} was deleted", item.Info.Id, item.Info.Group, Location);
    }

    // ---- Space --------------------------------------------------------------------------------------------------------------------

    /// <summary>Packs that were last relied on before this day may go, if no version needs them.</summary>
    private int UnusedSince(bool now)
    {
        if (now) return int.MaxValue;
        var day = Today - KeepUnusedDays;
        // A first backup over a slow line may take months and be interrupted: what it has sent since its start stays, as long as it runs and for 60 days after.
        HashSet<string> open;
        lock (_gate)
        {
            var backups = _sessions.Where(session => session.Request.Purpose == SessionPurpose.Backup).ToList();
            open = [.. backups.Select(session => session.Request.RunId)];
            // Also one that is not remembered (Proxmox), as long as it is open.
            foreach (var session in backups) day = Math.Min(day, session.OpenedDay - 1);
        }
        foreach (var item in _index.MetaValues("run/"))
        {
            var parts = item.Split('|');
            if (parts.Length == 3 && long.TryParse(parts[1], out var started) && long.TryParse(parts[2], out var last)
                && (open.Contains(parts[0]) || Now - DateTimeOffset.FromUnixTimeSeconds(last) < TimeSpan.FromDays(60)))
                day = Math.Min(day, RepositoryIndex.DayOf(DateTimeOffset.FromUnixTimeSeconds(started)) - 1);
        }
        return day;
    }

    private const string BackupIsRunning = "Es läuft gerade eine Sicherung in dieses Repository. Bitte danach erneut versuchen.";

    private bool HasOpenBackup() { lock (_gate) return _sessions.Any(session => session.Request.Purpose == SessionPurpose.Backup); }

    /// <summary>Under <c>_exclusive</c>.</summary>
    private async Task<(int Packs, long Bytes)> CleanUpAsync(bool now, List<string> messages, CancellationToken cancellationToken)
    {
        await RefreshSnapshotStatesAsync(cancellationToken);
        var snapshots = _index.Snapshots();
        if (snapshots.FirstOrDefault(item => item.Info.IsUnreadable) is { } unreadable)
        {
            messages.Add($"Das Inhaltsverzeichnis der Version „{unreadable.Info.Name}“ vom {unreadable.Info.CreatedUtc:dd.MM.yyyy HH:mm} UTC ist nicht lesbar. Solange sie da ist, wird kein Speicher freigegeben, denn MatBu weiß nicht, welche Blöcke sie braucht. „Unlesbare Versionen verwerfen“ löscht sie.");
            return (0, 0);
        }
        if (now && HasOpenBackup())
        {
            messages.Add(BackupIsRunning);
            return (0, 0);
        }

        // A damaged version keeps everything it can still be restored from: the packs it had, and what is left of them.
        var needed = new HashSet<int>();
        foreach (var item in snapshots) needed.UnionWith(item.Packs);
        var unusedSince = UnusedSince(now);
        // Blocks a damaged version lacks may lie in a damaged pack whose table cannot be read, so nobody knows that they belong together.
        var isDamaged = snapshots.Any(item => item.State != SnapshotState.Ok);
        var candidates = _index.Packs.Where(pack => !needed.Contains(pack.No) && pack.TouchedDay < unusedSince && !(isDamaged && pack.State == PackState.Damaged)).ToList();
        var count = 0;
        long bytes = 0;
        foreach (var group in candidates.Chunk(64))
        {
            cancellationToken.ThrowIfCancellationRequested();
            PackInfo[] unused;
            lock (_gate)
            {
                // Someone may have heard "present" since the list was made; from here on the answer is "missing".
                if (now && _sessions.Any(session => session.Request.Purpose == SessionPurpose.Backup)) break;
                unused = [.. group.Where(pack => IsUnused(pack, unusedSince))];
                BeginRemoving(unused);
                _index.RemovePacks([.. unused.Select(pack => pack.No)]);
            }
            await RemovePackFilesAsync(unused, now, cancellationToken);
            bytes += unused.Where(pack => pack.State != PackState.Missing).Sum(pack => pack.Size);
            count += unused.Length;
        }
        if (count > 0) _index.PruneChunks();
        bytes += await EmptyTrashAsync(now, cancellationToken) * (now ? 1 : 0);
        _space = default;
        return (count, bytes);
    }

    /// <summary>
    /// Under <c>_gate</c>. Asks the index again, because the list was made a while ago: a damaged pack that was written anew since then has a new entry under the
    /// same number.
    /// </summary>
    private bool IsUnused(PackInfo pack, int unusedSince) => !_storing.ContainsKey(pack.Id) && _index.FindPack(pack.No) is { } current && current.TouchedDay < unusedSince;

    /// <summary>Under <c>_gate</c>, together with taking the packs out of the index: whoever writes the same pack anew waits until the old file is gone.</summary>
    private void BeginRemoving(IEnumerable<PackInfo> packs)
    {
        foreach (var pack in packs) _removing[pack.Id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task RemovePackFilesAsync(IReadOnlyList<PackInfo> packs, bool now, CancellationToken cancellationToken)
    {
        var left = packs.Select(pack => pack.Id).ToHashSet();
        try
        {
            foreach (var pack in packs)
            {
                if (pack.State != PackState.Missing)
                    await RetryAsync(() => now ? _storage.DeleteFileAsync(pack.Path, cancellationToken) : _storage.MoveAsync(pack.Path, TrashPath($"{pack.Id}.pack"), cancellationToken), cancellationToken);
                EndRemoving(pack.Id);
                left.Remove(pack.Id);
            }
        }
        // Files that could not be removed are harmless: the next comparison with the target finds them again.
        finally { foreach (var id in left) EndRemoving(id); }
    }

    private void EndRemoving(ChunkId id)
    {
        lock (_gate)
            if (_removing.Remove(id, out var removing)) removing.SetResult();
    }

    private async Task<long> EmptyTrashAsync(bool now, CancellationToken cancellationToken)
    {
        long bytes = 0;
        var keepFrom = Now.UtcDateTime.AddDays(-KeepTrashDays).ToString("yyyyMMdd");
        foreach (var folder in await _storage.ListAsync("trash", cancellationToken))
        {
            if (!folder.IsFolder || folder.Name.Length != 8 || !now && string.CompareOrdinal(folder.Name, keepFrom) >= 0) continue;
            foreach (var file in await _storage.ListAsync("trash/" + folder.Name, cancellationToken))
            {
                if (file.IsFolder) continue;
                await _storage.DeleteFileAsync($"trash/{folder.Name}/{file.Name}", cancellationToken);
                bytes += Math.Max(0, file.Length);
            }
            await _storage.DeleteFolderAsync("trash/" + folder.Name, cancellationToken);
        }
        return bytes;
    }

    /// <summary>
    /// Once a week every version is walked through to find out which blocks are still needed. Packs of which less than half is needed, and many small ones,
    /// are written anew without the rest. The rule for "nobody relies on it" is the same as for whole packs; otherwise a block that a running backup has just
    /// been told is there would vanish.
    /// </summary>
    private async Task<(int Packs, long Bytes)> CompactAsync(bool now, List<string> messages, CancellationToken cancellationToken)
    {
        if (!now && _index.GetMetaTime("last-compact") is { } last && Now - last < TimeSpan.FromDays(CompactAfterDays)) return (0, 0);
        var count = 0;
        long freed = 0;
        await EnterAsync(cancellationToken);
        try
        {
            if (now && HasOpenBackup()) return (0, 0);
            await EnsureOwnerAsync(cancellationToken);
            var unusedSince = UnusedSince(now);
            var packs = _index.Packs.ToDictionary(pack => pack.No);
            var live = new Dictionary<int, (BitArray Slots, long Bytes)>();
            bool Seen(ChunkLocation location)
            {
                if (!live.TryGetValue(location.PackNo, out var pack)) pack = (new BitArray(packs.TryGetValue(location.PackNo, out var info) ? info.Count : location.Slot + 1), 0);
                if (location.Slot >= pack.Slots.Length) pack.Slots.Length = location.Slot + 1;
                var seen = pack.Slots[location.Slot];
                pack.Slots[location.Slot] = true;
                live[location.PackNo] = (pack.Slots, pack.Bytes + (seen ? 0 : location.StoredLength + PackFormat.RecordHeaderLength));
                return seen;
            }

            foreach (var item in _index.Snapshots())
            {
                // With a damaged version in between nobody knows what it needs; whole packs are kept for it, so nothing is rewritten now.
                if (item.State != SnapshotState.Ok || LoadSnapshot(item.Info.Id) is not { } snapshot) return (0, 0);
                try { await FindPacksAsync(snapshot, Seen, cancellationToken); }
                catch (RepositoryDamagedException)
                {
                    // Looked at again even if every pack it names is intact.
                    _index.SetSnapshotState(item.Info.Id, SnapshotState.Damaged);
                    await RefreshSnapshotStatesAsync(cancellationToken);
                    return (0, 0);
                }
            }

            var usable = packs.Values.Where(pack => pack.State == PackState.Ok && pack.TouchedDay < unusedSince).ToList();
            var sparse = usable.Where(pack => live.GetValueOrDefault(pack.No).Bytes < pack.Size / 2).ToList();
            foreach (var kind in new[] { ChunkKind.Data, ChunkKind.Metadata })
            {
                var small = usable.Where(pack => pack.Kind == kind && pack.Size < SmallPack).Except(sparse).ToList();
                if (small.Count >= SmallPackGroup) sparse.AddRange(small);
            }

            long copied = 0;
            var unit = new List<PackInfo>();
            long unitBytes = 0;
            var isInterrupted = false;
            // False: a backup has begun, and it may rely on any of these packs.
            async Task<bool> FinishAsync()
            {
                var bytes = now && HasOpenBackup() ? null : await RewriteAsync(unit, live, unusedSince, now, cancellationToken);
                isInterrupted = bytes is null;
                if (isInterrupted) return false;
                freed += bytes!.Value;
                count += unit.Count;
                return true;
            }
            foreach (var pack in sparse.OrderBy(pack => pack.Kind).ThenBy(pack => pack.WrittenUtc))
            {
                if (copied > CompactLimit) break;
                if (unit.Count > 0 && (unit[0].Kind != pack.Kind || unitBytes >= PackFormat.TargetLength))
                {
                    if (!await FinishAsync()) break;
                    unit = [];
                    unitBytes = 0;
                }
                unit.Add(pack);
                unitBytes += live.GetValueOrDefault(pack.No).Bytes;
                copied += live.GetValueOrDefault(pack.No).Bytes;
            }
            if (!isInterrupted && unit.Count > 0) await FinishAsync();
            if (now) await EmptyTrashAsync(now: true, cancellationToken);
            if (isInterrupted) messages.Add(BackupIsRunning);
            else _index.SetMetaTime("last-compact", Now);
        }
        catch (RepositoryFullException ex)
        {
            messages.Add(ex.Message);
        }
        catch (RepositoryDamagedException ex)
        {
            // The pack is marked now and will be left out; what was rewritten before it is done.
            _logger.LogError("Packs of repository {Repository} were not written anew: {Message}", Location, ex.Message);
            await RefreshSnapshotStatesAsync(cancellationToken);
        }
        finally { _exclusive.Release(); }
        if (count > 0) _index.PruneChunks();
        _space = default;
        return (count, Math.Max(0, freed));
    }

    /// <summary>
    /// Copies the needed blocks of some packs (each checked) to new ones, switches the index over in one step and only then removes the old files. Null when a
    /// backup has begun meanwhile although all of it was to go at once: then everything stays as it was.
    /// </summary>
    private async Task<long?> RewriteAsync(List<PackInfo> unit, Dictionary<int, (BitArray Slots, long Bytes)> live, int unusedSince, bool now, CancellationToken cancellationToken)
    {
        var written = new List<(ChunkId Id, ChunkKind Kind, long Size, IReadOnlyList<PackEntry> Entries)>();
        var builder = new PackBuilder(unit[0].Kind, _options.PackMemory);
        async Task CloseAsync()
        {
            if (builder.Count == 0) return;
            var content = builder.Finish();
            // The room that is kept free is there for this. Not in the daily run: what that removes lies in the trash for three days, so it gives nothing back at first.
            await StorePackAsync(content, cancellationToken, mayUseReserve: now);
            written.Add((content.Hash, builder.Kind, content.Length, builder.Entries));
            builder.Dispose();
            builder = new PackBuilder(unit[0].Kind, _options.PackMemory);
        }

        try
        {
            foreach (var pack in unit)
            {
                if (!live.TryGetValue(pack.No, out var needed)) continue;
                IReadOnlyList<PackEntry> entries;
                try { entries = (await ReadPackTableAsync(pack.Path, pack.Size, cancellationToken)).Entries; }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FileNotFoundException)
                {
                    await EnsurePresentAsync(cancellationToken);
                    MarkPack(pack, ex is FileNotFoundException ? PackState.Missing : PackState.Damaged);
                    throw new RepositoryDamagedException(ex.Message);
                }
                await foreach (var (entry, data) in ReadNeededAsync(pack, [.. entries.Where((_, slot) => slot < needed.Slots.Length && needed.Slots[slot])], cancellationToken))
                {
                    if (builder.Contains(entry.Id)) continue;
                    var chunk = new StoredChunk(entry.Id, pack.Kind, entry.Encoding, entry.RawLength, data);
                    try { ChunkCodec.Verify(chunk); }
                    catch (InvalidDataException ex)
                    {
                        MarkPack(pack, PackState.Damaged);
                        throw new RepositoryDamagedException(ex.Message, [entry.Id]);
                    }
                    builder.Add(chunk);
                    if (builder.IsFull) await CloseAsync();
                }
            }
            await CloseAsync();
        }
        finally { builder.Dispose(); }

        await EnsureOwnerAsync(cancellationToken);
        List<PackInfo> old, gone;
        bool isInterrupted;
        lock (_gate)
        {
            isInterrupted = now && HasOpenBackup();
            // A pack someone has relied on meanwhile keeps its place with all of its blocks; the copy of the needed ones does no harm.
            old = [.. unit.Where(pack => IsUnused(pack, unusedSince))];
            // The same blocks in the same order give the same file: then there is nothing to remove.
            gone = isInterrupted
                ? [.. written.Where(item => _index.FindPack(item.Id) is null && !_storing.ContainsKey(item.Id)).Select(item => new PackInfo { No = 0, Id = item.Id, Kind = item.Kind, Size = item.Size, Count = item.Entries.Count })]
                : [.. old.Where(pack => written.All(item => item.Id != pack.Id))];
            BeginRemoving(gone);
            if (!isInterrupted) _index.ReplacePacks(written, [.. old.Select(pack => pack.No)], Now);
        }
        await RemovePackFilesAsync(gone, now, cancellationToken);
        _space = default;
        if (isInterrupted) return null;
        return old.Sum(pack => pack.Size) - written.Sum(pack => pack.Size);
    }

    /// <summary>
    /// The blocks of a pack in their order, each in memory of its own. Neighbours come with one read. An encrypted pack can only be read by the segment, so there also blocks
    /// with less than a segment between them count as neighbours: one by one, every small block would cost a whole segment again.
    /// </summary>
    private async IAsyncEnumerable<(PackEntry Entry, ReadOnlyMemory<byte> Data)> ReadNeededAsync(PackInfo pack, IReadOnlyList<PackEntry> wanted, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int limit = 4 * 1024 * 1024;
        var gap = IsEncrypted ? EncryptedFile.SegmentLength : 0;
        var isOneByOne = false;
        for (var start = 0; start < wanted.Count;)
        {
            var (end, from, to) = (start, wanted[start].Offset, End(wanted[start]));
            while (!isOneByOne && end + 1 < wanted.Count && wanted[end + 1].Offset - to <= gap && End(wanted[end + 1]) - from <= limit) to = End(wanted[++end]);
            var buffer = ArrayPool<byte>.Shared.Rent((int)(to - from));
            try
            {
                var piece = buffer.AsMemory(0, (int)(to - from));
                if (end == start) await ReadPackAsync(pack, from, piece, wanted[start].Id, cancellationToken);
                else
                {
                    try { await ReadTargetFileAsync(async () => { await _storage.ReadRangeAsync(pack.Path, from, piece, cancellationToken); return true; }, isKnownAsDamaged: false, cancellationToken); }
                    catch (Exception ex) when (ex is FileNotFoundException or EndOfStreamException or InvalidDataException)
                    {
                        // Which of them it is, and whether it is one of them at all and not something between them.
                        isOneByOne = true;
                        continue;
                    }
                }
                for (; start <= end; start++)
                    yield return (wanted[start], piece.Slice((int)(wanted[start].Offset - from) + PackFormat.RecordHeaderLength, wanted[start].StoredLength).ToArray());
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        static long End(PackEntry entry) => entry.Offset + PackFormat.RecordHeaderLength + entry.StoredLength;
    }

    // ---- Checking -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads packs again and compares them with their name. Every pack was already read back when it was written, but that answer may have come from the memory
    /// of the NAS: new packs are therefore checked a second time after half a day, the others in turn. Damaged ones are always read again: it may have been the way
    /// to them, or the memory of the NAS.
    /// </summary>
    private async Task<(int Checked, int Damaged)> CheckPacksAsync(int part, CancellationToken cancellationToken)
    {
        var packs = _index.Packs.Where(pack => pack.State == PackState.Ok).ToList();
        var fresh = packs.Where(pack => pack.Checks == 0 && (part == 1 || Now - pack.WrittenUtc > TimeSpan.FromHours(12))).ToList();
        var others = packs.Where(pack => pack.Checks > 0).OrderBy(pack => pack.CheckedUtc).Take(part == 1 ? int.MaxValue : (packs.Count + part - 1) / part).ToList();
        int count = 0, damaged = 0;
        foreach (var pack in _index.Packs.Where(pack => pack.State == PackState.Damaged).ToList().Concat(fresh).Concat(others))
        {
            cancellationToken.ThrowIfCancellationRequested();
            (long Length, ChunkId Hash)? actual;
            var wasDamaged = pack.State == PackState.Damaged;
            try { actual = await ReadTargetFileAsync(() => _storage.HashAsync(pack.Path, cancellationToken), wasDamaged, cancellationToken); }
            catch (InvalidDataException) { actual = (-1, default); }
            // Cleaned up while this was running.
            if (_index.FindPack(pack.No) is null) continue;
            if (actual is null) await EnsurePresentAsync(cancellationToken);
            count++;
            if (actual is { } found && found.Hash == pack.Id && found.Length == pack.Size)
            {
                _index.SetPackChecked(pack.No, Now);
                if (!wasDamaged) continue;
                // While it was damaged only a part of its blocks may have been read in.
                var (kind, entries) = await ReadPackTableAsync(pack.Path, pack.Size, cancellationToken);
                lock (_gate) _index.AddPack(pack.Id, kind, pack.Size, entries, Now);
                continue;
            }
            if (wasDamaged && actual is not null) continue;
            damaged++;
            MarkPack(pack, actual is null ? PackState.Missing : PackState.Damaged);
        }
        _index.SetMetaTime("last-check", Now);
        return (count, damaged);
    }

    /// <summary>
    /// A version is worth nothing without its file, and the comparison with the target only looks at the length. As long as the index is there it can write a
    /// damaged one again; once the server is lost it cannot.
    /// </summary>
    private async Task CheckSnapshotFilesAsync(CancellationToken cancellationToken)
    {
        if (_options.ReadOnly) return;
        foreach (var item in _index.Snapshots())
        {
            // Null when nobody could ever read it.
            if (CopyOf(item.Info.Id) is not { } copy) continue;
            try { if (await ReadTargetFileAsync(() => _storage.HashAsync("snapshots/" + item.FileName, cancellationToken), isKnownAsDamaged: false, cancellationToken) is { } found && found.Hash == ChunkId.Of(copy)) continue; }
            catch (InvalidDataException) { }
            await EnterAsync(cancellationToken);
            try
            {
                // Deleted meanwhile.
                if (_index.SnapshotFile(item.Info.Id) is null) continue;
                await EnsureOwnerAsync(cancellationToken);
                await RestoreSnapshotFileAsync(item, cancellationToken);
            }
            finally { _exclusive.Release(); }
        }
    }

    private async Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var packs = _index.Packs;
        var snapshots = _index.Snapshots();
        StorageSpace? space = null;
        try { space = await _storage.GetSpaceAsync(cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogDebug(ex, "No free space for {Repository}", Location); }
        return new RepositoryStatus
        {
            Id = RepositoryId,
            Name = _description.Name,
            OwnerName = _owner?.InstanceName ?? "",
            PackCount = packs.Count,
            ChunkCount = packs.Sum(pack => (long)pack.Count),
            StoredBytes = packs.Where(pack => pack.State != PackState.Missing).Sum(pack => pack.Size),
            VersionBytes = snapshots.Sum(item => item.Info.Stats.Bytes),
            SnapshotCount = snapshots.Count,
            DamagedPacks = packs.Count(pack => pack.State != PackState.Ok),
            DamagedSnapshots = snapshots.Count(item => item.State != SnapshotState.Ok),
            UncheckedPacks = packs.Count(pack => pack.Checks == 0),
            FreeBytes = space?.FreeBytes,
            TotalBytes = space?.TotalBytes,
            LastCleanupUtc = _index.GetMetaTime("last-cleanup"),
            LastCheckUtc = _index.GetMetaTime("last-check"),
            LastReconcileUtc = _index.GetMetaTime("last-reconcile"),
            OpenSessions = SessionCount,
            OwnerBytes = _index.OwnerBytes()
        };
    }
}
