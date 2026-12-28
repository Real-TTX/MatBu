using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MatBu.Services.Repository;

/// <summary>
/// The entries of a tar stream in the order of a manifest, for Docker volumes. An archive has its own order and its content only once, so it is read through
/// completely first: what is in it goes into a temporary database, the content of the selected files into a temporary file. When the stream can be
/// positioned (an archive on a disk), nothing of the content is copied; it must then stay open as long as this source, and belongs to the caller either way.
/// <para>Hard links are delivered as files with several names, like <see cref="LocalFolderSource"/> does it. Docker cuts times to whole seconds and passes on no
/// change time; the regular full read of <see cref="SnapshotBuilder"/> finds what that hides.</para>
/// </summary>
public sealed class TarSource : ISnapshotSource
{
    private const string OldMethodFolder = ".matbu";
    private const long NoContent = -1;
    // Any number does, as long as it is the same one for all names of a file and in every run.
    private const long LinkDevice = 1;

    private readonly string _folder;
    private readonly SqliteConnection _entries;
    private readonly Stream _content;
    private readonly bool _ownsContent;
    private readonly SqliteCommand _find;

    private TarSource(SnapshotSourceInfo info, string folder, SqliteConnection entries, Stream content, bool ownsContent)
    {
        Info = info;
        _folder = folder;
        _entries = entries;
        _content = content;
        _ownsContent = ownsContent;
        _find = Command(entries, null, """
            SELECT COALESCE(t.position, e.position), COALESCE(t.length, e.length) FROM entry e LEFT JOIN entry t ON t.folder=e.target_folder AND t.name=e.target_name
            WHERE e.folder=$folder AND e.name=$name;
            """, "$folder", "$name");
    }

    public SnapshotSourceInfo Info { get; }
    /// <summary>What had to be put into the temporary file.</summary>
    internal long CopiedBytes => _ownsContent ? _content.Length : 0;

