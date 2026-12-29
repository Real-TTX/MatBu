using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MatBu.Services.Repository;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatBu.Services.ProxmoxReceiver;

public sealed record ProxmoxReceiverOptions
{
    /// <summary>The port every Proxmox client expects when none is given.</summary>
    public const int DefaultPort = 8007;

    /// <summary>0 = any free one (<see cref="ProxmoxReceiver.Port"/> says which).</summary>
    public int Port { get; init; } = DefaultPort;
    /// <summary>Null = every address of this computer.</summary>
    public IPAddress? Address { get; init; }
    /// <summary>With its private key; see <see cref="ProxmoxCertificate"/>. It must stay the same.</summary>
    public required X509Certificate2 Certificate { get; init; }
    /// <summary>For the inner socket; belongs to this receiver alone. Not a volume that survives the container, and with a short path (a socket allows about 100 characters).</summary>
    public required string TempFolder { get; init; }
    /// <summary>
    /// Only for repositories that lie behind another MatBu: a folder on this computer for lists and small files, so that the start of a backup need not fetch them
    /// over the line. A repository in this process has such a cache itself.
    /// </summary>
    public string CacheFolder { get; init; } = "";
    /// <summary>Written into every version.</summary>
    public string InstanceName { get; init; } = "";
    public string MatBuVersion { get; init; } = "";
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>Blocks in work, over all sessions together.</summary>
    public long MemoryLimit { get; init; } = 64L * 1024 * 1024;
    /// <summary>If nothing of a backup could be stored for this long, it is given up so that the guest goes on.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How long opening a repository and reading the last version may take at most; the guest may stand still meanwhile.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a client may stop in the middle of a block.</summary>
    public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan WrongTokenDelay { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// Takes backups directly from Proxmox VE: it speaks the documented protocol of a Proxmox Backup Server, so a Proxmox host can use MatBu as a storage and sends
/// only what has changed. A web server of its own beside the one of MatBu: other port, other certificate, other login. Its failure never concerns the rest.
/// The same requests may also come in through MatBu's own web server (<see cref="HandleAsync(HttpContext)"/>), which stands behind a reverse proxy.
/// </summary>
public sealed class ProxmoxReceiver(IProxmoxReceiverBackend backend, ProxmoxReceiverOptions options, ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private const string SocketPattern = "matbu-pve-*.sock";
    /// <summary>What the operating systems allow for a socket.</summary>
    private const int MaximumSocketPath = 107;
    private const int MiB = 1024 * 1024;
    private const int ConnectionWindow = 16 * MiB;
    private const int MaximumStreams = 64;
    private const string StoppedMessage = "MatBu wurde während der Sicherung beendet.";
    private static readonly object PatienceKey = new();
    /// <summary>For a connection until its first request: nobody shall hold many of them without ever showing a token.</summary>
    private static readonly TimeSpan FirstRequestPatience = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly ReceiverContext _context = new(backend, options, loggerFactory.CreateLogger<ProxmoxReceiver>());
    private WebApplication? _app;
    private SessionBridge? _bridge;
    private ProxmoxApi? _api;
    private CancellationTokenSource? _stopping;
    private Task _housekeeping = Task.CompletedTask;

    public bool IsRunning => _app is not null;
    /// <summary>The port it really listens on; 0 while it does not run.</summary>
    public int Port { get; private set; }
    /// <summary>Backups and restores that are open right now.</summary>
    public int SessionCount => _bridge?.Count ?? 0;
    public string Fingerprint { get; } = ProxmoxCertificate.Fingerprint(options.Certificate);

    /// <summary>Ends the backups and restores that are open at this datastore.</summary>
    public void Abort(string datastore, string reason) => _bridge?.Abort(datastore, reason);

    /// <summary>The path of every call a Proxmox client makes from outside. The client written in Rust sends "//api2/json/…" for some.</summary>
    public static bool IsForReceiver(PathString path) => (path.Value ?? "").AsSpan().TrimStart('/').StartsWith("api2/", StringComparison.Ordinal);

    /// <summary>Answers a request that came to the web server of MatBu; false while the receiver does not run.</summary>
    public async Task<bool> HandleAsync(HttpContext http)
    {
        if (_api is not { } api) return false;
        // As on the own port: a guest that writes nothing or a busy line is no attack.
        if (http.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } requestRate) requestRate.MinDataRate = null;
        if (http.Features.Get<IHttpMinResponseDataRateFeature>() is { } responseRate) responseRate.MinDataRate = null;
        await HandleAsync(http, api);
        return true;
    }

    /// <summary>Ends the running backups and lets no new one begin, because MatBu is about to stop.</summary>
    public void CloseSessions() => _bridge?.Close(StoppedMessage);

    /// <summary>Starts to listen. An error (port taken, folder not writable) is thrown with a German message; the receiver can be started again afterwards.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            if (_app is not null) return;
            var socketPath = PrepareSocket();
            var bridge = new SessionBridge(_context, socketPath);
            var api = new ProxmoxApi(_context, bridge);
            WebApplication? app = null;
            try
            {
                app = Build(bridge, api);
                await app.StartAsync(cancellationToken);
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First(item => item.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
                Port = int.Parse(address.AsSpan(address.LastIndexOf(':') + 1).TrimEnd('/'));
            }
            catch (Exception ex)
            {
                if (app is not null) await app.DisposeAsync();
                DeleteSocket(socketPath);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                throw new IOException($"Der Empfang von Proxmox-Sicherungen auf Port {options.Port} konnte nicht gestartet werden: {Describe(ex)}", ex);
            }
            (_app, _bridge, _api, _stopping) = (app, bridge, api, new CancellationTokenSource());
            _housekeeping = KeepHouseAsync(api, _stopping.Token);
            _context.Logger.LogInformation("Proxmox receiver listens on port {Port}, fingerprint {Fingerprint}", Port, Fingerprint);
        }
        finally { _turn.Release(); }
    }

