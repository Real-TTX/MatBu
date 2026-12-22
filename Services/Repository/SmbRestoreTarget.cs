namespace MatBu.Services.Repository;

/// <summary>
/// Writes restored files to a share. A file goes to a name of its own, is read back block by block and compared, and only then takes its place. A file that already has
/// the right content is only read. What a share cannot hold (links, owners and rights of Linux) is named in <see cref="Notes"/>.
/// </summary>
public sealed class SmbRestoreTarget(SmbClientService smb, string location, string folderName, (string Username, string Password)? credential) : IRestoreTarget, IRestoreTargetDetails
{
    private const int PieceLength = 4 * 1024 * 1024;
    private const int SavedAttributes = 1 | 2 | 4 | 32; // read-only, hidden, system, archive
    private readonly SmbFolderCache _folders = SmbClientService.FoldersOf(location);
    private readonly List<ManifestEntry> _written = [];
    // The names of the current folder, and the entries whose name was taken there already (with the one that has it).
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _taken = new(StringComparer.Ordinal);
    private string? _folder;
    private long _links;

    private SmbClientService Smb => smb;
    private string Location => location;
    private (string Username, string Password)? Credential => credential;

    public int Parallelism => 4;
    public Action<ManifestEntry, long>? Advanced { get; set; }
    public IReadOnlyList<string> Notes => _links == 0 ? [] : [$"{_links:N0} symbolische Links, Pipes oder Geräte wurden ausgelassen: Eine Freigabe kann sie nicht aufnehmen."];