    /// <param name="tar">The archive, at its beginning.</param>
    /// <param name="workFolder">For the temporary files, in a folder "tar" of their own that is emptied first; only one source at a time may use it.</param>
    /// <param name="selection">Normalized paths (<see cref="SourceSelection"/>), empty = everything.</param>
    /// <param name="topFolder">The folder everything in the archive lies in and that is not part of the paths: Docker puts the last part of the path in front ("source").</param>
    public static async Task<TarSource> OpenAsync(Stream tar, string workFolder, IReadOnlyList<string> selection, SnapshotSourceInfo info, CancellationToken cancellationToken, string topFolder = "")
    {
        var folder = Path.Combine(workFolder, "tar");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        var (entriesPath, contentPath) = (Path.Combine(folder, "entries.db"), Path.Combine(folder, "content.bin"));
        var entries = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = entriesPath, Pooling = false }.ToString());
        Stream? content = null;
        try
        {
            entries.Open();
            using (var create = Command(entries, null, """
                PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA cache_size=-16384;
                CREATE TABLE entry(folder BLOB NOT NULL, name BLOB NOT NULL, line BLOB NOT NULL, position INTEGER NOT NULL DEFAULT -1, length INTEGER NOT NULL DEFAULT 0, selected INTEGER NOT NULL,
                    linked INTEGER NOT NULL DEFAULT 0, target_folder BLOB NULL, target_name BLOB NULL, error TEXT NULL, PRIMARY KEY(folder, name)) WITHOUT ROWID;
                """)) create.ExecuteNonQuery();
            if (!tar.CanSeek)
                content = new FileStream(contentPath, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, BufferSize = 1024 * 1024, Options = FileOptions.Asynchronous });
            // Names and contents of files: without a name of their own they are gone with this process, however it ends. Windows cannot do that; there the next run empties the folder.
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(entriesPath);
                if (content is not null) File.Delete(contentPath);
            }
            using (var transaction = entries.BeginTransaction())
            {
                await new Importer(entries, transaction, content, selection, topFolder).RunAsync(tar, cancellationToken);
                transaction.Commit();
            }
            return new TarSource(info with { Selection = selection }, folder, entries, content ?? tar, ownsContent: content is not null);
        }
        catch (Exception exception)
        {
            entries.Dispose();
            if (content is not null) await content.DisposeAsync();
            Remove(folder);
            if (FileErrors.IsFull(exception)) throw new SnapshotSourceException($"Für den Inhalt des Archivs ist in „{workFolder}“ kein Platz mehr.", exception);
            if (exception is InvalidDataException) throw new SnapshotSourceException($"{exception.Message} Es wurde keine neue Version angelegt.", exception);
            if (exception is IOException) throw new SnapshotSourceException($"Das Archiv konnte nicht vollständig gelesen werden: {FileErrors.Explain(exception)}.", exception);
            throw;
        }
    }

    public async IAsyncEnumerable<SourceEntry> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        using var command = Command(_entries, null, """
            SELECT e.line, e.error, e.linked, t.line, t.position FROM entry e LEFT JOIN entry t ON t.folder=e.target_folder AND t.name=e.target_name
            WHERE e.selected=1 ORDER BY e.folder, e.name;
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = Decode((byte[])reader[0]);
            var error = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (!reader.IsDBNull(3))
            {
                // Another name of the same file: everything but the name is that of the first one.
                var target = Decode((byte[])reader[3]);
                if (reader.GetInt64(4) == NoContent) error ??= "Harter Link auf eine Datei, die nicht ausgewählt ist";
                entry = target with { Folder = entry.Folder, Name = entry.Name, Device = LinkDevice, FileId = LinkId(target.Path) };
            }
            else if (reader.GetInt64(2) != 0) entry = entry with { Device = LinkDevice, FileId = LinkId(entry.Path) };
            yield return new SourceEntry(entry, error);
        }
    }

    public Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        var (position, length) = Find(entry.Folder, entry.Name);
        if (position == NoContent) throw new FileNotFoundException("nicht vorhanden", entry.Path);
        return Task.FromResult<Stream>(new Section(_content, position, length));
    }

    /// <summary>Nothing changes in an archive.</summary>
    public Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken) => Task.FromResult<ManifestEntry?>(entry);

    private (long Position, long Length) Find(string folder, string name)
    {
        Set(_find, SortKey(folder), SortKey(name));
        using var reader = _find.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : (NoContent, 0);
    }

    private static ulong LinkId(string path) => BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(path))) | 1;

    /// <summary>
    /// A form of a folder or name that SQLite, which compares bytes, sorts like <see cref="ManifestOrder"/>: characters as two bytes, "/" before all others
    /// (as zero, which no name contains).
    /// </summary>
    internal static byte[] SortKey(string text)
    {
        var key = new byte[text.Length * 2];
        for (var index = 0; index < text.Length; index++)
            if (text[index] != '/') BinaryPrimitives.WriteUInt16BigEndian(key.AsSpan(index * 2), text[index]);
        return key;
    }

    private static byte[] Encode(ManifestEntry entry)
    {
        var line = new ArrayBufferWriter<byte>(256);
        ManifestCodec.Write(line, entry);
        return line.WrittenSpan.ToArray();
    }

    private static ManifestEntry Decode(byte[] line) => ManifestCodec.Read(line)[0];

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string text, params string[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        foreach (var name in parameters) command.Parameters.Add(new SqliteParameter { ParameterName = name });
        return command;
    }

    private static void Set(SqliteCommand command, params object?[] values)
    {
        for (var index = 0; index < values.Length; index++) command.Parameters[index].Value = values[index] ?? DBNull.Value;
    }

    private static void Remove(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* emptied at the next start */ }
    }

    public async ValueTask DisposeAsync()
    {
        _find.Dispose();
        _entries.Dispose();
        if (_ownsContent) await _content.DisposeAsync();
        Remove(_folder);
    }

    /// <summary>Goes through the archive once.</summary>
    private sealed class Importer(SqliteConnection connection, SqliteTransaction transaction, Stream? spool, IReadOnlyList<string> selection, string topFolder)
    {
        private readonly SqliteCommand _insert = Command(connection, transaction,
            "INSERT OR REPLACE INTO entry(folder, name, line, position, length, selected, target_folder, target_name, error) VALUES($folder, $name, $line, $position, $length, $selected, $targetFolder, $targetName, $error);",
            "$folder", "$name", "$line", "$position", "$length", "$selected", "$targetFolder", "$targetName", "$error");
        private readonly SqliteCommand _insertFolder = Command(connection, transaction, "INSERT OR IGNORE INTO entry(folder, name, line, selected) VALUES($folder, $name, $line, 1);", "$folder", "$name", "$line");
        private readonly SqliteCommand _target = Command(connection, transaction, "SELECT line, target_folder, target_name FROM entry WHERE folder=$folder AND name=$name;", "$folder", "$name");
        private readonly SqliteCommand _link = Command(connection, transaction, "UPDATE entry SET linked=1 WHERE folder=$folder AND name=$name;", "$folder", "$name");
        private readonly byte[] _buffer = new byte[1024 * 1024];
        private string _knownFolder = "";

        public async Task RunAsync(Stream tar, CancellationToken cancellationToken)
        {
            using var insert = _insert;
            using var insertFolder = _insertFolder;
            using var target = _target;
            using var link = _link;
            var start = tar.CanSeek ? tar.Position : 0;
            var reader = new TarItemReader(tar);
            while (await reader.ReadNextAsync(cancellationToken) is { } item)
            {
                var path = Normalize(item.Name);
                if (path.Length == 0 || IsOfOldMethod(path, item.Type)) continue;
                var isSelected = SourceSelection.Includes(path, selection);
                var leads = !isSelected && item.Type == TarItem.Folder && selection.Any(selected => selected.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase));
                if (!isSelected && !leads && !item.HasData) continue;
                await AddAsync(reader, item, path, isSelected || leads, start, cancellationToken);
            }
            if (spool is not null) await spool.FlushAsync(cancellationToken);
            foreach (var selected in selection) AddMissing(selected);
        }

        private async Task AddAsync(TarItemReader reader, TarItem item, string path, bool isSelected, long start, CancellationToken cancellationToken)
        {
            var (folder, name) = ManifestOrder.Split(path);
            var entry = new ManifestEntry
            {
                Folder = folder,
                Name = name,
                Type = item.Type switch
                {
                    TarItem.Folder => EntryType.Folder,
                    TarItem.SymbolicLink => EntryType.SymbolicLink,
                    TarItem.Pipe => EntryType.Pipe,
                    TarItem.CharacterDevice or TarItem.BlockDevice => EntryType.Device,
                    _ => EntryType.File
                },
                Size = item.HasData ? item.Size : 0,
                Modified = item.Modified,
                Mode = item.Type switch
                {
                    TarItem.CharacterDevice => item.Mode | LinuxFileStatus.CharacterDevice,
                    TarItem.BlockDevice => item.Mode | LinuxFileStatus.BlockDevice,
                    _ => item.Mode
                },
                UserId = item.UserId,
                GroupId = item.GroupId,
                Link = item.Type == TarItem.SymbolicLink ? item.Link : null,
                Device = item.Type is TarItem.CharacterDevice or TarItem.BlockDevice ? (long)item.Major << 32 | item.Minor : null,
                ExtendedAttributes = item.Attributes
            };
            var error = !item.IsNameText ? "Der Name ist kein gültiger Text (UTF-8) und muss geändert werden" : item.IsSparse ? "Diese Form von Dateien mit Lücken kann MatBu im Archiv nicht lesen" : null;
            byte[]? targetFolder = null, targetName = null;
            if (item.Type == TarItem.HardLink)
            {
                (targetFolder, targetName) = Resolve(Normalize(item.Link));
                if (targetFolder is null) error = $"Harter Link auf „{item.Link}“, das im Archiv fehlt";
            }

            var position = NoContent;
            if (item.HasData && error is null)
            {
                if (spool is null) position = start + reader.Position;
                else if (isSelected)
                {
                    position = spool.Position;
                    int read;
                    while ((read = await reader.ReadDataAsync(_buffer, cancellationToken)) > 0) await spool.WriteAsync(_buffer.AsMemory(0, read), cancellationToken);
                }
            }
            if (isSelected) AddFolders(folder);
            Set(_insert, SortKey(folder), SortKey(name), Encode(entry), position, entry.Size, isSelected ? 1 : 0, targetFolder, targetName, error);
            _insert.ExecuteNonQuery();
        }

        /// <summary>The file a hard link belongs to; a link to a link leads to the same one.</summary>
        private (byte[]? Folder, byte[]? Name) Resolve(string path)
        {
            var (folder, name) = ManifestOrder.Split(path);
            byte[] targetFolder = SortKey(folder), targetName = SortKey(name);
            Set(_target, targetFolder, targetName);
            using (var reader = _target.ExecuteReader())
            {
                if (!reader.Read()) return (null, null);
                if (!reader.IsDBNull(1)) (targetFolder, targetName) = ((byte[])reader[1], (byte[])reader[2]);
                else if (Decode((byte[])reader[0]).Type != EntryType.File) return (null, null);
            }
            Set(_link, targetFolder, targetName);
            _link.ExecuteNonQuery();
            return (targetFolder, targetName);
        }

        /// <summary>An archive need not name the folders its files lie in. An entry of its own that comes later replaces the one made here.</summary>
        private void AddFolders(string folder)
        {
            if (folder == _knownFolder) return;
            _knownFolder = folder;
            for (var path = folder; path.Length > 0;)
            {
                var (parent, name) = ManifestOrder.Split(path);
                Set(_insertFolder, SortKey(parent), SortKey(name), Encode(new ManifestEntry { Folder = parent, Name = name, Type = EntryType.Folder }));
                _insertFolder.ExecuteNonQuery();
                path = parent;
            }
        }

        /// <summary>The first part of a selected path that is not in the archive carries the error, so the last version of it is kept.</summary>
        private void AddMissing(string selected)
        {
            for (var end = selected.IndexOf('/'); ; end = selected.IndexOf('/', end + 1))
            {
                var path = end < 0 ? selected : selected[..end];
                // The selection does not distinguish upper and lower case, the archive does.
                if (!Exists(path))
                {
                    var (folder, name) = ManifestOrder.Split(path);
                    Set(_insert, SortKey(folder), SortKey(name), Encode(new ManifestEntry { Folder = folder, Name = name }), NoContent, 0, 1, null, null, "Der ausgewählte Pfad ist nicht da");
                    _insert.ExecuteNonQuery();
                    return;
                }
                if (end < 0) return;
            }

            bool Exists(string path)
            {
                var (folder, name) = ManifestOrder.Split(path);
                Set(_target, SortKey(folder), SortKey(name));
                using (var reader = _target.ExecuteReader())
                    if (reader.Read()) return true;
                using var command = Command(connection, transaction, "SELECT line FROM entry WHERE selected=1;");
                using var all = command.ExecuteReader();
                while (all.Read())
                    if (Decode((byte[])all[0]).Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        private string Normalize(string name)
        {
            var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != ".").ToList();
            if (parts.Contains("..") || name.Contains('\0')) throw new InvalidDataException($"Das Archiv enthält den ungültigen Pfad „{name}“.");
            if (topFolder.Length > 0 && parts.Count > 0 && parts[0] == topFolder) parts.RemoveAt(0);
            return string.Join('/', parts);
        }

        private static bool IsOfOldMethod(string path, char type)
        {
            var parts = path.Split('/');
            return (type == TarItem.Folder ? parts : parts[..^1]).Contains(OldMethodFolder, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>A part of the content. Only one is read at a time.</summary>
    private sealed class Section(Stream content, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = (int)Math.Clamp(length - _position, 0, buffer.Length);
            if (count == 0) return 0;
            if (content.Position != start + _position) content.Position = start + _position;
            var read = await content.ReadAsync(buffer[..count], cancellationToken);
            if (read == 0) throw new EndOfStreamException("Der Zwischenspeicher des Archivs ist kürzer als erwartet.");
            _position += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
