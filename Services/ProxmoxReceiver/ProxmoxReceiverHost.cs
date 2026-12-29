using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using MatBu.Data;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// Runs the receiver of this MatBu as long as there is an access for it, on a Primary as on a Secondary: a Proxmox host sends its backups to the MatBu beside it,
/// which writes them into its own repository. Whatever goes wrong here concerns neither the jobs nor the pages.
/// </summary>
public sealed class ProxmoxReceiverHost(
    RepositoryHost repositories,
    PersistentStore store,
    ReceiverReports reports,
    ILoggerFactory loggers,
    string dataPath,
    string instanceName) : BackgroundService, IHostedLifecycleService, IProxmoxReceiverBackend
{
    internal const string WaitsForKey = "MatBu wurde hier neu gestartet und wartet auf den Schlüssel des Repositorys vom Primary. Bitte gleich noch einmal versuchen.";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private readonly string _folder = Path.Combine(dataPath, "proxmox-receiver");
    private readonly bool _isSecondary = MatBuRole.IsSecondary;
    private readonly ILogger _logger = loggers.CreateLogger<ProxmoxReceiverHost>();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _repositoryIds = new(StringComparer.Ordinal);
    private volatile ReceiverSettings _settings = new();
    private volatile ProxmoxReceiver? _receiver;

    /// <summary>Tests take any free port.</summary>
    public int? Port { get; init; }

    public ReceiverState State { get; private set; } = new();

    /// <summary>A request of a Proxmox host that came to the address of MatBu itself.</summary>
    public async Task HandleAsync(HttpContext http)
    {
        if (_receiver is { } receiver && await receiver.HandleAsync(http)) return;
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync("MatBu nimmt gerade keine Sicherungen von Proxmox an. Gibt es dort einen Zugang, bitte gleich noch einmal versuchen.", http.RequestAborted);
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Before the web server of MatBu stops: it would wait for the backups that run through it, until the container is killed.</summary>
    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        _receiver?.CloseSessions();
        return Task.CompletedTask;
    }

    // ---- Settings and life --------------------------------------------------------------------------------------------------------

    /// <summary>These accesses count from now on. The answer says whether the receiver listens, and with which certificate.</summary>
    public async Task<ReceiverState> ApplyAsync(ReceiverSettings settings, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            var before = _settings;
            _settings = settings;
            // The token is asked for only when a connection begins.
            foreach (var access in before.Accesses.Where(old => settings.Accesses.All(item => item.Name != old.Name || item.SecretHash != old.SecretHash)))
                _receiver?.Abort(access.Name, $"Der Zugang „{access.Name}“ wurde in MatBu geändert oder gelöscht.");
            // A Secondary has to go on when it starts without its Primary: Proxmox backs up at night, whatever the line does.
            if (_isSecondary) Save(settings);
            await RunOrStopAsync(cancellationToken);
            return State;
        }
        finally { _turn.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The worker of a split installation shares the data folder with the web process; only one of them may work on the repositories.
        if (MatBuRole.IsTransferWorker) return;
        var delivery = reports.RunAsync(stoppingToken);
        if (_isSecondary) _settings = Load();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _turn.WaitAsync(stoppingToken);
                try { await RunOrStopAsync(stoppingToken); }
                finally { _turn.Release(); }
                await OpenRepositoriesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Looking after the receiver for Proxmox failed"); }
            try { await Task.Delay(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        await _turn.WaitAsync(CancellationToken.None);
        try { if (_receiver is { } receiver) await receiver.DisposeAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "The receiver for Proxmox could not be stopped cleanly"); }
        finally
        {
            _receiver = null;
            _turn.Release();
        }
        await delivery;
    }

    /// <summary>A port that is taken today may be free in a minute, so a failed start is tried again; it is logged only when the reason changes.</summary>
    private async Task RunOrStopAsync(CancellationToken cancellationToken)
    {
        if (_settings.Accesses.Count == 0)
        {
            if (_receiver is not { } unused) return;
            await unused.DisposeAsync();
            _receiver = null;
            State = new ReceiverState();
            _logger.LogInformation("The receiver for Proxmox has stopped: there is no access any more");
            return;
        }
        if (_receiver is { IsRunning: true }) return;
        try
        {
            _receiver ??= new ProxmoxReceiver(this, CreateOptions(), loggers);
            await _receiver.StartAsync(cancellationToken);
            State = new ReceiverState { IsRunning = true, Port = _receiver.Port, Fingerprint = _receiver.Fingerprint };
            _logger.LogInformation("Proxmox hosts can back up to port {Port}", _receiver.Port);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (State.Error != ex.Message) _logger.LogWarning(ex, "The receiver for Proxmox could not be started; trying again every minute");
            State = new ReceiverState { Port = _receiver is null ? 0 : CreatePort(), Fingerprint = _receiver?.Fingerprint ?? "", Error = ex.Message };
        }
    }

    private ProxmoxReceiverOptions CreateOptions()
    {
        Directory.CreateDirectory(_folder);
        // Two MatBu on one computer must not share the folder of the socket, and its path has to stay short.
        var own = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataPath))))[..8];
        return new ProxmoxReceiverOptions
        {
            Port = CreatePort(),
            Certificate = ProxmoxCertificate.LoadOrCreate(Path.Combine(_folder, "certificate.pem"), DateTimeOffset.UtcNow),
            TempFolder = Path.Combine(Path.GetTempPath(), $"matbu-pve-{own}"),
            InstanceName = instanceName,
            MatBuVersion = MatBuVersion.Current
        };
    }

    /// <summary>0 = any free one.</summary>
    private int CreatePort() => Port ??
        (int.TryParse(Environment.GetEnvironmentVariable("MATBU_PROXMOX_PORT"), out var port) && port is >= 0 and < 65536 ? port : ProxmoxReceiverOptions.DefaultPort);

    /// <summary>While Proxmox begins a backup the guest stands still, so the repositories are open before anybody asks.</summary>
    private async Task OpenRepositoriesAsync(CancellationToken cancellationToken)
    {
        foreach (var access in _settings.Accesses)
        {
            if (access.Target is { Encrypted: true, Key: null })
            {
                _logger.LogInformation("Proxmox access {Access} waits for the Primary to send the key of its repository", access.Name);
                continue;
            }
            try { await repositories.OpenAsync(access.Target, RepositoryOpenMode.CreateIfNew, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning("The repository for Proxmox access {Access} cannot be opened: {Reason}", access.Name, ex.Message); }
        }
    }

    // ---- What the receiver asks ---------------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<ProxmoxDatastore>> AuthenticateAsync(string tokenId, string secret, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProxmoxDatastore>>([.. _settings.Accesses.Where(access => access.Accepts(tokenId, secret))
            .Select(access => new ProxmoxDatastore { Name = access.Name, TokenId = access.TokenId, Comment = access.Target.Name })]);

    public async Task<IRepositorySession> OpenSessionAsync(string datastore, SessionRequest request, CancellationToken cancellationToken)
    {
        var access = _settings.Accesses.FirstOrDefault(item => item.Name == datastore) ?? throw new RepositoryNotFoundException($"Den Proxmox-Zugang „{datastore}“ gibt es in MatBu nicht mehr.");
        // The key is in no file of a Secondary. After a restart the Primary sends it again within seconds, once the line is up.
        if (access.Target is { Encrypted: true, Key: null }) throw new RepositoryKeyException(WaitsForKey);
        // Made at the first question already: "pvesm add" asks for the state of the storage and only accepts one that answers.
        var engine = await repositories.OpenAsync(access.Target, RepositoryOpenMode.CreateIfNew, cancellationToken);
        var session = await engine.OpenSessionAsync(request, cancellationToken);
        _repositoryIds[datastore] = session.Info.RepositoryId;
        return session;
    }

    public Task ReportAsync(string datastore, string guest, SnapshotInfo? snapshot, string? error, CancellationToken cancellationToken)
    {
        // What a version is about stands on no disk beside an encrypted repository. If the report gets lost, the daily care finds the version.
        var isSecret = snapshot is not null && _settings.Accesses.Any(item => item.Name == datastore && item.Target.Encrypted);
        reports.Add(new ReceiverReport
        {
            Datastore = datastore,
            Guest = guest,
            RepositoryId = _repositoryIds.GetValueOrDefault(datastore, ""),
            Snapshot = snapshot,
            Error = error ?? "",
            Date = DateTimeOffset.UtcNow
        }, isKept: !isSecret);
        return Task.CompletedTask;
    }

    // ---- The file of a Secondary --------------------------------------------------------------------------------------------------

    private string SettingsPath => Path.Combine(_folder, "settings");

    /// <summary>With the password of the share in it, so it is encrypted like everything of that kind. That is not enough for the key of a repository.</summary>
    private void Save(ReceiverSettings settings) =>
        DurableFile.Write(SettingsPath, store.ProtectSecondaryCommandPayload(Encoding.UTF8.GetString(RepositoryJson.ToBytes(settings.WithoutKeys()))));

    private ReceiverSettings Load()
    {
        if (!File.Exists(SettingsPath)) return new ReceiverSettings();
        try { return RepositoryJson.FromBytes<ReceiverSettings>(Encoding.UTF8.GetBytes(store.UnprotectSecondaryCommandPayload(File.ReadAllText(SettingsPath)))); }
        catch (Exception ex) when (ex is IOException or CryptographicException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "The settings of the receiver for Proxmox cannot be read; the Primary sends them again");
            return new ReceiverSettings();
        }
    }
}

