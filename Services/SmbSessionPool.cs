using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using SMBLibrary;
using SMBLibrary.Client;

// The tests put connections of their own into the pool: ones that break at a chosen step, and a share in memory.
[assembly: InternalsVisibleTo("MatBu.Tests")]

namespace MatBu.Services;

/// <summary>
/// An SMB operation that failed. <see cref="IsTransient"/>: the same operation may succeed on a new connection (no answer in time, a lost
/// connection, a file the server still holds open for the lost one), unlike a wrong password, a missing right or a full disk.
/// </summary>
public sealed class SmbOperationException(string message, bool isTransient, Exception? inner = null) : IOException(message, inner)
{
    public bool IsTransient { get; } = isTransient;
    /// <summary>The share has no room left.</summary>
    public bool IsFull { get; init; }
    /// <summary>Somebody else has this one file open; the share itself answers.</summary>
    public bool IsLocked { get; init; }
    /// <summary>The share answers, but its disk cannot read this one file any more (a bad sector).</summary>
    public bool IsUnreadable { get; init; }
}

internal readonly record struct SmbSessionKey(string Server, string ShareName, string Domain, string Username, string Password, bool IsGuest);

/// <summary>One signed-in connection to a share. SMBLibrary's client is not made for parallel use, so whoever rents a session has it alone.</summary>
internal sealed class SmbSession : IDisposable
{
    private readonly Func<bool> _isConnected;
    private readonly Action _signOut;
    private readonly Action _disconnect;
    private long _returnedAt = Stopwatch.GetTimestamp();

    private SmbSession(SmbSessionKey key, SMB2Client client, ISMBFileStore store) : this(key, store, () => client.IsConnected, () => client.Logoff(), client.Disconnect) { }

    internal SmbSession(SmbSessionKey key, ISMBFileStore store, Func<bool> isConnected, Action signOut, Action disconnect)
    {
        Key = key;
        Store = store;
        _isConnected = isConnected;
        _signOut = signOut;
        _disconnect = disconnect;
    }

    public SmbSessionKey Key { get; }
    public ISMBFileStore Store { get; }
    public bool IsConnected => _isConnected();
    public TimeSpan Idle => Stopwatch.GetElapsedTime(_returnedAt);
    public void MarkReturned() => _returnedAt = Stopwatch.GetTimestamp();

    public static SmbSession Open(SmbSessionKey key)
    {
        if (!key.IsGuest) return Open(key, key.Domain, key.Username, key.Password);
        // A share for everyone: some servers let an anonymous session in, others only the account "guest".
        try { return Open(key, "", "", ""); }
        catch (SmbOperationException ex) when (!ex.IsTransient) { return Open(key, "", "guest", ""); }
    }

    private static SmbSession Open(SmbSessionKey key, string domain, string username, string password)
    {
        IPAddress address;
        try
        {
            var addresses = Dns.GetHostAddresses(key.Server);
            address = addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault()
                ?? throw new SmbOperationException($"SMB-Host '{key.Server}' konnte nicht aufgelöst werden.", isTransient: true);
        }
        catch (SocketException ex)
        {
            throw new SmbOperationException($"SMB-Host '{key.Server}' konnte nicht aufgelöst werden: {ex.Message}", isTransient: true, ex);
        }

        var client = new SMB2Client();
        try
        {
            if (!client.Connect(address, SMBTransportType.DirectTCPTransport))
                throw new SmbOperationException($"SMB-Server '{key.Server}' ist nicht erreichbar (TCP-Port 445).", isTransient: true);
            var login = client.Login(domain, username, password);
            if (login != NTStatus.STATUS_SUCCESS)
                throw new SmbOperationException($"SMB-Anmeldung an '{key.Server}' fehlgeschlagen: NT_{login}.", SmbStatus.IsTransient(login));
            var store = client.TreeConnect(key.ShareName, out var status);
            if (store is null || status != NTStatus.STATUS_SUCCESS)
                throw new SmbOperationException($"SMB-Freigabe '{key.ShareName}' auf '{key.Server}' konnte nicht verbunden werden: NT_{status}.", SmbStatus.IsTransient(status));
            return new SmbSession(key, client, store);
        }
        catch
        {
            try { client.Disconnect(); } catch { }
            throw;
        }
    }

    /// <summary>Signs out and closes the connection.</summary>
    public void Dispose()
    {
        try { Store.Disconnect(); } catch { }
        try { _signOut(); } catch { }
        Abandon();
    }

    /// <summary>Closes a connection that no longer answers, without the sign-out that would only wait for the next timeout.</summary>
    public void Abandon()
    {
        try { _disconnect(); } catch { }
    }
}

internal static class SmbStatus
{
    /// <summary>How servers report a disk that cannot read. SMBLibrary has names for a part of them only; the numbers are those of MS-ERREF.</summary>
    public static bool IsUnreadable(NTStatus status) => (uint)status is
        0xC0000032 or // STATUS_DISK_CORRUPT_ERROR
        0xC000003E or // STATUS_DATA_ERROR
        0xC000003F or // STATUS_CRC_ERROR
        0xC000009C or // STATUS_DEVICE_DATA_ERROR
        0xC00000E9 or // STATUS_UNEXPECTED_IO_ERROR
        0xC0000102 or // STATUS_FILE_CORRUPT_ERROR
        0xC0000185;   // STATUS_IO_DEVICE_ERROR, what Samba makes of EIO

