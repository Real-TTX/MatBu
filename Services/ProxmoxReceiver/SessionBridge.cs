using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// Kestrel can hand out a connection that was switched to another protocol, but it cannot speak HTTP/2 on it. The bytes therefore go through a Unix socket back
/// into the same program, to an endpoint that does nothing but HTTP/2. A key that is valid once ties the inner connection to its session; nobody else can
/// get in, and requests inside need no login.
/// </summary>
internal sealed class SessionBridge(ReceiverContext context, string socketPath)
{
    private const int KeyLength = 64;
    private const int BufferLength = 128 * 1024;
    private static readonly object ItemKey = new();
    private static readonly TimeSpan KeyPatience = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, ReceiverSession> _expected = [];
    private readonly ConcurrentDictionary<ReceiverSession, string> _running = [];
    private volatile bool _isClosing;

    public string SocketPath => socketPath;
    public int Count => _running.Count;

    /// <summary>The session of an inner request; null for one from outside.</summary>
    public static ReceiverSession? SessionOf(HttpContext http) =>
        http.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(ItemKey, out var session) == true ? session as ReceiverSession : null;

    /// <summary>The first thing on an inner connection is its key.</summary>
    public async Task AcceptAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        var input = connection.Transport.Input;
        using (var timeout = new CancellationTokenSource(KeyPatience))
        {
            var read = await input.ReadAtLeastAsync(KeyLength, timeout.Token);
            if (read.Buffer.Length < KeyLength || !_expected.TryRemove(Encoding.ASCII.GetString(read.Buffer.Slice(0, KeyLength).ToArray()), out var session))
            {
                connection.Abort();
                return;
            }
            input.AdvanceTo(read.Buffer.GetPosition(KeyLength));
            connection.Items[ItemKey] = session;
        }
        await next(connection);
    }

    /// <summary>Switches the connection over and carries its bytes until one side ends it; then the other ends as well.</summary>
    /// <param name="ensureAllowed">Asks for the access once more. Opening the repository may take a while, and only from here on is the session ended with its access.</param>
    public async Task RunAsync(HttpContext http, IHttpUpgradeFeature upgrade, string protocol, ReceiverSession session, string datastore, Func<Task> ensureAllowed)
    {
        _running[session] = datastore;
        try
        {
            if (_isClosing) throw new ReceiverException("MatBu wird gerade beendet.", status: StatusCodes.Status503ServiceUnavailable);
            await ensureAllowed();
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), http.RequestAborted);
            var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(KeyLength / 2));
            _expected[key] = session;
            try
            {
                await using var inside = new NetworkStream(socket);
                await inside.WriteAsync(Encoding.ASCII.GetBytes(key), http.RequestAborted);
                http.Response.Headers.Upgrade = protocol;
                await using var outside = await upgrade.UpgradeAsync();
                session.Start();
                await CarryAsync(outside, inside, session.Connection);
            }
            finally { _expected.TryRemove(key, out _); }
        }
        finally { _running.TryRemove(session, out _); }
    }

    private async Task CarryAsync(Stream outside, Stream inside, CancellationToken cancellationToken)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var directions = new[] { CopyAsync(outside, inside, ended.Token), CopyAsync(inside, outside, ended.Token) };
        await Task.WhenAny(directions);
        await ended.CancelAsync();
        foreach (var direction in directions)
            try { await direction; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException or ConnectionAbortedException)
            {
                context.Logger.LogDebug("A Proxmox connection ended: {Message}", ex.Message);
            }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferLength);
        try
        {
            for (int read; (read = await from.ReadAsync(buffer, cancellationToken)) > 0;) await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public void Abort(string datastore, string reason)
    {
        foreach (var (session, used) in _running)
            if (used == datastore) session.Abort(reason);
    }

    /// <summary>Ends every session at once and lets no new one begin.</summary>
    public void Close(string reason)
    {
        _isClosing = true;
        foreach (var session in _running.Keys) session.Abort(reason, atOnce: true);
    }
}
