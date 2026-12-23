using System.Collections.Concurrent;
using MatBu.Logic;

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
    private readonly RestoreNames _names = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _swept = new(StringComparer.Ordinal);
    private long _links;

    private SmbClientService Smb => smb;
    private string Location => location;
    private (string Username, string Password)? Credential => credential;

    public int Parallelism => 4;
    public Action<ManifestEntry, long>? Advanced { get; set; }
    public IReadOnlyList<string> Notes => _links == 0 ? [] : [$"{RunFormat.Count(_links)} symbolische Links, Pipes oder Geräte wurden ausgelassen: Eine Freigabe kann sie nicht aufnehmen."];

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

    public void Starting(ManifestEntry entry)
    {
        // Links are left out here and take nobody's place.
        if (entry.Type is not (EntryType.SymbolicLink or EntryType.Pipe or EntryType.Device)) _names.Add(entry);
    }

    public async Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        var path = PathOf(entry);
        _names.EnsureFree(entry);
        await AskAsync(() => smb.EnsureTargetFolderAsync(location, path, _folders, credential, cancellationToken));
        _written.Add(entry with { Content = [], Lists = [], ExtendedAttributes = null });
    }

    public async Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken)
    {
        var path = PathOf(entry);
        _names.EnsureFree(entry);
        await _swept.GetOrAdd(entry.Folder, folder => new Lazy<Task>(() => RemoveLeftoversAsync(folder, cancellationToken))).Value;
        Action<long>? advanced = Advanced is { } report ? position => report(entry, position) : null;
        var existing = await AskAsync(() => smb.FindSourceAsync(location, path, credential, cancellationToken));
        if (existing is { IsFolder: false } file && file.Size == entry.Size && await RestoreContent.IsSameAsync(entry, reader, new PieceReader(this, path, entry.Size).ReadAsync, advanced, cancellationToken))
        {
            await AskAsync(() => smb.SetTargetStateAsync(location, path, false, entry.Modified, Attributes(entry), credential, cancellationToken));
            return true;
        }

        var partial = PathOf(entry with { Name = RestoreContent.NewPartialName() });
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

    /// <summary>Half written files of a restore that was cut off, before this one writes its first file into the folder. They are only in the way, so an error here is none of the restore.</summary>
    private async Task RemoveLeftoversAsync(string folder, CancellationToken cancellationToken)
    {
        var path = folder.Length == 0 ? folderName : folderName + "/" + folder;
        List<SmbEntry>? entries;
        try { entries = await AskAsync(() => smb.ListSourceAsync(location, path, credential, cancellationToken)); }
        catch (SmbOperationException) { return; }
        foreach (var entry in entries?.Where(entry => !entry.IsFolder && RestoreContent.IsPartialName(entry.Name)) ?? [])
        {
            try { await smb.DeleteFileAsync(location, path + "/" + entry.Name, credential, cancellationToken, repeats: 0); }
            catch (SmbOperationException) { }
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