    public static bool IsNotFound(NTStatus status) =>
        status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_NO_SUCH_FILE or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;

    // STATUS_INVALID_SMB is how SMBLibrary reports that no answer arrived in time.
    public static bool IsTransient(NTStatus status) =>
        status is NTStatus.STATUS_INVALID_SMB or NTStatus.STATUS_PENDING or NTStatus.STATUS_IO_TIMEOUT or NTStatus.STATUS_SHARING_VIOLATION
            or NTStatus.STATUS_FILE_LOCK_CONFLICT or NTStatus.STATUS_DELETE_PENDING or NTStatus.STATUS_FILE_CLOSED
            or NTStatus.STATUS_USER_SESSION_DELETED or NTStatus.STATUS_NETWORK_NAME_DELETED or NTStatus.STATUS_SMB_BAD_TID
            or NTStatus.STATUS_SMB_BAD_FID or NTStatus.STATUS_INSUFFICIENT_RESOURCES or NTStatus.STATUS_INSUFF_SERVER_RESOURCES
            or NTStatus.STATUS_REQUEST_NOT_ACCEPTED or NTStatus.STATUS_TOO_MANY_SESSIONS;
}

/// <summary>
/// Keeps a connection for a few seconds after an operation, so a backup of thousands of small files does not sign in for every single step. Counts per
/// share how often a connection broke: a server that restarted may have another state than before.
/// </summary>
internal sealed class SmbSessionPool : IDisposable
{
    private const int MaxIdleSessions = 8;
    private readonly object _gate = new();
    private readonly List<SmbSession> _idle = [];
    private readonly ConcurrentDictionary<(string Server, string ShareName), long> _losses = new();
    private readonly Timer _sweep;
    private bool _disposed;

    /// <summary>How a connection is made; replaced only by tests.</summary>
    internal Func<SmbSessionKey, SmbSession> Open { get; set; } = SmbSession.Open;
    /// <summary>How long a connection nobody uses is kept; tests shorten it.</summary>
    internal TimeSpan IdleLimit { get; set; } = TimeSpan.FromSeconds(5);

    public SmbSessionPool() => _sweep = new Timer(_ => Sweep(), null, Timeout.Infinite, Timeout.Infinite);

    public SmbSession Rent(SmbSessionKey key)
    {
        DropBroken(key.Server, key.ShareName);
        SmbSession? stale = null;
        lock (_gate)
        {
            var index = _idle.FindLastIndex(session => session.Key == key);
            if (index >= 0)
            {
                var session = _idle[index];
                _idle.RemoveAt(index);
                if (session.IsConnected && session.Idle < IdleLimit) return session;
                stale = session;
            }
        }
        if (stale is not null)
        {
            CountIfBroken(stale);
            stale.Abandon();
        }
        try { return Open(key); }
        catch
        {
            CountLoss(key);
            throw;
        }
    }

    /// <summary>Takes back a connection on which an operation failed; it is not used again.</summary>
    public void Discard(SmbSession session)
    {
        CountLoss(session.Key);
        session.Abandon();
    }

    /// <summary>
    /// How many connections to this share broke, or could not be made, since the start; the ones waiting for their next use are looked at first. One that was
    /// closed because nobody needed it does not count.
    /// </summary>
    public long LossesOf(string server, string shareName)
    {
        DropBroken(server, shareName);
        return _losses.GetValueOrDefault((server.ToLowerInvariant(), shareName.ToLowerInvariant()));
    }

    /// <summary>The newest connection is used first: without this, a broken one below it would only be noticed when its time is over.</summary>
    private void DropBroken(string server, string shareName)
    {
        List<SmbSession> broken;
        lock (_gate)
        {
            broken = _idle.Where(session => !session.IsConnected && session.Key.Server.Equals(server, StringComparison.OrdinalIgnoreCase) && session.Key.ShareName.Equals(shareName, StringComparison.OrdinalIgnoreCase)).ToList();
            _idle.RemoveAll(broken.Contains);
        }
        foreach (var session in broken) Discard(session);
    }

    private void CountLoss(SmbSessionKey key) => _losses.AddOrUpdate((key.Server.ToLowerInvariant(), key.ShareName.ToLowerInvariant()), 1, (_, count) => count + 1);

    /// <summary>A connection that broke while nobody used it: the server or the line went away.</summary>
    private void CountIfBroken(SmbSession session)
    {
        if (!session.IsConnected) CountLoss(session.Key);
    }

    public void Return(SmbSession session)
    {
        session.MarkReturned();
        lock (_gate)
        {
            if (!_disposed && _idle.Count < MaxIdleSessions)
            {
                _idle.Add(session);
                _sweep.Change(IdleLimit, Timeout.InfiniteTimeSpan);
                return;
            }
        }
        session.Dispose();
    }

    private void Sweep()
    {
        List<SmbSession> expired;
        lock (_gate)
        {
            if (_disposed) return;
            expired = _idle.Where(session => session.Idle >= IdleLimit).ToList();
            _idle.RemoveAll(expired.Contains);
            if (_idle.Count > 0) _sweep.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        }
        foreach (var session in expired)
        {
            CountIfBroken(session);
            session.Dispose();
        }
    }

    public void Dispose()
    {
        List<SmbSession> remaining;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            remaining = [.. _idle];
            _idle.Clear();
        }
        _sweep.Dispose();
        foreach (var session in remaining) session.Dispose();
    }
}
