using System.Text;
using Microsoft.Data.Sqlite;

namespace MatBu.Services.Repository;

/// <summary>
/// The first name of every file that has more than one, by device and inode. In a temporary database, because a folder full of rsnapshot versions has tens of
/// millions of links; without such files nothing is created at all.
/// </summary>
internal sealed class HardLinkTable(string folder, LocalSeal? seal = null) : IDisposable
{
    private readonly string _path = Path.Combine(folder, "links.db");
    private SqliteConnection? _connection;
    private SqliteTransaction? _transaction;
    private SqliteCommand? _find, _add;

    public string? Find(long device, ulong inode)
    {
        if (_find is null) return null;
        Set(_find, device, inode);
        return _find.ExecuteScalar() is not string path ? null : seal is null ? path : Encoding.UTF8.GetString(seal.Open(Convert.FromBase64String(path), "link"));
    }

    public void Add(long device, ulong inode, string path)
    {
        if (_add is null) Open();
        Set(_add!, device, inode);
        _add!.Parameters[2].Value = seal is null ? path : Convert.ToBase64String(seal.Seal(Encoding.UTF8.GetBytes(path), "link"));
        _add.ExecuteNonQuery();
    }

    private static void Set(SqliteCommand command, long device, ulong inode)
    {
        command.Parameters[0].Value = device;
        command.Parameters[1].Value = unchecked((long)inode);
    }

    private void Open()
    {
        Remove();
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        _connection.Open();
        // Worth nothing after this run, so nothing has to survive a crash.
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA cache_size=-8192; CREATE TABLE link(device INTEGER, inode INTEGER, path TEXT NOT NULL, PRIMARY KEY(device, inode)) WITHOUT ROWID;";
            command.ExecuteNonQuery();
        }
        _transaction = _connection.BeginTransaction();
        _find = Create("SELECT path FROM link WHERE device=$device AND inode=$inode;");
        _add = Create("INSERT OR REPLACE INTO link(device, inode, path) VALUES($device, $inode, $path);");
        _add.Parameters.Add("$path", SqliteType.Text);
    }

    private SqliteCommand Create(string text)
    {
        var command = _connection!.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = text;
        command.Parameters.Add("$device", SqliteType.Integer);
        command.Parameters.Add("$inode", SqliteType.Integer);
        return command;
    }

    private void Remove()
    {
        foreach (var file in new[] { _path, _path + "-journal" }) File.Delete(file);
    }

    public void Dispose()
    {
        _find?.Dispose();
        _add?.Dispose();
        _transaction?.Dispose();
        _connection?.Dispose();
        try { Remove(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next run replaces it */ }
    }
}
