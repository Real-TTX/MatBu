namespace MatBu.Services;

/// <summary>
/// A body on a line with a limit: reading waits after each piece and writing before it. Nothing is collected here; who sends is slowed down because nobody takes more
/// from the connection. While there is no limit everything goes through as it is.
/// </summary>
internal sealed class LimitedStream(Stream inner, LineBucket line, TimeSpan longestWait) : Stream
{
    private readonly long _started = line.Clock.GetTimestamp();
    private long _passed, _owed;
    private long? _endsSince;
    private TimeSpan _waited;
    private int _hasEnded;

    /// <summary>
    /// The whole body is held back no longer than this; the rest is let through at once. With a <see cref="BodyLength"/> it takes turns with everything else on the line
    /// until it needs all of it to be through in time; from then on it goes first.
    /// </summary>
    public TimeSpan? AtMost { get; init; }
    /// <summary>The same for its end: from the time when no more than <see cref="Unseen"/> of its <see cref="BodyLength"/> is left.</summary>
    public TimeSpan? AtTheEnd { get; init; }
    public long? BodyLength { get; init; }
    public long Unseen { get; init; }
    public bool BeginsAtOnce { get; init; }
    /// <summary>What was let through without waiting is waited for in <see cref="SettleAsync"/>. Otherwise everything after it on this line waits longer.</summary>
    public bool SettlesLater { get; init; }
    /// <summary>Once: the body is through (true), or its sender has given it up while it was mainly waiting for the limit (false); and after what time.</summary>
    public Action<bool, TimeSpan>? Ended { get; init; }
    public Action? Closed { get; init; }
    /// <summary>With every piece that has passed.</summary>
    public Action? Moved { get; init; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            var read = await inner.ReadAsync(line.IsLimited && buffer.Length > LineBucket.Piece ? buffer[..LineBucket.Piece] : buffer, cancellationToken);
            if (read > 0) Moved?.Invoke();
            await PassAsync(read, cancellationToken);
            if (read == 0 && buffer.Length > 0) End(isThrough: true);
            return read;
        }
        catch when (Ended is not null)
        {
            GiveUp();
            throw;
        }
    }

    /// <summary>Its sender does not send it any more. False: it has ended already, or this has nothing to do with the limit.</summary>
    public bool GiveUp() => _waited > line.Clock.GetElapsedTime(_started) / 2 && End(isThrough: false);

    private bool End(bool isThrough)
    {
        if (Interlocked.Exchange(ref _hasEnded, 1) != 0) return false;
        Ended?.Invoke(isThrough, line.Clock.GetElapsedTime(_started));
        return true;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        do
        {
            var piece = line.IsLimited && buffer.Length > LineBucket.Piece ? buffer[..LineBucket.Piece] : buffer;
            await PassAsync(piece.Length, cancellationToken);
            await inner.WriteAsync(piece, cancellationToken);
            Moved?.Invoke();
            buffer = buffer[piece.Length..];
        }
        while (buffer.Length > 0);
    }

    private async ValueTask PassAsync(int bytes, CancellationToken cancellationToken)
    {
        if (bytes == 0) return;
        var isFirst = _passed == 0;
        _passed += bytes;
        if (!line.IsLimited) return;
        var clock = line.Clock;
        var elapsed = clock.GetElapsedTime(_started);
        var atMost = BeginsAtOnce && isFirst ? TimeSpan.Zero : longestWait;
        var isUrgent = false;
        var rest = BodyLength - _passed;
        if (AtMost is { } whole) BeThroughIn(whole - elapsed);
        if (AtTheEnd is { } end && rest <= Unseen) BeThroughIn(end - clock.GetElapsedTime(_endsSince ??= clock.GetTimestamp()));
        var isLetThrough = await line.TakeAsync(bytes, atMost > TimeSpan.Zero ? atMost : TimeSpan.Zero, isUrgent, cancellationToken);
        _waited += clock.GetElapsedTime(_started) - elapsed;
        if (isLetThrough) return;
        if (SettlesLater) _owed += bytes;
        else line.Charge(bytes);

        void BeThroughIn(TimeSpan time)
        {
            if (time < atMost) atMost = time;
            // What cannot be through in time even with the whole line keeps taking turns: going first would only hold up the others.
            if (rest is { } more && line.TimeFor(more + bytes) is var needed && needed >= time && needed <= time * 1.5) isUrgent = true;
        }
    }

    /// <summary>Waits until the limit allows what was let through before.</summary>
    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        while (_owed > 0)
        {
            var bytes = (int)Math.Min(_owed, LineBucket.Piece);
            await line.TakeAsync(bytes, Timeout.InfiniteTimeSpan, cancellationToken: cancellationToken);
            _owed -= bytes;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    // The web server never has more than a megabyte, and with a limit the pieces are small.
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => base.CopyToAsync(destination, Math.Min(bufferSize, line.IsLimited ? 4 * LineBucket.Piece : 1024 * 1024), cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing) Closed?.Invoke();
        base.Dispose(disposing);
    }

    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