    /// <summary>Without its target there is no point in going on; an error of one file is only that.</summary>
    private static async Task<T> AskAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (SmbOperationException ex) when (ex.IsFull || ex.IsTransient && !ex.IsLocked) { throw new RestoreTargetException(ex.Message, ex); }
    }

    private string PathOf(ManifestEntry entry)
    {
        RestoreContent.EnsureSafe(entry.Path, forWindows: true);
        return folderName + "/" + entry.Path;
    }

    /// <summary>
    /// A share takes "Bild.jpg" and "bild.jpg" for the same file; the second must not replace the first. Which one is the first follows from the order of the version,
    /// so it is the same one when a restore is repeated.
    /// </summary>
    public void Starting(ManifestEntry entry)
    {
        // Links are left out here and take nobody's place.
        if (entry.Type is EntryType.SymbolicLink or EntryType.Pipe or EntryType.Device) return;
        // The entries come folder by folder.
        if (_folder != entry.Folder)
        {
            _names.Clear();
            _folder = entry.Folder;
        }
        if (!_names.TryAdd(entry.Name, entry.Name) && _names[entry.Name] != entry.Name) _taken[entry.Path] = _names[entry.Name];
    }

    private void EnsureOwnName(ManifestEntry entry)
    {
        if (_taken.TryGetValue(entry.Path, out var first))
            throw new IOException($"Neben „{first}“ ist auf einer Freigabe kein Platz für diesen Namen, weil sie Groß- und Kleinschreibung nicht unterscheidet");
    }

    public async Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        var path = PathOf(entry);
        EnsureOwnName(entry);
        await AskAsync(() => smb.EnsureTargetFolderAsync(location, path, _folders, credential, cancellationToken));
        _written.Add(entry with { Content = [], Lists = [], ExtendedAttributes = null });
    }

    public async Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken)
    {
        var path = PathOf(entry);
        EnsureOwnName(entry);
        Action<long>? advanced = Advanced is { } report ? position => report(entry, position) : null;
        var existing = await AskAsync(() => smb.FindSourceAsync(location, path, credential, cancellationToken));
        if (existing is { IsFolder: false } file && file.Size == entry.Size && await RestoreContent.IsSameAsync(entry, reader, new PieceReader(this, path, entry.Size).ReadAsync, advanced, cancellationToken))
        {
            await AskAsync(() => smb.SetTargetStateAsync(location, path, false, entry.Modified, Attributes(entry), credential, cancellationToken));
            return true;
        }

        var partial = $"{path}.{Guid.NewGuid().ToString("N")[..8]}.partial";
        var (writing, readingBack) = RestoreContent.InHalves(entry.Size, advanced);
        try
        {
            await WriteAsync(partial, entry, reader, writing, cancellationToken);
            if (!await RestoreContent.IsSameAsync(entry, reader, new PieceReader(this, partial, entry.Size).ReadAsync, readingBack, cancellationToken)) throw new IOException("Die Datei kam nicht so auf der Freigabe an, wie sie geschrieben wurde");
            await AskAsync(() => smb.FinishTargetAsync(location, partial, path, entry.Modified, Attributes(entry), credential, cancellationToken));
            return false;
        }
        catch
        {
            try { await smb.DeleteFileAsync(location, partial, credential, CancellationToken.None, repeats: 0); }
            catch (IOException) { /* the message of what went wrong is the one that counts */ }
            throw;
        }
    }

    private static int Attributes(ManifestEntry entry) => (entry.Attributes ?? 0) & SavedAttributes;

    private async Task WriteAsync(string partial, ManifestEntry entry, RepositoryReader reader, Action<long>? advanced, CancellationToken cancellationToken)
    {
        var pieces = new List<ReadOnlyMemory<byte>>();
        long offset = 0, waiting = 0;
        await foreach (var content in reader.ReadFileAsync(entry, cancellationToken))
        {
            // The memory belongs to the reader only until the next block.
            pieces.Add(content.ToArray());
            waiting += content.Length;
            if (waiting >= PieceLength) await SendAsync(isLast: false);
        }
        await SendAsync(isLast: true);
        if (offset != entry.Size) throw new RepositoryDamagedException("Der gespeicherten Datei fehlt ein Teil ihres Inhalts.");

        async Task SendAsync(bool isLast)
        {
            var from = offset;
            await AskAsync(() => smb.WriteTargetAsync(location, partial, from, pieces, isLast, _folders, credential, cancellationToken));
            offset += waiting;
            advanced?.Invoke(offset);
            waiting = 0;
            pieces.Clear();
        }
    }

    /// <summary>Reads a file of the share from its start to its end in large requests, however short the pieces are that are asked for.</summary>
    private sealed class PieceReader(SmbRestoreTarget target, string path, long size)
    {
        private readonly byte[] _buffer = new byte[Math.Min(PieceLength, size)];
        private long _start;
        private int _length;

        public async ValueTask ReadAsync(long offset, Memory<byte> wanted, CancellationToken cancellationToken)
        {
            while (wanted.Length > 0)
            {
                if (offset < _start || offset >= _start + _length)
                {
                    var length = (int)Math.Min(_buffer.Length, size - offset);
                    (_start, _length) = (offset, (await AskAsync(() => target.Smb.ReadSourceAsync(target.Location, path, offset, _buffer.AsMemory(0, length), false, target.Credential, cancellationToken))).Count);
                    if (_length == 0)
                    {
                        // Became shorter meanwhile: zeros are not the content, and the comparison notices.
                        wanted.Span.Clear();
                        return;
                    }
                }
                var count = (int)Math.Min(wanted.Length, _start + _length - offset);
                _buffer.AsMemory((int)(offset - _start), count).CopyTo(wanted);
                wanted = wanted[count..];
                offset += count;
            }
        }
    }

    public Task WriteLinkAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        // A copy takes the place of a hard link.
        if (entry.Type == EntryType.HardLink) throw new NotSupportedException("Harte Links gibt es auf einer Freigabe nicht");
        _links++;
        return Task.CompletedTask;
    }

    /// <summary>The times of the folders, from the deepest up: writing into one changes its time.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        for (var index = _written.Count - 1; index >= 0; index--)
        {
            var entry = _written[index];
            // The time of a folder is not worth an error.
            try { await AskAsync(() => smb.SetTargetStateAsync(location, PathOf(entry), true, entry.Modified, Attributes(entry), credential, cancellationToken)); }
            catch (SmbOperationException) { }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