    private static string Describe(Exception exception) => exception.GetBaseException() switch
    {
        SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => "Der Port ist bereits belegt.",
        SocketException { SocketErrorCode: SocketError.AccessDenied } => "MatBu darf diesen Port nicht öffnen.",
        var other => other.Message
    };

    /// <summary>A name of its own for every start: the file of a program that was killed is still there and would block the same name.</summary>
    private string PrepareSocket()
    {
        try
        {
            Directory.CreateDirectory(options.TempFolder);
            foreach (var old in Directory.GetFiles(options.TempFolder, SocketPattern)) DeleteSocket(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new IOException($"Der Empfang von Proxmox-Sicherungen kann seinen Ordner '{options.TempFolder}' nicht benutzen: {ex.Message}", ex); }
        var path = Path.GetFullPath(Path.Combine(options.TempFolder, SocketPattern.Replace("*", Guid.NewGuid().ToString("N")[..16])));
        return Encoding.UTF8.GetByteCount(path) <= MaximumSocketPath ? path
            : throw new IOException($"Der Empfang von Proxmox-Sicherungen braucht einen Ordner mit kürzerem Namen; '{options.TempFolder}' ist zu lang.");
    }

    private void DeleteSocket(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _context.Logger.LogDebug(ex, "The socket {Path} could not be deleted", path); }
    }

    private WebApplication Build(SessionBridge bridge, ProxmoxApi api)
    {
        // Empty: neither the settings nor the addresses, signals or services of MatBu itself reach this server.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = nameof(ProxmoxReceiver) });
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(new QuietLoggerFactory(loggerFactory)));
        builder.Services.Replace(ServiceDescriptor.Singleton<IHostLifetime, NoLifetime>());
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Inside, the client still calls its requests "https", although the encryption has ended before.
            kestrel.AllowAlternateSchemes = true;
            var limits = kestrel.Limits;
            limits.MaxRequestBodySize = 130L * MiB;
            // A guest that writes nothing or a busy line is no attack.
            limits.MinRequestBodyDataRate = null;
            limits.MinResponseDataRate = null;
            // A mounted backup may lie still for days. Dead connections are found by the questions below, and outside every connection has to say soon what it wants.
            // Not "infinite": with that Kestrel's own calculation overflows, and it closes every connection on which nothing happens for a second.
            limits.KeepAliveTimeout = TimeSpan.FromDays(365);
            // A Proxmox host that lost its power never says goodbye; without the question its session would block the guest until MatBu restarts.
            limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
            limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(60);
            // Streams that wait for memory keep what has arrived of them. If that fills the window of the connection, the one block that has its memory gets no
            // more data, and everything waits for everything. Kestrel gives a window back only after half of it was read, so all streams together must fit
            // into the other half. The client has up to a hundred blocks on their way and simply waits with the rest.
            limits.Http2.InitialConnectionWindowSize = ConnectionWindow;
            limits.Http2.MaxStreamsPerConnection = MaximumStreams;
            limits.Http2.InitialStreamWindowSize = ConnectionWindow / 2 / MaximumStreams;
            limits.Http2.MaxFrameSize = ConnectionWindow / 2 / MaximumStreams;

