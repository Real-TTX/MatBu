using System.Text.RegularExpressions;

namespace MatBu.Services.Repository;

/// <summary>Compares what the index remembers with what lies at the target. The target is right; the index is corrected.</summary>
public sealed partial class RepositoryEngine
{
    [GeneratedRegex("^[0-9a-f]{64}\\.pack$")] private static partial Regex PackName();
    [GeneratedRegex("^[0-9]{8}T[0-9]{6}Z-([0-9a-f]{32})\\.json$")] private static partial Regex SnapshotName();
    [GeneratedRegex("^[0-9a-f]{32}$")] private static partial Regex SnapshotId();

    /// <summary>Set until the index was compared with what another MatBu has left at the target.</summary>
    private const string TakenOver = "taken-over";

    /// <summary>
    /// How often the connection to the target was lost. A share the system has mounted does not say so; there an error that went away by itself is all that can be
    /// seen of a NAS that restarted, and what it had confirmed before may be gone with its memory.
    /// </summary>
    private long Losses => _storage.ConnectionLosses + Interlocked.Read(ref _survivedErrors);

    /// <summary>Under <c>_exclusive</c>.</summary>
    private Task ReconcileIfOldAsync(CancellationToken cancellationToken) =>
        Now - _lastReconcile < ReconcileInterval && Losses == _reconciledAtLoss ? Task.CompletedTask : ReconcileAsync(cancellationToken);

    /// <summary>
    /// Lists every folder of the repository (name and size are enough) and corrects the index: unknown packs are read in, vanished ones are fetched back
    /// from the trash or marked, unknown versions are read in, vanished version files are written again from the copy in the index. When another MatBu has
    /// taken the repository over, nothing is changed at the target: what is missing there was deleted on purpose. The same holds when this one takes it back.
    /// </summary>
    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var losses = Losses;
        var started = Now;
        if (await DescribeAsync(_storage, cancellationToken) is not { } description)
            throw new RepositoryNotFoundException($"Das Repository in '{Location}' ist nicht da. Ist die Freigabe eingehängt?");
        if (description.Id != _description.Id || description.Encryption != _description.Encryption) throw new RepositoryException($"In '{Location}' liegt jetzt ein anderes Repository.");
        var mayWrite = !_options.ReadOnly && (await FindOwnerAsync(cancellationToken))?.StartId == _startId;

        var folders = await _storage.ListAsync("packs", cancellationToken);
        var present = new Dictionary<ChunkId, long>();
        var presentGate = new Lock();
        await Parallel.ForEachAsync(folders.Where(folder => folder.IsFolder && folder.Name.Length == 2), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (folder, token) =>
        {
            foreach (var file in await _storage.ListAsync("packs/" + folder.Name, token))
                if (!file.IsFolder && PackName().IsMatch(file.Name) && file.Name.StartsWith(folder.Name, StringComparison.Ordinal))
                    lock (presentGate) present[ChunkId.Parse(file.Name[..64])] = file.Length;
        });

        var changed = false;
        foreach (var pack in _index.Packs)
        {
            // Written while the folders were being listed.
            if (pack.WrittenUtc >= started.AddSeconds(-1) && !present.ContainsKey(pack.Id)) continue;
            if (!present.TryGetValue(pack.Id, out var length))
            {
                if (pack.State == PackState.Missing) continue;
                changed = true;
                if (mayWrite && await FetchFromTrashAsync(pack, cancellationToken)) continue;
                MarkPack(pack, PackState.Missing);
            }
            else if (length != pack.Size)
            {
                if (pack.State == PackState.Damaged) continue;
                changed = true;
                MarkPack(pack, PackState.Damaged);
            }
            else if (pack.State == PackState.Missing)
            {
                changed = true;
                lock (_gate) _index.SetPackState(pack.No, PackState.Ok);
            }
        }

        var unknown = present.Where(pack => _index.FindPack(pack.Key) is null && !_unreadablePacks.Contains(pack.Key)).ToList();
        changed |= unknown.Count > 0;
        if (unknown.Count > 0) _index.IsReadingIn = true;
        try { foreach (var (id, length) in unknown) await ReadInPackAsync(id, length, mayWrite, cancellationToken); }
        finally { if (unknown.Count > 0) _index.IsReadingIn = false; }

