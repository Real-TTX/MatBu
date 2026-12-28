using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

namespace MatBu.Services.Repository;

public enum PackState { Ok = 0, Missing = 1, Damaged = 2 }

internal sealed class PackInfo
{
    public required int No { get; init; }
    public required ChunkId Id { get; init; }
    public required ChunkKind Kind { get; init; }
    public required long Size { get; init; }
    public required int Count { get; init; }
    public DateTimeOffset WrittenUtc { get; init; }
    public DateTimeOffset? CheckedUtc { get; set; }
    public int Checks { get; set; }
    /// <summary>The last day someone relied on this pack; cleanup leaves it alone for a while after that.</summary>
    public int TouchedDay { get; set; }
    public PackState State { get; set; }

    public string Path => PathOf(Id);
    public static string PathOf(ChunkId id)
    {
        var name = id.ToString();
        return $"packs/{name[..2]}/{name}.pack";
    }
}

/// <summary>Where a block lies.</summary>
internal readonly record struct ChunkLocation(int PackNo, int Slot, long Offset, int RawLength, int StoredLength, ChunkEncoding Encoding);

internal sealed record IndexedSnapshot(SnapshotInfo Info, string FileName, int[] Packs)
{
    public SnapshotState State { get; init; }
}

/// <summary>What the index gives back is not what was put in.</summary>
internal sealed class IndexDamagedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// What lies where in a repository, on this computer. Only a memory: everything in it can be read again from the target (the tables at the end of the
/// packs, the version files), so a lost or damaged index costs time, never data. Blocks are looked up in SQLite (tens of millions fit); the packs
/// (about 30,000 per TB) are kept in memory. Thread-safe.
/// </summary>
internal sealed partial class RepositoryIndex : IDisposable
{
    private const int SchemaVersion = 1;
    /// <summary>
    /// Stands among the packs of a version when a part of its table of contents cannot be read and never was read here: it needs more than what is known. No pack
    /// has this number.
    /// </summary>
    public const int UnknownPacks = 0;
    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _find;
    private readonly SqliteParameter _findHash;
    private readonly Dictionary<int, PackInfo> _packs = [];
    private readonly Dictionary<ChunkId, int> _packNumbers = [];
    private readonly HashSet<int> _touched = [];
    /// <summary>For an encrypted repository: what a version is called and what is in it is not written down readably.</summary>
    private readonly LocalSeal? _seal;
    private int _nextPackNo = 1;

    /// <summary>
    /// Only this is a reason to throw the index away. A file that is locked, a full disk or a missing right would be the same with a new one, and it would have
    /// forgotten what only the index knows.
    /// </summary>
    public static bool IsDamage(Exception exception) => exception is IndexDamagedException or SqliteException { SqliteErrorCode: 11 or 26 };

    private static string MarkerOf(string path) => path + ".damaged";

    /// <summary>The next <see cref="Open"/> starts a new index; until then the file is in use.</summary>
    public static void MarkDamaged(string path) => File.WriteAllText(MarkerOf(path), "");

    public static RepositoryIndex Open(string path, LocalSeal? seal = null)
    {
        if (!File.Exists(MarkerOf(path))) return new RepositoryIndex(path, seal);
        // The target cannot say which versions were deleted on purpose, and the second copy would bring them back.
        var deleted = RescueDeleted(path);
        foreach (var file in new[] { path, path + "-wal", path + "-shm", MarkerOf(path) }) File.Delete(file);
        var index = new RepositoryIndex(path, seal);
        foreach (var (id, group, time) in deleted) index.RemoveSnapshot(id, group, time, remember: true);
        return index;
    }

