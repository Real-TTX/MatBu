using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace MatBu.Services.Repository;

/// <summary>A Docker volume, listed folder by folder; only files that changed are read, one by one, and nothing is copied to this computer first.</summary>
public sealed class DockerVolumeSource(DockerVolumes volumes, string volume, IReadOnlyList<string> selection, SnapshotSourceInfo info) : FolderTreeSource(selection, info)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly ConcurrentBag<VolumeShell> _idle = [];
    // The state of files whose last byte was just read.
    private readonly ConcurrentDictionary<string, string> _justRead = [];

    protected override async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (!await DockerAsync(() => volumes.ExistsAsync(volume, cancellationToken), cancellationToken)) throw new SnapshotSourceException($"Das Docker-Volume „{volume}“ gibt es nicht (mehr).");
        _idle.Add(await RentAsync(cancellationToken));
    }

    /// <summary>Whatever goes wrong with Docker itself is the end of the run. What the commands in the container report concerns a single entry and does not come this way.</summary>
    private async Task<T> DockerAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        try { return await action(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new SnapshotSourceException($"Das Docker-Volume „{volume}“ kann nicht gelesen werden: {ex.Message}", ex);
        }
    }

    private async Task<VolumeShell> RentAsync(CancellationToken cancellationToken) =>
        _idle.TryTake(out var shell) ? shell : await DockerAsync(() => volumes.OpenShellAsync(volume, cancellationToken), cancellationToken);

    /// <summary>A shell with an unfinished answer is closed: reading the rest of a large file could take hours.</summary>
    private async ValueTask ReturnAsync(VolumeShell shell)
    {
        if (shell.IsReady) _idle.Add(shell);
        else await shell.DisposeAsync();
    }

    private async Task<(VolumeAnswer Answer, byte[] Output)> AskAsync(char command, string path, Action<string>? separator, CancellationToken cancellationToken)
    {
        var shell = await RentAsync(cancellationToken);
        try
        {
            separator?.Invoke(shell.Separator);
            var output = await DockerAsync(async () =>
            {
                await shell.AskAsync(command, path, cancellationToken);
                return await shell.ReadAllAsync(cancellationToken);
            }, cancellationToken);
            return (shell.Answer, output);
        }
        finally { await ReturnAsync(shell); }
    }

    protected override async Task<List<ListedEntry>> ListAsync(string folder, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var mark = "";
            var (answer, output) = await AskAsync('L', folder, value => mark = value, cancellationToken);
            if (answer.Code != 0)
            {
                // Something disappeared while it was listed (then a second look is complete), the folder itself is gone, or it really cannot be read.
                var self = await StateAsync(folder, cancellationToken);
                if (self is null) throw new DirectoryNotFoundException(folder);
                if (attempt < 3) continue;
                throw new IOException(answer.Error);
            }
            var result = new List<ListedEntry>();
            foreach (var item in Split(output, Encoding.ASCII.GetBytes(mark)))
            {
                var entry = await DescribeAsync(folder, item, cancellationToken);
                if (entry is not null) result.Add(new ListedEntry(entry.Entry.Name, entry));
            }
            return result;
        }
    }

    private static IEnumerable<byte[]> Split(byte[] output, byte[] mark)
    {
        var start = mark.Length;
        while (start < output.Length)
        {
            var next = output.AsSpan(start).IndexOf(mark);
            var end = next < 0 ? output.Length : start + next;
            // Without the line feed that "stat" writes after each entry.
            yield return output[start..(end - 1)];
            start = end + mark.Length;
        }
    }

    private async Task<SourceEntry?> DescribeAsync(string folder, byte[] item, CancellationToken cancellationToken)
    {
        // State, two times, and the rest is the path as the container sees it.
        var third = item.AsSpan().IndexOf((byte)'|');
        third += 1 + item.AsSpan(third + 1).IndexOf((byte)'|');
        third += 1 + item.AsSpan(third + 1).IndexOf((byte)'|');
        var status = Parse(Encoding.ASCII.GetString(item, 0, third));
        var bytes = item.AsMemory(third + 1);
        bytes = bytes[(bytes.Span.LastIndexOf((byte)'/') + 1)..];
        string name;
        try { name = StrictUtf8.GetString(bytes.Span); }
        catch (DecoderFallbackException)
        {
            return new SourceEntry(new ManifestEntry { Folder = folder, Name = Encoding.UTF8.GetString(bytes.Span) }, "Der Name ist kein gültiger Text (UTF-8) und muss geändert werden");
        }
        if (Describe(folder, name, status) is not { } entry) return null;
        if (entry.Type != EntryType.SymbolicLink) return new SourceEntry(entry);
        var (answer, target) = await AskAsync('K', entry.Path, null, cancellationToken);
        if (answer.Code != 0) return answer.IsNotFound ? null : new SourceEntry(entry, answer.Error);
        try { return new SourceEntry(entry with { Link = StrictUtf8.GetString(target) }); }
        catch (DecoderFallbackException) { return new SourceEntry(entry, "Das Ziel des Links ist kein gültiges UTF-8"); }
    }

    private static ManifestEntry? Describe(string folder, string name, LinuxFileStatus status)
    {
        var type = status.Type switch
        {
            LinuxFileStatus.Folder => EntryType.Folder,
            LinuxFileStatus.RegularFile => EntryType.File,
            LinuxFileStatus.SymbolicLink => EntryType.SymbolicLink,
            LinuxFileStatus.Pipe => EntryType.Pipe,
            LinuxFileStatus.BlockDevice or LinuxFileStatus.CharacterDevice => EntryType.Device,
            _ => (EntryType?)null
        };
        // A socket only means something to the program that has it open.
        if (type is null) return null;
        return new ManifestEntry
        {
            Folder = folder,
            Name = name,
            Type = type.Value,
            Size = type == EntryType.File ? status.Size : 0,
            Modified = status.Modified,
            Changed = status.Changed,
            FileId = status.Inode,
            Mode = type == EntryType.Device ? status.Mode : status.Permissions,
            UserId = status.UserId,
            GroupId = status.GroupId,
            Device = type == EntryType.Device ? status.SpecialDevice : type == EntryType.File && status.LinkCount > 1 ? status.Device : null
        };
    }

    /// <summary>"mode size device inode links user group major minor|modified|changed", the first and the last two numbers in hexadecimal.</summary>
    internal static LinuxFileStatus Parse(string state)
    {
        var parts = state.Split('|');
        var numbers = parts[0].Split(' ');
        long Decimal(int index) => long.Parse(numbers[index], CultureInfo.InvariantCulture);
        long Hex(int index) => long.Parse(numbers[index], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new LinuxFileStatus((int)Hex(0), (uint)Decimal(4), (uint)Decimal(5), (uint)Decimal(6), ulong.Parse(numbers[3], CultureInfo.InvariantCulture), Decimal(1),
            Time(parts[1]), Time(parts[2]), Decimal(2), Hex(7) << 32 | Hex(8));
    }

    /// <summary>"2026-12-22 02:02:10.541874197 +0000"</summary>
    private static long Time(string value)
    {
        var parts = value.Split(' ', '.');
        var seconds = DateTimeOffset.ParseExact($"{parts[0]} {parts[1]} {parts[^1]}", "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None).ToUnixTimeSeconds();
        return FileTimes.FromSeconds(seconds, parts.Length > 3 ? long.Parse(parts[2].PadRight(9, '0'), CultureInfo.InvariantCulture) : 0);
    }

    private async Task<LinuxFileStatus?> StateAsync(string path, CancellationToken cancellationToken)
    {
        var (answer, _) = await AskAsync('S', path, null, cancellationToken);
        return answer.Code == 0 ? Parse(answer.State) : answer.IsNotFound ? null : throw new IOException(answer.Error);
    }

    public override async Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        var status = _justRead.TryRemove(entry.Path, out var state) ? Parse(state) : await StateAsync(entry.Path, cancellationToken);
        return status is { } found ? Describe(entry.Folder, entry.Name, found) : null;
    }

    protected override async Task<bool> IsRepositoryAsync(string path, CancellationToken cancellationToken) =>
        await StateAsync(path + "/repository.json", cancellationToken) is { Type: LinuxFileStatus.RegularFile };

    public override async Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        _justRead.TryRemove(entry.Path, out _);
        var shell = await RentAsync(cancellationToken);
        await DockerAsync(async () => { await shell.AskAsync('R', entry.Path, cancellationToken); return true; }, cancellationToken);
        return new VolumeFileStream(this, shell, entry);
    }

    public override async ValueTask DisposeAsync()
    {
        while (_idle.TryTake(out var shell)) await shell.DisposeAsync();
    }

    /// <summary>
    /// The content up to the size the file had in the listing. What was appended since then is read over (as long as it is little), because the state after the last
    /// byte follows it.
    /// </summary>
    private sealed class VolumeFileStream(DockerVolumeSource source, VolumeShell shell, ManifestEntry entry) : Stream
    {
        private const long MaximumExtra = 16 * 1024 * 1024;
        private ReadOnlyMemory<byte> _piece;
        private long _position;
        private bool _ended, _closed;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0 || _ended) return 0;
            if (_piece.Length == 0 && _position < entry.Size) _piece = await NextAsync(cancellationToken);
            var count = (int)Math.Min(Math.Min(buffer.Length, _piece.Length), entry.Size - _position);
            if (count > 0)
            {
                _piece[..count].CopyTo(buffer);
                _piece = _piece[count..];
                _position += count;
                return count;
            }
            _ended = true;
            for (long extra = 0; !shell.IsReady && extra < MaximumExtra;) extra += (await NextAsync(cancellationToken)).Length;
            // One that grows this fast has changed in any case; it is asked for its state again.
            if (!shell.IsReady) return 0;
            if (shell.Answer.Code != 0) throw shell.Answer.IsNotFound ? new FileNotFoundException(shell.Answer.Error, entry.Path) : new IOException(shell.Answer.Error);
            if (shell.Answer.State.Length > 0) source._justRead[entry.Path] = shell.Answer.State;
            return 0;
        }

        private Task<ReadOnlyMemory<byte>> NextAsync(CancellationToken cancellationToken) => source.DockerAsync(() => shell.ReadAsync(cancellationToken).AsTask(), cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            if (!_closed)
            {
                _closed = true;
                await source.ReturnAsync(shell);
            }
            await base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed) DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