            void ConfigureOutside(ListenOptions listen)
            {
                listen.Protocols = HttpProtocols.Http1;
                listen.Use(next => async connection =>
                {
                    KeepAlive(connection.Features.Get<IConnectionSocketFeature>()?.Socket);
                    using var patience = new CancellationTokenSource(FirstRequestPatience);
                    await using var registration = patience.Token.Register(connection.Abort);
                    connection.Items[PatienceKey] = patience;
                    await next(connection);
                });
                listen.UseHttps(options.Certificate);
            }

            if (options.Address is { } address) kestrel.Listen(address, options.Port, ConfigureOutside);
            else kestrel.ListenAnyIP(options.Port, ConfigureOutside);
            kestrel.ListenUnixSocket(bridge.SocketPath, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.Use(next => connection => bridge.AcceptAsync(connection, next));
            });
        });
        var app = builder.Build();
        app.Run(http => HandleAsync(http, api));
        return app;
    }

    private void KeepAlive(Socket? socket)
    {
        if (socket is null) return;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { _context.Logger.LogDebug(ex, "Keep-alive is not possible"); }
    }

    private async Task HandleAsync(HttpContext http, ProxmoxApi api)
    {
        var session = SessionBridge.SessionOf(http);
        if (session is null && http.Features.Get<IConnectionItemsFeature>()?.Items[PatienceKey] is CancellationTokenSource patience) patience.CancelAfter(Timeout.InfiniteTimeSpan);
        var request = new ReceiverRequest(http);
        try
        {
            await (session is null ? api.HandleAsync(request) : session.HandleAsync(request));
        }
        catch (Exception) when (http.RequestAborted.IsCancellationRequested || request.IsCutOff || session is { IsLeft: true }) { }
        catch (Exception exception)
        {
            var (status, message) = Describe(exception, session);
            // That there is no last version is an ordinary answer.
            var isConsequence = session is not null && http.Request.Path != "/previous" && !session.NoteError(message);
            if (isConsequence) _context.Logger.LogDebug(exception, "Proxmox receiver: {Method} {Path} ended as well", http.Request.Method, http.Request.Path);
            else if (status >= 500) _context.Logger.LogWarning(exception, "Proxmox receiver: {Method} {Path} failed", http.Request.Method, http.Request.Path);
            else _context.Logger.LogInformation("Proxmox receiver: {Method} {Path} refused: {Message}", http.Request.Method, http.Request.Path, message);
            // What has begun cannot turn into an error any more; cut off, it is at least not taken for complete.
            if (http.Response.HasStarted) http.Abort();
            else
            {
                http.Response.Clear();
                if (session is null) http.Response.Headers.Connection = "close";
                await request.RefuseAsync(status, message);
            }
        }
    }

    private static (int Status, string Message) Describe(Exception exception, ReceiverSession? session) => exception switch
    {
        ReceiverException refused => (refused.Status, refused.Message),
        // Its own work was stopped; the reason is known.
        _ when session?.AbortReason is { } reason => (StatusCodes.Status500InternalServerError, reason),
        RepositoryException failed => (StatusCodes.Status500InternalServerError, failed.Message),
        Microsoft.AspNetCore.Http.BadHttpRequestException bad => (bad.StatusCode, "Die Anfrage ist ungültig."),
        InvalidDataException invalid => (StatusCodes.Status400BadRequest, invalid.Message),
        _ => (StatusCodes.Status500InternalServerError, $"MatBu konnte die Anfrage nicht bearbeiten: {exception.Message}")
    };

    private async Task KeepHouseAsync(ProxmoxApi api, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), options.Clock, cancellationToken);
                await api.CloseIdleAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Ends running backups (they leave no version) and stops listening.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            if (_app is not { } app) return;
            await _stopping!.CancelAsync();
            await _housekeeping;
            _bridge!.Close(StoppedMessage);
            await _api!.WaitForSessionsAsync(TimeSpan.FromSeconds(10));
            try { await app.StopAsync(cancellationToken); }
            finally
            {
                await app.DisposeAsync();
                await _api.DisposeAsync();
                DeleteSocket(_bridge.SocketPath);
                (_app, _bridge, _api, Port) = (null, null, null, 0);
            }
        }
        finally { _turn.Release(); }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>MatBu decides when this server starts and stops, not the signals of the operating system.</summary>
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The web server itself would write two lines for every block; from it only warnings are of interest.</summary>
    private sealed class QuietLoggerFactory(ILoggerFactory inner) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new QuietLogger(inner.CreateLogger(categoryName));
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        private sealed class QuietLogger(ILogger inner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning && inner.IsEnabled(level);
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(level)) inner.Log(level, id, state, exception, formatter);
            }
        }
    }
}
