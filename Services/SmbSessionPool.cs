using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SMBLibrary;
using SMBLibrary.Client;

namespace MatBu.Services;

/// <summary>
/// An SMB operation that failed. <see cref="IsTransient"/>: the same operation may succeed on a new connection (no answer in time, a lost
/// connection, a file the server still holds open for the lost one), unlike a wrong password, a missing right or a full disk.
/// </summary>
public sealed class SmbOperationException(string message, bool isTransient, Exception? inner = null) : IOException(message, inner)
{
    public bool IsTransient { get; } = isTransient;
}

internal readonly record struct SmbSessionKey(string Server, string ShareName, string Domain, string Username, string Password, bool IsGuest);

/// <summary>One signed-in connection to a share. SMBLibrary's client is not made for parallel use, so whoever rents a session has it alone.</summary>
internal sealed class SmbSession : IDisposable
{
    private readonly SMB2Client _client;
    private long _returnedAt = Stopwatch.GetTimestamp();

    private SmbSession(SmbSessionKey key, SMB2Client client, ISMBFileStore store)
    {
        Key = key;
        _client = client;
        Store = store;
    }

    public SmbSessionKey Key { get; }
    public ISMBFileStore Store { get; }
    public bool IsConnected => _client.IsConnected;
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
        try { _client.Logoff(); } catch { }
        Abandon();
    }

    /// <summary>Closes a connection that no longer answers, without the sign-out that would only wait for the next timeout.</summary>
    public void Abandon()
    {
        try { _client.Disconnect(); } catch { }
    }
}

internal static class SmbStatus
{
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
/// Keeps a connection for a few seconds after an operation, so a backup of thousands of small files does not sign in for every single step.
/// </summary>
internal sealed class SmbSessionPool : IDisposable
{
    private const int MaxIdleSessions = 8;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private readonly List<SmbSession> _idle = [];
    private readonly Timer _sweep;
    private bool _disposed;

    public SmbSessionPool() => _sweep = new Timer(_ => Sweep(), null, Timeout.Infinite, Timeout.Infinite);

    public SmbSession Rent(SmbSessionKey key)
    {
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
        stale?.Abandon();
        return SmbSession.Open(key);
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
        foreach (var session in expired) session.Dispose();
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
