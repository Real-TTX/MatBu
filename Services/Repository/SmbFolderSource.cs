using System.Collections.Concurrent;

namespace MatBu.Services.Repository;

/// <summary>A folder on a share, read without mounting it and without a copy on this computer.</summary>
public sealed class SmbFolderSource(SmbClientService smb, string location, (string Username, string Password)? credential, IReadOnlyList<string> selection, SnapshotSourceInfo info)
    : FolderTreeSource(selection, info)
{
    private const uint MountPoint = 0xA0000003, SymbolicLink = 0xA000000C;
    private const int ReadOnly = 1, Hidden = 2, System = 4, Archive = 32;
    // Longer than the rolling full read of a daily backup takes to get to every file.
    private static readonly TimeSpan OpenFileWindow = TimeSpan.FromDays(35);
    // Each of them costs minutes, and a server that is about to fail must not turn a whole source into warnings.
    private const int UndeliveredLimit = 20;

    // The folders above the current one, and those in them that were seen but not entered yet: a link on the server may lead back into one of them.
    private readonly Stack<(string Path, ulong Id, long Created)> _above = [];
    private readonly Dictionary<string, (ulong Id, long Created)> _ahead = [];
    // The state of files whose last byte was just read.
    private readonly ConcurrentDictionary<string, SmbEntry> _justRead = [];
    // What the server gave no answer for since it delivered the content of a file the last time.
    private readonly ConcurrentDictionary<string, bool> _undelivered = [];
    private bool _isSamba;

    protected override async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _above.Clear();
        _ahead.Clear();
        _undelivered.Clear();
        if (!await AskAsync(() => smb.FolderExistsAsync(location, credential, cancellationToken))) throw Missing();
        _isSamba = await smb.IsSambaAsync(location, credential, cancellationToken);
    }

    private SnapshotSourceException Missing() => new($"Die Quelle „{location}“ ist nicht da. Gibt es den Ordner auf der Freigabe noch, und ist der Datenträger am Server eingehängt?");

    /// <summary>
    /// A server that does not answer any more is the end of the run: its files are not deleted. What it refuses concerns the one entry - unless it is the whole source.
    /// </summary>
    private async Task<T> AskAsync<T>(Func<Task<T>> question)
    {
        try { return await question(); }
        catch (SmbOperationException ex) when (ex.IsTransient) { throw new SnapshotSourceException($"Die Quelle „{location}“ antwortet nicht mehr: {ex.Message}", ex); }
    }

    /// <summary>
    /// For a single file or subfolder. A server that still answers for the source itself has a problem with this one only (a damaged sector, a slow archive), and that must
    /// not end every run at the same place. It is asked for once more first: the server may have been away for just as long as all tries took.
    /// </summary>
    private async Task<T> AskAboutAsync<T>(string path, Func<Task<T>> question, CancellationToken cancellationToken)
    {
        for (var isRepeat = false; ; isRepeat = true)
        {
            try { return await question(); }
            catch (SmbOperationException ex) when (ex.IsTransient)
            {
                if (!await AskAsync(() => smb.FolderExistsAsync(location, credential, cancellationToken))) throw Missing();
                if (!isRepeat) continue;
                _undelivered[path] = true;
                if (_undelivered.Count >= UndeliveredLimit) throw new SnapshotSourceException($"Die Quelle „{location}“ liefert keine Dateien mehr: {ex.Message}", ex);
                throw new IOException("Lesefehler: Der Server antwortet dafür nicht", ex);
            }
        }
    }

    protected override async Task<List<ListedEntry>> ListAsync(string folder, CancellationToken cancellationToken)
    {
        Enter(folder);
        Task<List<SmbEntry>?> AskForList() => smb.ListSourceAsync(location, folder, credential, cancellationToken);
        var found = await (folder.Length == 0 ? AskAsync(AskForList) : AskAboutAsync(folder, AskForList, cancellationToken));
        if (found is null)
        {
            // Deleted - or the disk of the server was taken away; then the folder of the source itself is empty or gone as well.
            if (folder.Length > 0 && await AskAsync(() => smb.ListSourceAsync(location, "", credential, cancellationToken)) is { Count: > 0 }) throw new DirectoryNotFoundException(folder);
            throw Missing();
        }

        // Windows writes size and times of a file into its folder when the file is closed. While a program has it open, only a question about the file itself brings the
        // real ones, and that costs three requests. So it is asked for files that were closed within the last weeks; an older one that was opened since then is found by
        // the rolling full read, and from then on in every run, because the version has its real state and the listing another one.
        var recent = _isSamba ? long.MaxValue : FileTimes.From(DateTime.UtcNow - OpenFileWindow);
        var result = new List<ListedEntry>(found.Count);
        foreach (var item in found)
        {
            var entry = Describe(folder, item);
            string? error = null;
            if (item.IsFolder && item.ReparseTag is MountPoint or SymbolicLink) error = "Verknüpfung auf einen anderen Ordner, ihr Inhalt wird nicht gesichert";
            else if (item.IsFolder && item.Id != 0) _ahead[entry.Path] = (item.Id, item.Created);
            else if (item.ReparseTag == SymbolicLink) error = "Verknüpfung auf eine andere Datei, wird nicht gesichert";
            var mayBeOpen = !item.IsFolder && error is null && item.Modified >= recent;
            result.Add(new ListedEntry(item.Name, mayBeOpen ? null : new SourceEntry(entry, error)));
        }
        return result;
    }

    protected override async ValueTask<SourceEntry?> DescribeAsync(string folder, string name, CancellationToken cancellationToken)
    {
        var entry = new ManifestEntry { Folder = folder, Name = name };
        try { return await GetAsync(entry, cancellationToken) is { } found ? new SourceEntry(found) : null; }
        catch (Exception ex) when (IsLocal(ex, cancellationToken)) { return new SourceEntry(entry, FileErrors.Explain(ex)); }
    }

    private void Enter(string folder)
    {
        while (_above.TryPeek(out var top) && !ManifestOrder.IsWithin(folder, top.Path)) _above.Pop();
        if (!_ahead.Remove(folder, out var self)) return;
        if (_above.Any(item => item.Id == self.Id && item.Created == self.Created)) throw new IOException("Verknüpfung, die in einen Ordner über ihr zurückführt");
        _above.Push((folder, self.Id, self.Created));
    }

    private static ManifestEntry Describe(string folder, SmbEntry item) => new()
    {
        Folder = folder,
        Name = item.Name,
        Type = item.IsFolder ? EntryType.Folder : EntryType.File,
        Size = item.Size,
        Modified = item.Modified,
        Changed = item.Changed,
        Attributes = item.Attributes & (ReadOnly | Hidden | System | Archive)
    };

    public override async Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        if (!_justRead.TryRemove(entry.Path, out var state))
        {
            if (await AskAboutAsync(entry.Path, () => smb.FindSourceAsync(location, entry.Path, credential, cancellationToken), cancellationToken) is not { } found) return null;
            state = found;
        }
        return Describe(entry.Folder, state with { Name = entry.Name });
    }

    public override Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        _justRead.TryRemove(entry.Path, out _);
        return Task.FromResult<Stream>(new SmbSourceStream(entry.Size, async (offset, buffer, isLast, stop) =>
        {
            var (count, state) = await AskAboutAsync(entry.Path, () => smb.ReadSourceAsync(location, entry.Path, offset, buffer, isLast, credential, stop), stop);
            _undelivered.Clear();
            if (state is { } last) _justRead[entry.Path] = last;
            return count;
        }));
    }

    protected override Task<bool> IsRepositoryAsync(string path, CancellationToken cancellationToken) => AskAsync(async () =>
        await smb.FindSourceAsync(location, path + "/" + "repository.json", credential, cancellationToken) is { IsFolder: false });

    /// <summary>
    /// The content of a file up to the size it had in the listing; whether it has changed since shows its state afterwards. Two pieces are on their way at any time,
    /// over connections of their own, because one request after the other leaves a fast line idle. The place to begin at can be set before the first piece.
    /// </summary>
    private sealed class SmbSourceStream(long length, Func<long, Memory<byte>, bool, CancellationToken, Task<int>> read) : Stream
    {
        private const int PieceLength = 4 * 1024 * 1024;
        private const int Ahead = 2;
        private readonly Queue<(byte[] Buffer, Task<int> Work)> _pieces = [];
        private readonly CancellationTokenSource _stop = new();
        private long _asked;
        private long _position;
        private byte[] _current = [];
        private int _from, _count;
        private bool _askedLast, _ended;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            while (_from == _count)
            {
                if (_ended) return 0;
                Ask();
                if (!_pieces.TryPeek(out var piece)) return 0;
                _count = await piece.Work.WaitAsync(cancellationToken);
                _pieces.Dequeue();
                (_current, _from) = (piece.Buffer, 0);
                // Shorter than it was (what follows does not exist any more), or nothing left from the start.
                _ended = _count < piece.Buffer.Length || piece.Buffer.Length == 0;
            }
            var count = Math.Min(buffer.Length, _count - _from);
            _current.AsMemory(_from, count).CopyTo(buffer);
            _from += count;
            _position += count;
            return count;
        }

        private void Ask()
        {
            // An empty file is asked for as well: it may be locked, or gone. So is one that is begun at its end, because of its state.
            while (_pieces.Count < Ahead && !_askedLast)
            {
                var buffer = new byte[Math.Min(PieceLength, length - _asked)];
                var (offset, isLast) = (_asked, _asked + buffer.Length == length);
                // The state after the last byte only counts when everything before it has arrived, so the last piece waits for the others.
                var before = isLast ? _pieces.Select(item => (Task)item.Work).ToArray() : [];
                _pieces.Enqueue((buffer, Run()));
                _asked += buffer.Length;
                _askedLast = isLast;

                async Task<int> Run()
                {
                    if (before.Length > 0) await Task.WhenAll(before);
                    return await read(offset, buffer, isLast, _stop.Token);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_stop.IsCancellationRequested)
            {
                _stop.Cancel();
                // Whoever stops in the middle does not hear about the errors of what was still on its way.
                foreach (var (_, work) in _pieces) _ = work.ContinueWith(task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                _pieces.Clear();
            }
            base.Dispose(disposing);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => _asked == 0;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => _asked = _position = CanSeek && value >= 0 && value <= length ? value : throw new NotSupportedException();
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