/// <summary>
/// Brings the reports to the list of runs: at the Primary directly, from a Secondary over HTTPS, again and again until the Primary has it. Until then a report
/// also lies on the disk: a MatBu that is stopped ends its running backups last, and tells of them when it is back.
/// </summary>
public sealed class ReceiverReports(IServiceProvider services, IHttpClientFactory clients, string dataPath, ILogger<ReceiverReports> logger)
{
    // A failure is told nowhere else; a complete version is found by the daily care anyway.
    private static readonly TimeSpan GiveUpFailuresAfter = TimeSpan.FromDays(30), GiveUpVersionsAfter = TimeSpan.FromHours(24);
    internal TimeSpan FirstPause { get; set; } = TimeSpan.FromSeconds(5);
    internal string Folder { get; } = Path.Combine(dataPath, "proxmox-receiver", "reports");
    private readonly Channel<ReceiverReport> _waiting = Channel.CreateUnbounded<ReceiverReport>();
    private readonly bool _isSecondary = MatBuRole.IsSecondary;
    private readonly string _primaryEndpoint = (Environment.GetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT") ?? "").TrimEnd('/');
    private readonly string _token = Environment.GetEnvironmentVariable("MATBU_INSTANCE_TOKEN") ?? "";

    /// <param name="isKept">Whether it may lie on the disk until it is delivered.</param>
    public void Add(ReceiverReport report, bool isKept = true)
    {
        try
        {
            if (!isKept) return;
            Directory.CreateDirectory(Folder);
            using (var file = File.Create(PathOf(report) + ".new"))
            {
                file.Write(RepositoryJson.ToBytes(report));
                file.Flush(flushToDisk: true);
            }
            File.Move(PathOf(report) + ".new", PathOf(report), overwrite: true);
            PosixFile.FlushFolder(Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogWarning(ex, "The report about {Guest} could not be kept", report.Guest); }
        finally { _waiting.Writer.TryWrite(report); }
    }

    private string PathOf(ReceiverReport report) => Path.Combine(Folder, report.Id + ".json");

    /// <summary>What was still to be delivered when MatBu ended. One that is delivered twice counts once.</summary>
    private void AddKept()
    {
        if (!Directory.Exists(Folder)) return;
        var kept = new List<ReceiverReport>();
        foreach (var file in Directory.GetFiles(Folder, "*.json"))
            try { kept.Add(RepositoryJson.FromBytes<ReceiverReport>(File.ReadAllBytes(file))); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
            {
                logger.LogWarning("The report {File} is damaged and is removed: {Reason}", file, ex.Message);
                Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogWarning(ex, "The report {File} cannot be read", file); }
        foreach (var report in kept.OrderBy(item => item.Date)) _waiting.Writer.TryWrite(report);
    }

    private void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogDebug(ex, "The report {File} stays on the disk", file); }
    }

    public async Task RunAsync(CancellationToken stopping)
    {
        var open = new List<ReceiverReport>();
        var pause = FirstPause;
        try
        {
            AddKept();
            while (true)
            {
                using (var next = CancellationTokenSource.CreateLinkedTokenSource(stopping))
                {
                    if (open.Count > 0) next.CancelAfter(pause);
                    try { await _waiting.Reader.WaitToReadAsync(next.Token); }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { }
                }
                pause = open.Count == 0 ? FirstPause : TimeSpan.FromSeconds(Math.Min(300, pause.TotalSeconds * 2));
                while (_waiting.Reader.TryRead(out var report))
                    if (open.All(item => item.Id != report.Id)) open.Add(report);
                await DeliverAsync(open, stopping);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Takes out of the list what the Primary has now, and what nobody needs any more.</summary>
    private async Task DeliverAsync(List<ReceiverReport> open, CancellationToken stopping)
    {
        var isAway = false;
        foreach (var report in open.ToList())
        {
            var isDone = false;
            if (!isAway)
                try { isDone = await DeliverAsync(report, stopping); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "The report about {Guest} could not be delivered", report.Guest);
                    // An answer about this one says nothing about the others; no answer does.
                    isAway = _isSecondary && ex is not HttpRequestException { StatusCode: not null };
                }
            if (!isDone && DateTimeOffset.UtcNow - report.Date <= (report.Snapshot is null ? GiveUpFailuresAfter : GiveUpVersionsAfter)) continue;
            Delete(PathOf(report));
            open.Remove(report);
        }
    }

    /// <returns>False when the Primary has it only in its memory, until the job ends that runs over the same access.</returns>
    private async Task<bool> DeliverAsync(ReceiverReport report, CancellationToken stopping)
    {
        if (!_isSecondary) return services.GetRequiredService<ProxmoxRuns>().Record(report);
        using var request = new HttpRequestMessage(HttpMethod.Post, _primaryEndpoint + "/api/secondary/proxmox-report") { Content = new ByteArrayContent(RepositoryJson.ToBytes(report)) };
        request.Headers.TryAddWithoutValidation("X-MatBu-Instance-Token", _token);
        // A few KB are answered at once or not at all; the client it shares with the transfers waits for minutes.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await clients.CreateClient("PrimaryConnection").SendAsync(request, limit.Token);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            logger.LogInformation("The Primary takes the report about {Guest} later", report.Guest);
            return false;
        }
        response.EnsureSuccessStatusCode();
        return true;
    }
}
