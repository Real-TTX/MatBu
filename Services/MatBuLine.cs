using System.Net.Sockets;

namespace MatBu.Services;

/// <summary>
/// The connections between two MatBu. A line that is gone without a word (a router that reconnected, a cable) looks like one on which nothing happens; here it is
/// noticed within about half a minute, and one that is only slow is left alone.
/// </summary>
internal static class MatBuLine
{
    /// <summary>How long a poll and any other small request may take in all; the other side answers them at once.</summary>
    public static readonly TimeSpan SmallRequest = TimeSpan.FromSeconds(30);

    // What was handed to the system but not to the line yet. With megabytes waiting there a body would count as sent long before a slow line has taken it.
    private const int UnsentBytes = 128 * 1024;

    public static SocketsHttpHandler CreateHandler() => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        // For a body that waits until the Primary has room: longer than that lets it wait (RepositoryConnectionOptions.AnswerWithin).
        Expect100ContinueTimeout = TimeSpan.FromSeconds(30),
        // Renewed, so that a new address of the other side is noticed.
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        UseCookies = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                Prepare(socket);
                await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    /// <summary>
    /// Keep-alive finds a dead connection on which one side waits for the other. TCP_USER_TIMEOUT stays off on purpose: it also ends a connection whose receiver takes
    /// nothing for a while, so a target that hangs for some minutes would cost the same block again and again. A body that does not get away is noticed by StallGuard.
    /// </summary>
    internal static void Prepare(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        if (!OperatingSystem.IsLinux()) return;
        // TCP_NOTSENT_LOWAT, which .NET has no name for. Without it everything works, only the silence is measured less exactly.
        try { socket.SetRawSocketOption(6, 25, BitConverter.GetBytes(UnsentBytes)); }
        catch (SocketException) { }
    }
}

/// <summary>
/// Tells about every piece that is read from it or written to it. The next piece of a body is read only when the connection has taken the one before, so this is also how
/// far a body that is being sent has got.
/// </summary>
internal sealed class WatchedStream(Stream inner, Action<int> moved) : Stream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Moved(await inner.ReadAsync(buffer, cancellationToken));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => Moved(inner.Read(buffer, offset, count));

    private int Moved(int read)
    {
        moved(read);
        return read;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken);
        moved(buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