        changed |= await ReconcileSnapshotsAsync(mayWrite, cancellationToken);
        if (changed) await RefreshSnapshotStatesAsync(cancellationToken);
        _lastReconcile = started;
        _reconciledAtLoss = losses;
        _index.SetMetaTime("last-reconcile", started);
    }

    private async Task ReadInPackAsync(ChunkId id, long length, bool mayWrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var (kind, entries) = await ReadPackTableAsync(PackInfo.PathOf(id), length, cancellationToken);
            lock (_gate) _index.AddPack(id, kind, length, entries, Now);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FileNotFoundException)
        {
            _logger.LogWarning("Pack {Pack} of repository {Repository} cannot be read in: {Message}", id, Location, ex.Message);
            // A pack gets its name only when it is complete, so versions may rely on it: whatever is left of it is kept for them.
            if (await ScanPackAsync(PackInfo.PathOf(id), length, cancellationToken) is { Entries.Count: > 0 } rest)
            {
                lock (_gate) _index.SetPackState(_index.AddPack(id, rest.Kind, length, rest.Entries, Now).No, PackState.Damaged);
                return;
            }
            // The same with one that cannot be decrypted: somebody has changed it, or it was encrypted with a key this repository knows nothing of, and nobody knows what it held.
            if (IsEncrypted && ex is not FileNotFoundException || ex is InvalidDataException { InnerException: not null } || await EncryptedFile.IsOneAsync(_storage, PackInfo.PathOf(id), cancellationToken)) _unreadablePacks.Add(id);
            else if (mayWrite) await _storage.MoveAsync(PackInfo.PathOf(id), TrashPath($"{id}.damaged"), cancellationToken);
        }
    }

    private async Task<(ChunkKind Kind, IReadOnlyList<PackEntry> Entries)> ReadPackTableAsync(string path, long length, CancellationToken cancellationToken)
    {
        if (length < PackFormat.HeaderLength + PackFormat.TrailerLength) throw new InvalidDataException("Die Blockdatei ist zu kurz.");
        var header = new byte[PackFormat.HeaderLength];
        await ReadAsync(0, header);
        var trailer = new byte[PackFormat.TrailerLength];
        await ReadAsync(length - trailer.Length, trailer);
        var (tableOffset, tableLength, _) = PackFormat.ReadTrailer(trailer, length);
        var table = new byte[tableLength];
        await ReadAsync(tableOffset, table);
        return (PackFormat.ReadHeader(header), PackFormat.ReadTable(table, trailer));

        Task ReadAsync(long offset, byte[] buffer) => ReadTargetFileAsync(async () => { await _storage.ReadRangeAsync(path, offset, buffer, cancellationToken); return true; }, isKnownAsDamaged: false, cancellationToken);
    }

    /// <summary>For a pack whose table is gone: every block carries its own head, so all of them up to the damage are found from the front.</summary>
    private async Task<(ChunkKind Kind, IReadOnlyList<PackEntry> Entries)> ScanPackAsync(string path, long length, CancellationToken cancellationToken)
    {
        var entries = new List<PackEntry>();
        var kind = ChunkKind.Data;
        try
        {
            kind = PackFormat.ReadHeader(await ReadAsync(0, PackFormat.HeaderLength));
            for (long offset = PackFormat.HeaderLength; offset + PackFormat.RecordHeaderLength <= length && entries.Count < PackFormat.MaximumRecords;)
            {
                var head = PackFormat.ReadRecordHeader(await ReadAsync(offset, PackFormat.RecordHeaderLength));
                if (offset + PackFormat.RecordHeaderLength + head.StoredLength > length) break;
                entries.Add(new PackEntry(head.Id, offset, head.RawLength, head.StoredLength, head.Encoding));
                offset += PackFormat.RecordHeaderLength + head.StoredLength;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FileNotFoundException)
        {
            _logger.LogDebug(ex, "Pack {Path} ends after {Count} readable blocks", path, entries.Count);
        }
        return (kind, entries);

        async Task<byte[]> ReadAsync(long offset, int count)
        {
            var buffer = new byte[count];
            return await ReadTargetFileAsync(async () => { await _storage.ReadRangeAsync(path, offset, buffer, cancellationToken); return buffer; }, isKnownAsDamaged: true, cancellationToken);
        }
    }

    /// <summary>A pack that was cleaned up although a version still needs it (the index was lost meanwhile) comes back.</summary>
    private async Task<bool> FetchFromTrashAsync(PackInfo pack, CancellationToken cancellationToken)
    {
        foreach (var day in (await _storage.ListAsync("trash", cancellationToken)).Where(entry => entry.IsFolder))
        {
            var name = $"{pack.Id}.pack";
            if (!(await _storage.ListAsync("trash/" + day.Name, cancellationToken)).Any(file => file.Name == name && file.Length == pack.Size)) continue;
            if (await _storage.MoveAsync($"trash/{day.Name}/{name}", pack.Path, cancellationToken))
            {
                _logger.LogWarning("Pack {Pack} of repository {Repository} was fetched back from the trash", pack.Id, Location);
                return true;
            }
        }
        return false;
    }

    private async Task<bool> ReconcileSnapshotsAsync(bool mayWrite, CancellationToken cancellationToken)
    {
        var isTakenOver = _index.GetMeta(TakenOver) is "yes";
        var changed = false;
        var known = _index.Snapshots().ToDictionary(item => item.Info.Id);
        // A second file with the same id must not make the repository unusable; the one the index knows counts, otherwise the oldest.
        var files = (await _storage.ListAsync("snapshots", cancellationToken))
            .Where(file => !file.IsFolder && SnapshotName().IsMatch(file.Name))
            .GroupBy(file => SnapshotName().Match(file.Name).Groups[1].Value)
            .ToDictionary(group => group.Key, group => group.OrderBy(file => file.Name != known.GetValueOrDefault(group.Key)?.FileName).ThenBy(file => file.Name, StringComparer.Ordinal).First());

        foreach (var (id, file) in files)
        {
            var item = known.GetValueOrDefault(id);
            var copy = item is null ? null : _index.SnapshotFile(id);
            // Unknown, or known only by its name because nobody could read it so far.
            var isUnread = copy is not { Length: > 0 };
            if (!isUnread && (item!.State == SnapshotState.Damaged || copy!.Length == file.Length)) continue;
            try
            {
                var content = await ReadTargetFileAsync(() => _storage.ReadFileAsync("snapshots/" + file.Name, MaximumSnapshotFile, cancellationToken), isKnownAsDamaged: item is not null && isUnread, cancellationToken) ?? [];
                var snapshot = DecodeSnapshot(content);
                if (snapshot.Id != id) throw new InvalidDataException("Die Datei der Version trägt einen falschen Namen.");
                if (!isUnread) continue;
                // RefreshSnapshotStatesAsync finds its packs.
                _index.AddSnapshot(SnapshotInfo.Of(snapshot) with { Notes = item?.Info.Notes ?? "", Protected = item?.Info.Protected ?? false }, file.Name, content, [], SnapshotState.Damaged);
                changed = true;
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
            {
                if (item is not null && isUnread) continue;
                changed = true;
                _logger.LogError("Version file {File} of repository {Repository} is damaged: {Message}", file.Name, Location, ex.Message);
                if (item is null) _index.AddSnapshot(new SnapshotInfo { Id = id, Name = file.Name, CreatedUtc = ParseTime(file.Name) }, file.Name, [], [], SnapshotState.Damaged);
                else if (mayWrite) await RestoreSnapshotFileAsync(item, cancellationToken);
            }
        }

        var gone = known.Values.Where(item => !files.ContainsKey(item.Info.Id)).ToList();
        var trash = gone.Count > 0 && !isTakenOver ? await ListTrashAsync(cancellationToken) : [];
        foreach (var item in gone)
        {
            changed = true;
            RememberDeleted(item.Info);
            // In the trash: MatBu has deleted it, and an index that does not know (put back from a backup, or the end of MatBu came in between) must not bring it back.
            if (isTakenOver || trash.Contains(item.FileName)) _index.RemoveSnapshot(item.Info.Id, item.Info.Group, Now, remember: true);
            else if (_index.SnapshotFile(item.Info.Id) is { Length: > 0 })
            {
                if (mayWrite) await RestoreSnapshotFileAsync(item, cancellationToken);
            }
            else _index.RemoveSnapshot(item.Info.Id, item.Info.Group, Now, remember: false);
        }

        await CompareMarksAsync(mayWrite, cancellationToken);
        if (isTakenOver) _index.SetMeta(TakenOver, "");
        return changed;
    }

    private async Task<HashSet<string>> ListTrashAsync(CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in (await _storage.ListAsync("trash", cancellationToken)).Where(entry => entry.IsFolder))
            names.UnionWith((await _storage.ListAsync("trash/" + day.Name, cancellationToken)).Select(file => file.Name));
        return names;
    }

    private async Task RestoreSnapshotFileAsync(IndexedSnapshot item, CancellationToken cancellationToken)
    {
        if (CopyOf(item.Info.Id) is not { } copy) return;
        _logger.LogWarning("Version file {File} of repository {Repository} is written again from the copy in the index", item.FileName, Location);
        await RetryAsync(() => WriteSmallAsync(_storage, "snapshots/" + item.FileName, copy, cancellationToken), cancellationToken);
    }

    /// <summary>A version whose blocks may be affected is walked through completely; the answer is exact, not a guess from the packs.</summary>
    private async Task RefreshSnapshotStatesAsync(CancellationToken cancellationToken)
    {
        var claims = new Dictionary<string, OwnerClaim>();
        foreach (var item in _index.Snapshots())
        {
            if (item.State == SnapshotState.Ok && item.Packs.All(no => _index.FindPack(no) is { State: PackState.Ok })) continue;
            SnapshotDocument? snapshot;
            try { snapshot = LoadSnapshot(item.Info.Id); }
            catch (RepositoryDamagedException) { continue; }
            if (snapshot is null) continue;
            // An index that is made anew from the target learns here whose the blocks are.
            OwnerClaim? claim = null;
            if (snapshot.Owner.Length > 0 && !claims.TryGetValue(snapshot.Owner, out claim)) claims.Add(snapshot.Owner, claim = new OwnerClaim(_index, snapshot.Owner, isProven: true, Today));
            var (packs, missing, isIncomplete) = await WalkAsync(snapshot, seen: null, cancellationToken, claim);
            claim?.Save();
            if (missing.Count == 0)
            {
                if (item.State != SnapshotState.Ok && item.Packs.Length > 0) _logger.LogInformation("Version {Snapshot} of repository {Repository} is complete again", item.Info.Id, Location);
                _index.SetSnapshotState(item.Info.Id, SnapshotState.Ok, packs);
                continue;
            }
            // The packs known so far stay with the version. If there are none, they are only known when all of its manifest could be read.
            var known = packs.Union(item.Packs);
            known = !isIncomplete ? known.Where(no => no != RepositoryIndex.UnknownPacks) : item.Packs.Length == 0 ? known.Append(RepositoryIndex.UnknownPacks) : known;
            _logger.LogError("Version {Snapshot} ({Name}) of repository {Repository} is damaged: {Count} blocks are missing", item.Info.Id, IsEncrypted ? item.Info.Group : item.Info.Name, Location, missing.Count);
            _index.SetSnapshotState(item.Info.Id, SnapshotState.Damaged, [.. known.Order()]);
        }
    }

    private static DateTimeOffset ParseTime(string fileName) =>
        DateTimeOffset.TryParseExact(fileName[..16], "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.UnixEpoch;

    // ---- Notes and protection -----------------------------------------------------------------------------------------------------

    private sealed record SnapshotMark(string Notes, bool Protected);

    /// <summary>
    /// The answer does not wait for the target: a Proxmox host gives such a call seven seconds and fails its backup otherwise. The file is written in the
    /// background; until then the note lies in the index.
    /// </summary>
    private void MarkSnapshot(string snapshotId, string? notes, bool? isProtected)
    {
        if (_index.SnapshotFile(snapshotId) is null) throw new RepositoryException("Diese Version gibt es nicht mehr.");
        if (_index.Mark(snapshotId, notes, isProtected) is { } mark && !_options.ReadOnly) WriteMark(mark.Info, mark.Number);
    }

    private void WriteMark(SnapshotInfo info, long number)
    {
        var path = $"marks/{info.Id}-{number:D6}.json";
        lock (_gate)
            if (!_marksInWork.Add(path)) return;
        var content = RepositoryJson.ToBytes(new SnapshotMark(info.Notes, info.Protected));
        _ = Task.Run(async () =>
        {
            try { await RetryAsync(() => WriteSmallAsync(_storage, path, content, _closing.Token), _closing.Token); }
            catch (Exception ex) { _logger.LogWarning(ex, "The note of version {Snapshot} could not be written to {Repository} and will be written later", info.Id, Location); }
            finally { lock (_gate) _marksInWork.Remove(path); }
        });
    }

    /// <summary>
    /// Notes and protection stand here and at the target, each with the number of its change, and the higher number counts. So neither an index that was put back nor
    /// a file that never arrived takes the protection from a version.
    /// </summary>
    private async Task CompareMarksAsync(bool mayWrite, CancellationToken cancellationToken)
    {
        var files = (await _storage.ListAsync("marks", cancellationToken)).Where(file => !file.IsFolder && file.Name.Length == 44 && file.Name.EndsWith(".json", StringComparison.Ordinal))
            .GroupBy(file => file.Name[..32]).ToDictionary(group => group.Key, group => group.Select(file => file.Name).Max(StringComparer.Ordinal)!);
        foreach (var id in _index.Snapshots().Select(item => item.Info.Id))
        {
            // Asked for only now: somebody may set the protection while the file of another version is being read, and an older one must not get its number.
            if (_index.FindMark(id) is not (var info, var here)) continue;
            var file = files.GetValueOrDefault(id);
            var there = file is not null && long.TryParse(file.AsSpan(33, 6), out var number) ? number : 0;
            // Without a number: MatBu ended between the two when it still wrote them down one after the other.
            if (here == 0 && (info.Protected || info.Notes.Length > 0)) here = 1;
            if (there < here && mayWrite) WriteMark(info, here);
            if (there <= here) continue;
            try
            {
                if (await ReadTargetFileAsync(() => _storage.ReadFileAsync("marks/" + file, 1024 * 1024, cancellationToken), _unreadableMarks.Contains(file!), cancellationToken) is not { } content) continue;
                var value = RepositoryJson.FromBytes<SnapshotMark>(content);
                _index.Mark(id, value.Notes ?? "", value.Protected, there);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
            {
                _unreadableMarks.Add(file!);
                _logger.LogWarning("Unreadable note {File} in {Repository}", file, Location);
            }
        }
    }
}
