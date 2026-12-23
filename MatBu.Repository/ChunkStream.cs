namespace MatBu.Services.Repository;

/// <summary>The content of a file as a stream for a download; ends the session it reads from when it is closed.</summary>
public sealed class ChunkStream(IAsyncEnumerable<ReadOnlyMemory<byte>> content, long length, IAsyncDisposable? owned = null) : Stream
{
    private readonly IAsyncEnumerator<ReadOnlyMemory<byte>> _content = content.GetAsyncEnumerator();
    private ReadOnlyMemory<byte> _rest;
    private long _position;
    private bool _closed;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        while (_rest.Length == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _content.MoveNextAsync())
            {
                // A download that is shorter than announced must not look complete.
                return _position == length ? 0 : throw new RepositoryDamagedException("Der gespeicherten Datei fehlt ein Teil ihres Inhalts.");
            }
            _rest = _content.Current;
        }
        var count = Math.Min(buffer.Length, _rest.Length);
        _rest[..count].CopyTo(buffer);
        _rest = _rest[count..];
        _position += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        await _content.DisposeAsync();
        if (owned is not null) await owned.DisposeAsync();
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
