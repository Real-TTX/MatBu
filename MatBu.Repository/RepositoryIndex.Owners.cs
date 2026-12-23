using Microsoft.Data.Sqlite;

namespace MatBu.Services.Repository;

/// <summary>
/// Whose blocks are whose (desktop client). A block lies in the repository once, however many people have it; here stands who has proven to have it, by sending it. The
/// sum per owner is what their limit counts.
/// </summary>
internal sealed partial class RepositoryIndex
{
    public bool IsOwned(string owner, ChunkId id)
    {
        lock (_gate)
        {
            if (FindOwner(owner) is not { } no) return false;
            using var command = Command("SELECT 1 FROM owned WHERE owner=$owner AND hash=$hash;", null, ("$owner", no), ("$hash", id.ToArray()));
            return command.ExecuteScalar() is not null;
        }
    }

    /// <summary>Which of these blocks the owner has. With a <paramref name="day"/> they are relied on from then on.</summary>
    public bool[] FindOwned(string owner, IReadOnlyList<ChunkId> ids, int? day)
    {
        var owned = new bool[ids.Count];
        lock (_gate)
        {
            if (FindOwner(owner) is not { } no) return owned;
            using var transaction = _connection.BeginTransaction();
            using var find = Command("SELECT day FROM owned WHERE owner=$owner AND hash=$hash;", transaction, ("$owner", no));
            var hash = find.Parameters.Add("$hash", SqliteType.Blob);
            using var touch = Command("UPDATE owned SET day=$day WHERE owner=$owner AND hash=$hash;", transaction, ("$owner", no), ("$day", day ?? 0));
            var touched = touch.Parameters.Add("$hash", SqliteType.Blob);
            for (var index = 0; index < ids.Count; index++)
            {
                hash.Value = ids[index].ToArray();
                if (find.ExecuteScalar() is not long known) continue;
                owned[index] = true;
                if (!(day > known)) continue;
                touched.Value = hash.Value;
                touch.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        return owned;
    }

    public void AddOwned(string owner, IReadOnlyList<(ChunkId Id, int StoredLength)> chunks, int day)
    {
        if (chunks.Count == 0) return;
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            using (var add = Command("INSERT OR IGNORE INTO owner(name) VALUES($name);", transaction, ("$name", owner))) add.ExecuteNonQuery();
            var no = FindOwner(owner, transaction)!.Value;
            using var insert = Command("INSERT OR IGNORE INTO owned(owner,hash,stored,day) VALUES($owner,$hash,$stored,$day);", transaction, ("$owner", no), ("$day", day));
            var hash = insert.Parameters.Add("$hash", SqliteType.Blob);
            var stored = insert.Parameters.Add("$stored", SqliteType.Integer);
            long bytes = 0;
            foreach (var chunk in chunks)
            {
                hash.Value = chunk.Id.ToArray();
                stored.Value = chunk.StoredLength;
                if (insert.ExecuteNonQuery() > 0) bytes += chunk.StoredLength;
            }
            using (var sum = Command("UPDATE owner SET bytes=bytes+$bytes WHERE no=$owner;", transaction, ("$bytes", bytes), ("$owner", no))) sum.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>
    /// Takes away what no version of the owner needs any more, except what was sent or asked for since that day: a run that is not finished relies on it. False when
    /// something was left for that reason.
    /// </summary>
    public bool ForgetOwned(string owner, int since, Func<int, int, bool> isNeeded)
    {
        lock (_gate)
        {
            if (FindOwner(owner) is not { } no) return true;
            var unused = new List<byte[]>();
            var isComplete = true;
            using (var command = Command("SELECT o.hash, o.day, c.pack, c.slot FROM owned o LEFT JOIN chunk c ON c.hash=o.hash WHERE o.owner=$owner;", null, ("$owner", no)))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    if (!reader.IsDBNull(2) && isNeeded(reader.GetInt32(2), reader.GetInt32(3))) continue;
                    if (reader.GetInt32(1) < since) unused.Add((byte[])reader[0]);
                    else isComplete = false;
                }
            using var transaction = _connection.BeginTransaction();
            using var delete = Command("DELETE FROM owned WHERE owner=$owner AND hash=$hash;", transaction, ("$owner", no));
            var hash = delete.Parameters.Add("$hash", SqliteType.Blob);
            foreach (var item in unused)
            {
                hash.Value = item;
                delete.ExecuteNonQuery();
            }
            using (var sum = Command("UPDATE owner SET bytes=(SELECT COALESCE(SUM(stored),0) FROM owned WHERE owner=$owner) WHERE no=$owner;", transaction, ("$owner", no))) sum.ExecuteNonQuery();
            transaction.Commit();
            return isComplete;
        }
    }

    public long OwnerBytes(string owner)
    {
        if (owner.Length == 0) return 0;
        lock (_gate)
        {
            using var command = Command("SELECT bytes FROM owner WHERE name=$name;", null, ("$name", owner));
            return command.ExecuteScalar() as long? ?? 0;
        }
    }

    public IReadOnlyDictionary<string, long> OwnerBytes()
    {
        lock (_gate)
        {
            using var command = Command("SELECT name, bytes FROM owner;", null);
            using var reader = command.ExecuteReader();
            var bytes = new Dictionary<string, long>();
            while (reader.Read()) bytes[reader.GetString(0)] = reader.GetInt64(1);
            return bytes;
        }
    }

    /// <summary>What follows the prefix in the keys that start with it, with their values.</summary>
    public IReadOnlyList<(string Name, string Value)> Metas(string prefix)
    {
        lock (_gate)
        {
            using var command = Command("SELECT key, value FROM meta WHERE key >= $from AND key < $to;", null, ("$from", prefix), ("$to", prefix + "\uffff"));
            using var reader = command.ExecuteReader();
            var found = new List<(string, string)>();
            while (reader.Read()) found.Add((reader.GetString(0)[prefix.Length..], reader.GetString(1)));
            return found;
        }
    }

    private long? FindOwner(string name, SqliteTransaction? transaction = null)
    {
        using var command = Command("SELECT no FROM owner WHERE name=$name;", transaction, ("$name", name));
        return command.ExecuteScalar() as long?;
    }
}

/// <summary>
/// The blocks a version names, on behalf of its owner. From the computer of a person only blocks count that it has sent (else a known hash would be enough to get
/// at a file of somebody else); for a copy, or an index that is made anew from the target, the version itself is the proof.
/// </summary>
internal sealed class OwnerClaim(RepositoryIndex index, string owner, bool isProven, int day)
{
    private const int SaveAfter = 10_000;
    private readonly HashSet<ChunkId> _known = [];
    private readonly List<(ChunkId Id, int StoredLength)> _new = [];

    public bool Accepts(ChunkId id, ChunkLocation location)
    {
        if (!isProven) return index.IsOwned(owner, id);
        if (_known.Add(id)) _new.Add((id, location.StoredLength));
        if (_new.Count >= SaveAfter) Save();
        return true;
    }

    public void Save()
    {
        index.AddOwned(owner, _new, day);
        _new.Clear();
    }
}