    private static List<(string Id, string Group, DateTimeOffset Time)> RescueDeleted(string path)
    {
        var deleted = new List<(string, string, DateTimeOffset)>();
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, grp, deleted FROM deleted_snapshot;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) deleted.Add((reader.GetString(0), reader.GetString(1), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2))));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException or InvalidOperationException or ArgumentOutOfRangeException) { }
        return deleted;
    }

    public RepositoryIndex(string path, LocalSeal? seal = null)
    {
        _seal = seal;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            _connection.Open();
            Execute($"PRAGMA journal_mode=WAL; PRAGMA cache_size=-{MemoryShare.Of(32L * 1024 * 1024) / 1024}; PRAGMA temp_store=FILE;");
            IsReadingIn = false;
            var version = (long)Scalar("PRAGMA user_version;")!;
            if (version > SchemaVersion) throw new RepositoryException("Der Index des Repositorys stammt von einer neueren MatBu-Version.");
            Execute("""
                CREATE TABLE IF NOT EXISTS pack(no INTEGER PRIMARY KEY, id BLOB NOT NULL UNIQUE, kind INTEGER NOT NULL, size INTEGER NOT NULL, count INTEGER NOT NULL,
                    written INTEGER NOT NULL, checked INTEGER NULL, checks INTEGER NOT NULL DEFAULT 0, touched INTEGER NOT NULL, state INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE IF NOT EXISTS chunk(hash BLOB PRIMARY KEY, pack INTEGER NOT NULL, slot INTEGER NOT NULL, offset INTEGER NOT NULL, raw INTEGER NOT NULL, stored INTEGER NOT NULL,
                    encoding INTEGER NOT NULL) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS snapshot(id TEXT PRIMARY KEY, file TEXT NOT NULL, grp TEXT NOT NULL, run TEXT NOT NULL, created INTEGER NOT NULL,
                    info BLOB NOT NULL, document BLOB NOT NULL, packs BLOB NOT NULL, state INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX IF NOT EXISTS snapshot_group ON snapshot(grp, created);
                CREATE TABLE IF NOT EXISTS deleted_snapshot(id TEXT PRIMARY KEY, grp TEXT NOT NULL, deleted INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS owner(no INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, bytes INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE IF NOT EXISTS owned(owner INTEGER NOT NULL, hash BLOB NOT NULL, stored INTEGER NOT NULL, day INTEGER NOT NULL, PRIMARY KEY(owner, hash)) WITHOUT ROWID;
                PRAGMA user_version=1;
                """);
            _find = _connection.CreateCommand();
            _find.CommandText = "SELECT pack, slot, offset, raw, stored, encoding FROM chunk WHERE hash=$hash;";
            _findHash = _find.Parameters.Add("$hash", SqliteType.Blob);
            _find.Prepare();
            try { LoadPacks(); }
            catch (Exception ex) when (ex is InvalidCastException or ArgumentException) { throw new IndexDamagedException("The list of packs cannot be read.", ex); }
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Normally every commit is on the disk before MatBu goes on: files at the target are removed right after it, and a power failure must not bring back an index
    /// that still counts on them. That takes about 10 ms, nothing beside writing a pack of 32 MB. While thousands of packs are read in from the target it would double
    /// the time, and what is lost of that is read in again.
    /// </summary>
    public bool IsReadingIn { set { lock (_gate) Execute($"PRAGMA synchronous={(value ? "NORMAL" : "FULL")};"); } }

    // ---- Packs --------------------------------------------------------------------------------------------------------------------

    public IReadOnlyList<PackInfo> Packs { get { lock (_gate) return [.. _packs.Values]; } }
    public PackInfo? FindPack(int no) { lock (_gate) return _packs.GetValueOrDefault(no); }
    public PackInfo? FindPack(ChunkId id) { lock (_gate) return _packNumbers.TryGetValue(id, out var no) ? _packs[no] : null; }

    /// <summary>
    /// Adds a pack that lies at the target under its name, and its blocks. A block that another intact pack already holds stays there. A pack that was
    /// known as missing or damaged is intact again.
    /// </summary>
    public PackInfo AddPack(ChunkId id, ChunkKind kind, long size, IReadOnlyList<PackEntry> entries, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var (pack, movedFrom) = InsertPack(transaction, id, kind, size, entries, now, replaced: []);
            UpdatePacksOfVersions(transaction, [(pack, movedFrom)], removed: []);
            transaction.Commit();
            Remember(pack);
            return pack;
        }
    }

    /// <summary>
    /// The blocks that are still needed were copied from <paramref name="oldPacks"/> to <paramref name="newPacks"/>: in one step the blocks are found in
    /// the new packs, every version that used an old pack uses the new ones, and the old packs are forgotten. In several steps a crash could leave a
    /// new pack that no version seems to need, and the next cleanup would delete it. The new packs may also hold copies from packs that stay after all;
    /// those blocks are still found where they were.
    /// </summary>
    public void ReplacePacks(IReadOnlyList<(ChunkId Id, ChunkKind Kind, long Size, IReadOnlyList<PackEntry> Entries)> newPacks, IReadOnlyCollection<int> oldPacks, DateTimeOffset now)
    {
        lock (_gate)
        {
            var old = oldPacks.ToHashSet();
            using var transaction = _connection.BeginTransaction();
            var added = newPacks.Select(pack => InsertPack(transaction, pack.Id, pack.Kind, pack.Size, pack.Entries, now, replaced: old)).ToList();
            // A pack whose blocks are all needed is replaced by itself and must not be forgotten.
            old.ExceptWith(added.Select(item => item.Pack.No));
            UpdatePacksOfVersions(transaction, added, removed: old);
            foreach (var no in old)
                using (var command = Command("DELETE FROM pack WHERE no=$no;", transaction, ("$no", no)))
                    command.ExecuteNonQuery();
            transaction.Commit();
            foreach (var no in old)
                if (_packs.Remove(no, out var gone)) _packNumbers.Remove(gone.Id);
            foreach (var (pack, _) in added) Remember(pack);
        }
    }

    /// <summary>
    /// Cleanup keeps the packs the versions name. So wherever a block is found from now on, every version that names the pack it was found in before has to name
    /// the new one as well.
    /// </summary>
    private void UpdatePacksOfVersions(SqliteTransaction transaction, IReadOnlyList<(PackInfo Pack, HashSet<int> MovedFrom)> added, HashSet<int> removed)
    {
        if (removed.Count == 0 && added.All(item => item.MovedFrom.Count == 0)) return;
        var changed = new List<(string Id, IEnumerable<int> Packs)>();
        using (var command = Command("SELECT id, packs FROM snapshot;", transaction))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var before = PackNumbers((byte[])reader[1]);
                var after = before.Where(no => !removed.Contains(no)).Union(added.Where(item => before.Any(item.MovedFrom.Contains)).Select(item => item.Pack.No)).Order().ToArray();
                if (!after.SequenceEqual(before)) changed.Add((reader.GetString(0), after));
            }
        foreach (var (id, packs) in changed)
            using (var command = Command("UPDATE snapshot SET packs=$packs WHERE id=$id;", transaction, ("$packs", PackNumbers([.. packs])), ("$id", id)))
                command.ExecuteNonQuery();
    }

    /// <summary>Forgets packs no version needs. The rows of their blocks stay until <see cref="PruneChunks"/> and are not found any more.</summary>
    public void RemovePacks(IReadOnlyCollection<int> numbers)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var no in numbers)
                using (var command = Command("DELETE FROM pack WHERE no=$no;", transaction, ("$no", no)))
                    command.ExecuteNonQuery();
            transaction.Commit();
            foreach (var no in numbers)
                if (_packs.Remove(no, out var gone)) _packNumbers.Remove(gone.Id);
        }
    }

    private void Remember(PackInfo pack)
    {
        _packs[pack.No] = pack;
        _packNumbers[pack.Id] = pack.No;
        _nextPackNo = Math.Max(_nextPackNo, pack.No + 1);
    }

    /// <summary>
    /// A block another intact pack holds stays there, unless that one is being <paramref name="replaced"/>. Also says which packs the other blocks were found in before.
    /// </summary>
    private (PackInfo Pack, HashSet<int> MovedFrom) InsertPack(
        SqliteTransaction transaction, ChunkId id, ChunkKind kind, long size, IReadOnlyList<PackEntry> entries, DateTimeOffset now, HashSet<int> replaced)
    {
        if (!_packNumbers.TryGetValue(id, out var no))
        {
            // A number is never used twice: blocks of a removed pack may still carry it until they are cleared.
            no = _nextPackNo++;
            SetMeta("next-pack", _nextPackNo.ToString(), transaction);
        }
        var pack = new PackInfo { No = no, Id = id, Kind = kind, Size = size, Count = entries.Count, WrittenUtc = now, TouchedDay = DayOf(now), State = PackState.Ok };
        using (var insert = Command("""
            INSERT INTO pack(no,id,kind,size,count,written,touched,state) VALUES($no,$id,$kind,$size,$count,$written,$touched,0)
            ON CONFLICT(no) DO UPDATE SET size=excluded.size, count=excluded.count, written=excluded.written, checked=NULL, checks=0, touched=excluded.touched, state=0;
            """, transaction, ("$no", no), ("$id", id.ToArray()), ("$kind", (int)kind), ("$size", size), ("$count", entries.Count),
            ("$written", now.ToUnixTimeSeconds()), ("$touched", pack.TouchedDay)))
            insert.ExecuteNonQuery();
        var movedFrom = new HashSet<int>();
        using var find = Command("SELECT pack FROM chunk WHERE hash=$hash;", transaction);
        var known = find.Parameters.Add("$hash", SqliteType.Blob);
        using var add = Command("""
            INSERT INTO chunk(hash,pack,slot,offset,raw,stored,encoding) VALUES($hash,$pack,$slot,$offset,$raw,$stored,$encoding)
            ON CONFLICT(hash) DO UPDATE SET pack=excluded.pack, slot=excluded.slot, offset=excluded.offset, raw=excluded.raw, stored=excluded.stored, encoding=excluded.encoding;
            """, transaction);
        var hash = add.Parameters.Add("$hash", SqliteType.Blob);
        add.Parameters.AddWithValue("$pack", no);
        var slot = add.Parameters.Add("$slot", SqliteType.Integer);
        var offset = add.Parameters.Add("$offset", SqliteType.Integer);
        var raw = add.Parameters.Add("$raw", SqliteType.Integer);
        var stored = add.Parameters.Add("$stored", SqliteType.Integer);
        var encoding = add.Parameters.Add("$encoding", SqliteType.Integer);
        // In the order of the table, not of the pack: the inserts then hit neighbouring pages.
        foreach (var index in Enumerable.Range(0, entries.Count).OrderBy(index => entries[index].Id))
        {
            var entry = entries[index];
            known.Value = hash.Value = entry.Id.ToArray();
            if (find.ExecuteScalar() is long before && before != no)
            {
                var holder = (int)before;
                if (_packs.TryGetValue(holder, out var other) && other.State == PackState.Ok && !replaced.Contains(holder)) continue;
                movedFrom.Add(holder);
            }
            slot.Value = index;
            offset.Value = entry.Offset;
            raw.Value = entry.RawLength;
            stored.Value = entry.StoredLength;
            encoding.Value = (int)entry.Encoding;
            add.ExecuteNonQuery();
        }
        return (pack, movedFrom);
    }

    public void SetPackState(int no, PackState state)
    {
        lock (_gate)
        {
            if (!_packs.TryGetValue(no, out var pack) || pack.State == state) return;
            using var command = Command("UPDATE pack SET state=$state WHERE no=$no;", null, ("$state", (int)state), ("$no", no));
            command.ExecuteNonQuery();
            pack.State = state;
        }
    }

    public void SetPackChecked(int no, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_packs.TryGetValue(no, out var pack)) return;
            using var command = Command("UPDATE pack SET checked=$checked, checks=checks+1 WHERE no=$no;", null, ("$checked", now.ToUnixTimeSeconds()), ("$no", no));
            command.ExecuteNonQuery();
            pack.CheckedUtc = now;
            pack.Checks++;
        }
    }

    /// <summary>Clears the blocks of packs that are gone.</summary>
    public int PruneChunks()
    {
        lock (_gate)
        {
            using var command = Command("DELETE FROM chunk WHERE pack NOT IN (SELECT no FROM pack);", null);
            return command.ExecuteNonQuery();
        }
    }

    /// <summary>Remembers that someone relies on these packs from now on; written down by <see cref="SaveTouches"/>.</summary>
    public void Touch(int packNo, int day)
    {
        lock (_gate)
        {
            if (!_packs.TryGetValue(packNo, out var pack) || pack.TouchedDay >= day) return;
            pack.TouchedDay = day;
            _touched.Add(packNo);
        }
    }

    public void SaveTouches()
    {
        lock (_gate)
        {
            if (_touched.Count == 0) return;
            using var transaction = _connection.BeginTransaction();
            using var command = Command("UPDATE pack SET touched=$day WHERE no=$no;", transaction);
            var day = command.Parameters.Add("$day", SqliteType.Integer);
            var number = command.Parameters.Add("$no", SqliteType.Integer);
            foreach (var no in _touched)
            {
                if (!_packs.TryGetValue(no, out var pack)) continue;
                day.Value = pack.TouchedDay;
                number.Value = no;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            _touched.Clear();
        }
    }

    public static int DayOf(DateTimeOffset time) => (int)(time.ToUnixTimeSeconds() / 86_400);

    // ---- Blocks -------------------------------------------------------------------------------------------------------------------

    /// <summary>Where the block lies, whatever the state of its pack; null when it is unknown.</summary>
    public (ChunkLocation Location, PackInfo Pack)? Find(ChunkId id)
    {
        lock (_gate)
        {
            _findHash.Value = id.ToArray();
            using var reader = _find.ExecuteReader();
            if (!reader.Read()) return null;
            var location = new ChunkLocation(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt32(4), (ChunkEncoding)reader.GetInt32(5));
            return _packs.TryGetValue(location.PackNo, out var pack) ? (location, pack) : null;
        }
    }

    public long CountChunks() { lock (_gate) return (long)Scalar("SELECT COUNT(*) FROM chunk;")!; }

    // ---- Versions -----------------------------------------------------------------------------------------------------------------

    public void AddSnapshot(SnapshotInfo info, string fileName, byte[] file, int[] packs, SnapshotState state)
    {
        lock (_gate)
        {
            using var command = Command("""
                INSERT INTO snapshot(id,file,grp,run,created,info,document,packs,state) VALUES($id,$file,$grp,$run,$created,$info,$document,$packs,$state)
                ON CONFLICT(id) DO UPDATE SET file=excluded.file, grp=excluded.grp, run=excluded.run, created=excluded.created, info=excluded.info, document=excluded.document, packs=excluded.packs, state=excluded.state;
                """, null, ("$id", info.Id), ("$file", fileName), ("$grp", info.Group), ("$run", info.RunId), ("$created", info.CreatedUtc.ToUnixTimeMilliseconds()),
                ("$info", Seal(RepositoryJson.ToBytes(info), info.Id, "info")), ("$document", Seal(file, info.Id, "document")), ("$packs", PackNumbers(packs)), ("$state", (int)state));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// The note and the protection, in one step with the number of the change. Apart from the state, because somebody may write them while a check walks through the
    /// version. Null when nothing changes, or when a <paramref name="number"/> from the target is not newer than what is known here.
    /// </summary>
    public (SnapshotInfo Info, long Number)? Mark(string id, string? notes, bool? isProtected, long? number = null)
    {
        lock (_gate)
        {
            if (FindMark(id) is not (var info, var known)) return null;
            var changed = info with { Notes = notes ?? info.Notes, Protected = isProtected ?? info.Protected };
            if (number is null ? changed == info : number <= known) return null;
            using var transaction = _connection.BeginTransaction();
            using (var command = Command("UPDATE snapshot SET info=$info WHERE id=$id;", transaction, ("$info", Seal(RepositoryJson.ToBytes(changed), id, "info")), ("$id", id))) command.ExecuteNonQuery();
            SetMeta(MarkKey + id, (number ?? known + 1).ToString(), transaction);
            transaction.Commit();
            return (changed, number ?? known + 1);
        }
    }

    private const string MarkKey = "mark/";

    /// <summary>The version with its note and protection, and the number of their last change (0 when there was none), as they belong together. Null when it is gone.</summary>
    public (SnapshotInfo Info, long Number)? FindMark(string id)
    {
        lock (_gate) return Snapshots(null, id) is [{ Info: var info }] ? (info, long.TryParse(GetMeta(MarkKey + id), out var number) ? number : 0) : null;
    }

    public void SetSnapshotState(string id, SnapshotState state, int[]? packs = null)
    {
        lock (_gate)
        {
            using var command = Command("UPDATE snapshot SET state=$state, packs=COALESCE($packs, packs) WHERE id=$id;", null,
                ("$state", (int)state), ("$packs", packs is null ? DBNull.Value : PackNumbers(packs)), ("$id", id));
            command.ExecuteNonQuery();
        }
    }

    public void RemoveSnapshot(string id, string group, DateTimeOffset now, bool remember)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            using (var command = Command("DELETE FROM snapshot WHERE id=$id;", transaction, ("$id", id))) command.ExecuteNonQuery();
            // If the version ever comes back, its note is read again.
            using (var command = Command("DELETE FROM meta WHERE key=$key;", transaction, ("$key", MarkKey + id))) command.ExecuteNonQuery();
            if (remember)
                using (var command = Command("INSERT OR REPLACE INTO deleted_snapshot(id,grp,deleted) VALUES($id,$grp,$deleted);", transaction,
                    ("$id", id), ("$grp", group), ("$deleted", now.ToUnixTimeSeconds())))
                    command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public IReadOnlyList<string> DeletedSnapshots()
    {
        lock (_gate)
        {
            using var command = Command("SELECT id FROM deleted_snapshot;", null);
            using var reader = command.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids;
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<IndexedSnapshot> Snapshots(string? group = null) => Snapshots(group, null);

    private IReadOnlyList<IndexedSnapshot> Snapshots(string? group, string? id)
    {
        lock (_gate)
        {
            using var command = Command($"SELECT info, file, packs, state, length(document), id FROM snapshot {(id is not null ? "WHERE id=$id" : group is null ? "" : "WHERE grp=$grp")} ORDER BY created DESC, id DESC;", null);
            if (id is not null) command.Parameters.AddWithValue("$id", id);
            else if (group is not null) command.Parameters.AddWithValue("$grp", group);
            using var reader = command.ExecuteReader();
            var result = new List<IndexedSnapshot>();
            while (reader.Read())
            {
                var state = (SnapshotState)reader.GetInt32(3);
                var packs = PackNumbers((byte[])reader[2]);
                var isUnreadable = state != SnapshotState.Ok && (packs.Contains(UnknownPacks) || reader.GetInt64(4) == 0);
                SnapshotInfo info;
                try { info = RepositoryJson.FromBytes<SnapshotInfo>(OpenSeal((byte[])reader[0], reader.GetString(5), "info")); }
                catch (System.Text.Json.JsonException ex) { throw new IndexDamagedException("The description of a version cannot be read.", ex); }
                result.Add(new IndexedSnapshot(info with { State = state, IsUnreadable = isUnreadable }, reader.GetString(1), packs) { State = state });
            }
            return result;
        }
    }

    /// <summary>The second copy of a version file, exactly as it was written to the target.</summary>
    public byte[]? SnapshotFile(string id)
    {
        lock (_gate)
        {
            using var command = Command("SELECT document FROM snapshot WHERE id=$id;", null, ("$id", id));
            return command.ExecuteScalar() is byte[] file ? OpenSeal(file, id, "document") : null;
        }
    }

    // Empty stays empty: that is how the index says that nobody could read the file yet.
    private byte[] Seal(byte[] value, string id, string column) => _seal is null || value.Length == 0 ? value : _seal.Seal(value, $"{column}/{id}");

    private byte[] OpenSeal(byte[] value, string id, string column)
    {
        if (_seal is null || value.Length == 0) return value;
        try { return _seal.Open(value, $"{column}/{id}"); }
        catch (InvalidDataException ex) { throw new IndexDamagedException("The description of a version cannot be decrypted.", ex); }
    }

    public string? FindSnapshotOfRun(string group, string runId)
    {
        lock (_gate)
        {
            using var command = Command("SELECT id FROM snapshot WHERE grp=$grp AND run=$run ORDER BY created DESC LIMIT 1;", null, ("$grp", group), ("$run", runId));
            return command.ExecuteScalar() as string;
        }
    }

    // ---- Values -------------------------------------------------------------------------------------------------------------------

    public string? GetMeta(string key)
    {
        lock (_gate)
        {
            using var command = Command("SELECT value FROM meta WHERE key=$key;", null, ("$key", key));
            return command.ExecuteScalar() as string;
        }
    }

    public void SetMeta(string key, string value) => SetMeta(key, value, null);

    private void SetMeta(string key, string value, SqliteTransaction? transaction)
    {
        lock (_gate)
        {
            using var command = Command("INSERT INTO meta(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value;", transaction, ("$key", key), ("$value", value));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>The values of all keys that start with this text.</summary>
    public IReadOnlyList<string> MetaValues(string prefix)
    {
        lock (_gate)
        {
            using var command = Command("SELECT value FROM meta WHERE key >= $from AND key < $to;", null, ("$from", prefix), ("$to", prefix + "\uffff"));
            using var reader = command.ExecuteReader();
            var values = new List<string>();
            while (reader.Read()) values.Add(reader.GetString(0));
            return values;
        }
    }

    public DateTimeOffset? GetMetaTime(string key) =>
        long.TryParse(GetMeta(key), out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public void SetMetaTime(string key, DateTimeOffset time) => SetMeta(key, time.ToUnixTimeSeconds().ToString());

    public void Dispose()
    {
        lock (_gate)
        {
            _find?.Dispose();
            _connection.Dispose();
        }
    }

    private void LoadPacks()
    {
        using var command = Command("SELECT no,id,kind,size,count,written,checked,checks,touched,state FROM pack;", null);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var pack = new PackInfo
            {
                No = reader.GetInt32(0),
                Id = new ChunkId((byte[])reader[1]),
                Kind = (ChunkKind)reader.GetInt32(2),
                Size = reader.GetInt64(3),
                Count = reader.GetInt32(4),
                WrittenUtc = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
                CheckedUtc = reader.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)),
                Checks = reader.GetInt32(7),
                TouchedDay = reader.GetInt32(8),
                State = (PackState)reader.GetInt32(9)
            };
            _packs[pack.No] = pack;
            _packNumbers[pack.Id] = pack.No;
            _nextPackNo = Math.Max(_nextPackNo, pack.No + 1);
        }
        if (int.TryParse(GetMeta("next-pack"), out var next)) _nextPackNo = Math.Max(_nextPackNo, next);
    }

    private static byte[] PackNumbers(int[] packs)
    {
        var bytes = new byte[packs.Length * 4];
        for (var index = 0; index < packs.Length; index++) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index * 4), packs[index]);
        return bytes;
    }

    private static int[] PackNumbers(byte[] bytes)
    {
        var packs = new int[bytes.Length / 4];
        for (var index = 0; index < packs.Length; index++) packs[index] = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(index * 4));
        return packs;
    }

    private SqliteCommand Command(string sql, SqliteTransaction? transaction, params (string Name, object Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private void Execute(string sql)
    {
        using var command = Command(sql, null);
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var command = Command(sql, null);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }
}
