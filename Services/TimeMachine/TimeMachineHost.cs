using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services.TimeMachine;

/// <summary>
/// Runs the Time Machine server of this MatBu as long as there is an access for it, on a Primary as on a Secondary: a Mac backs up to the MatBu beside it. It keeps
/// an eye on the space every access takes, because that is what a Mac is told when it asks how much is free.
/// </summary>
public sealed class TimeMachineHost(
    PersistentStore store,
    ISambaServer server,
    SambaFiles files,
    TimeMachineReports reports,
    ILogger<TimeMachineHost> logger,
    string dataPath) : BackgroundService
{
    public const string AnnouncementFile = "announce.json";
    private static readonly TimeSpan ReportWhileConnected = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MeasureUnused = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TurnPatience = TimeSpan.FromMinutes(1);

    private readonly string _folder = Path.Combine(dataPath, "time-machine");
    private readonly bool _isSecondary = MatBuRole.IsSecondary;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Dictionary<string, Share> _shares = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _written = new(StringComparer.Ordinal);
    private Dictionary<string, FolderUsage>? _known;
    /// <summary>Null until they are known. A Primary gets them a moment after its start, and before that nothing may be cleared away.</summary>
    private volatile TimeMachineSettings? _settings;
    private int _port;
    private string _error = "";
    private (string Key, long Date)? _reported;
    private bool _isPrimaryAway;

    /// <summary>An access as it is served at the moment.</summary>
    private sealed class Share(TimeMachineShare settings)
    {
        public TimeMachineShare Settings = settings;
        public string Message = "";
        public bool IsChecked;
        public bool HasFolder;
        public FolderUsage? Usage;
        public (long Free, long Total) Disk;
        public bool IsConnected;
        public bool IsDue = true;
        public long MeasuredAt;
        public TimeSpan MeasureTook;
        public long FreeWhenMeasured;
    }

    /// <summary>How long nothing is looked at; tests shorten it.</summary>
    internal TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(10);

    // ---- Settings and life --------------------------------------------------------------------------------------------------------

    /// <summary>These accesses count from now on. The answer says whether the server listens, and what every access takes.</summary>
    public async Task<TimeMachineState> ApplyAsync(TimeMachineSettings settings, CancellationToken cancellationToken)
    {
        if (!await _turn.WaitAsync(TurnPatience, cancellationToken)) throw new IOException("Der Time-Machine-Server ist noch beschäftigt. Antwortet die Platte des Ziels nicht?");
        try
        {
            var before = _settings ?? new TimeMachineSettings();
            _settings = settings;
            // A Secondary has to go on when it starts without its Primary: a Mac backs up every hour, whatever the line does.
            if (_isSecondary) Save(settings);
            await ArrangeAsync(cancellationToken);
            // Samba asks for the password only when a connection begins, and a connection keeps the folder it began with.
            var gone = before.Shares.Where(old => settings.Shares.All(item => item.Name != old.Name || item.PasswordHash != old.PasswordHash || item.Folder != old.Folder))
                .Select(item => SambaFiles.UserOf(item.Name)).ToHashSet(StringComparer.Ordinal);
            if (gone.Count > 0 && server.IsRunning)
                foreach (var session in (await server.GetSessionsAsync(cancellationToken)).Where(item => gone.Contains(item.User))) server.Disconnect(session.ProcessId);
            _signal.Release();
            return CreateState();
        }
        finally { _turn.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The second container of a split installation shares the data folder with the web container; only one of them may serve.
        if (MatBuRole.IsTransferWorker) return;
        if (_isSecondary) _settings = Load();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _turn.WaitAsync(stoppingToken);
                try
                {
                    if (_settings is not null) await ArrangeAsync(stoppingToken);
                    await LookForMacsAsync(stoppingToken);
                }
                finally { _turn.Release(); }
                await MeasureAsync(stoppingToken);
                await ReportAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Looking after the Time Machine server failed"); }
            try { await _signal.WaitAsync(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        await _turn.WaitAsync(CancellationToken.None);
        try { await server.StopAsync(); }
        catch (Exception ex) { logger.LogWarning(ex, "The Time Machine server could not be stopped cleanly"); }
        finally { _turn.Release(); }
    }

    /// <summary>Brings folders, files and the server in line with the settings. It runs again and again: a disk may come back, and a port may become free.</summary>
    private async Task ArrangeAsync(CancellationToken cancellationToken)
    {
        var settings = _settings!;
        foreach (var name in _shares.Keys.Where(name => settings.Shares.All(item => item.Name != name)).ToList()) _shares.Remove(name);
        // Whoever deletes an access and makes it again may begin anew, even where backups have been.
        if (Known.Keys.Any(folder => settings.Shares.All(item => item.Folder != folder)))
        {
            _known = Known.Where(known => settings.Shares.Any(item => item.Folder == known.Key)).ToDictionary();
            SaveKnown();
        }
        if (settings.Shares.Count == 0)
        {
            if (server.IsRunning)
            {
                await server.StopAsync();
                // Nothing of the last access stays behind, above all not what its password can be guessed from.
                WriteFiles(settings);
                logger.LogInformation("The Time Machine server has stopped: there is no access any more");
            }
            _error = "";
            Announce(settings);
            return;
        }

        Directory.CreateDirectory(_folder);
        foreach (var item in settings.Shares)
        {
            if (!_shares.TryGetValue(item.Name, out var share) || share.Settings.Folder != item.Folder) _shares[item.Name] = share = new Share(item) { Usage = Known.GetValueOrDefault(item.Folder) };
            share.Settings = item;
            Prepare(share);
        }
        try
        {
            WriteFiles(settings);
            if (server.IsRunning && _port != settings.Port) await server.StopAsync();
            if (!server.IsRunning)
            {
                await server.StartAsync(settings.Port, cancellationToken);
                _port = settings.Port;
                logger.LogInformation("Macs can back up with Time Machine to port {Port}", _port);
            }
            _error = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_error != ex.Message) logger.LogWarning(ex, "The Time Machine server could not be started; trying again");
            _error = ex.Message;
        }
        Announce(settings);
    }

    /// <summary>For the program that makes the server known in the network (<see cref="TimeMachineAnnouncer"/>): it runs in a container of its own.</summary>
    private void Announce(TimeMachineSettings settings)
    {
        var path = Path.Combine(_folder, AnnouncementFile);
        if (server.IsRunning) Write(path, Encoding.UTF8.GetString(RepositoryJson.ToBytes(new TimeMachineAnnouncement { Name = settings.ServerName, Port = settings.Port })), isPublic: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>The folder has to be there and to be able to hold what a Mac puts into it.</summary>
    private void Prepare(Share share)
    {
        var (location, folder) = (share.Settings.Location, share.Settings.Folder);
        try
        {
            if (!SambaFiles.IsUsablePath(folder)) throw new IOException($"Der Ordner „{location}“ lässt sich nicht freigeben: Er muss mit / beginnen und darf weder % noch Anführungszeichen enthalten.");
            if (!Directory.Exists(location)) throw new IOException($"Den Ordner „{location}“ gibt es nicht. Ist die Platte eingehängt?");
            if (!Directory.Exists(folder))
            {
                // On a disk that is not mounted a Mac would begin a new backup, in the wrong place and without the old ones.
                if (share.Settings.HasFolder || share.HasFolder || Known.ContainsKey(folder))
                    throw new IOException($"Die Backups von „{share.Settings.Name}“ sind nicht an ihrem Platz. Ist die Platte eingehängt? Sind sie absichtlich gelöscht, den Zugang löschen und neu anlegen.");
                Directory.CreateDirectory(folder);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (!share.IsChecked) TimeMachineFolder.RequireAttributes(folder);
            (share.IsChecked, share.HasFolder) = (true, true);
            // A new access can be used at once; what an old one takes has to be counted first.
            if (share.Usage is null && !Directory.EnumerateFileSystemEntries(folder).Any()) share.Usage = new FolderUsage();
            share.Disk = TimeMachineFolder.SpaceOf(folder);
            share.Message = share.Usage is null ? "Der belegte Platz wird gerade ermittelt." : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (share.Message != ex.Message) logger.LogWarning("Time Machine access {Access} cannot be used: {Reason}", share.Settings.Name, ex.Message);
            (share.Message, share.IsChecked, share.Disk) = (ex.Message, false, default);
        }
    }

    private void WriteFiles(TimeMachineSettings settings)
    {
        foreach (var folder in new[] { files.PeopleFolder, files.SpaceFolder, files.LockFolder, files.StateFolder }) Directory.CreateDirectory(folder);
        var usable = _shares.Values.Where(item => item.Message.Length == 0).ToList();
        if (File.Exists(files.SystemUserPath) && File.ReadAllText(files.SystemUserPath) is var users && SambaFiles.SystemUsers(users, settings.Shares) is var wanted && wanted != users)
            Write(files.SystemUserPath, wanted, isPublic: true);
        foreach (var share in usable)
        {
            var name = share.Settings.Name;
            WriteSpace(share);
            Write(files.SpaceScriptPath(name), files.SpaceScript(name), isProgram: true);
            Write(files.PersonPath(name), files.Person(share.Settings));
        }
        foreach (var path in Directory.EnumerateFiles(files.PeopleFolder).Where(path => usable.All(item => files.PersonPath(item.Settings.Name) != path)).ToList())
        {
            File.Delete(path);
            _written.Remove(path);
        }
        Write(files.UserMapPath, SambaFiles.UserMap(settings.Shares));
        Write(files.PasswordPath, SambaFiles.Passwords(settings.Shares));
        Write(files.ConfigurationPath, files.Configuration(settings.ServerName, settings.Port));
    }

    /// <summary>What the Mac hears when it asks how much is free, also in the middle of a backup.</summary>
    private void WriteSpace(Share share)
    {
        if (share.Usage is { } usage)
            Write(files.SpacePath(share.Settings.Name), SambaFiles.Space(share.Settings.LimitBytes, TimeMachineRules.FreeFor(share.Settings.LimitBytes, usage.Bytes, share.Disk.Free)));
    }

    /// <summary>Samba reads these files at any moment, so each one is replaced as a whole, and only when something in it has changed.</summary>
    private void Write(string path, string content, bool isPublic = false, bool isProgram = false)
    {
        if (_written.GetValueOrDefault(path) == content && File.Exists(path)) return;
        var temporary = path + ".new";
        File.WriteAllText(temporary, content);
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode own = UnixFileMode.UserRead | UnixFileMode.UserWrite, read = UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(temporary, isProgram ? own | UnixFileMode.UserExecute : isPublic ? own | read : own);
        }
        File.Move(temporary, path, overwrite: true);
        _written[path] = content;
    }

    // ---- What the Macs do ---------------------------------------------------------------------------------------------------------

    private async Task LookForMacsAsync(CancellationToken cancellationToken)
    {
        if (_shares.Count == 0) return;
        var users = server.IsRunning ? (await server.GetSessionsAsync(cancellationToken)).Where(item => item.HasShare).Select(item => item.User).ToHashSet(StringComparer.Ordinal) : [];
        foreach (var share in _shares.Values)
        {
            var isConnected = users.Contains(SambaFiles.UserOf(share.Settings.Name));
            // Once more after it has gone: the end of a backup counts as well.
            if (share.IsConnected != isConnected) share.IsDue = true;
            share.IsConnected = isConnected;
        }
    }

    /// <summary>Counts outside of the turn: a folder of some terabytes takes its time, and nothing has to wait for it.</summary>
    private async Task MeasureAsync(CancellationToken cancellationToken)
    {
        List<Share> shares;
        await _turn.WaitAsync(cancellationToken);
        try { shares = [.. _shares.Values.Where(item => item.IsChecked)]; }
        finally { _turn.Release(); }
        foreach (var share in shares)
        {
            var pause = !share.IsConnected || share.Usage is not { } known ? MeasureUnused : TimeMachineRules.FigureHolds(share.MeasureTook, CheckInterval,
                TimeMachineRules.FreeFor(share.Settings.LimitBytes, known.Bytes, share.Disk.Free), share.Disk.Free - share.FreeWhenMeasured);
            if (!share.IsDue && Stopwatch.GetElapsedTime(share.MeasuredAt) < pause) continue;
            var (begin, freeBefore) = (Stopwatch.GetTimestamp(), share.Disk.Free);
            FolderUsage usage;
            try { usage = await Task.Run(() => TimeMachineFolder.Measure(share.Settings.Folder, cancellationToken), cancellationToken); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The space of Time Machine access {Access} could not be counted", share.Settings.Name);
                continue;
            }
            await _turn.WaitAsync(cancellationToken);
            try
            {
                var isFirst = share.Usage is null;
                (share.Usage, share.IsDue, share.MeasuredAt, share.MeasureTook, share.FreeWhenMeasured) = (usage, false, Stopwatch.GetTimestamp(), Stopwatch.GetElapsedTime(begin), freeBefore);
                if (!_shares.TryGetValue(share.Settings.Name, out var current) || current != share) continue;
                Prepare(share);
                if (share.Message.Length > 0) continue;
                if (isFirst) WriteFiles(_settings!);
                else WriteSpace(share);
                Remember();
            }
            finally { _turn.Release(); }
        }
    }

    private TimeMachineState CreateState() => new()
    {
        IsRunning = server.IsRunning,
        Port = _settings?.Port ?? 0,
        Error = _error,
        Shares = [.. _shares.Values.OrderBy(item => item.Settings.Name, StringComparer.Ordinal).Select(item => new TimeMachineFigures
        {
            Name = item.Settings.Name,
            HasFolder = item.HasFolder,
            UsedBytes = item.Usage?.Bytes ?? 0,
            // Without a figure for what is used the last one stays.
            DiskFreeBytes = item.Usage is null ? 0 : item.Disk.Free,
            DiskTotalBytes = item.Usage is null ? 0 : item.Disk.Total,
            LastBackupDate = item.Usage?.LastBackup,
            LastWriteDate = item.Usage?.LastWrite,
            IsConnected = item.IsConnected,
            Message = item.Message
        })]
    };

    /// <summary>Tells the Primary when something has changed that somebody would notice, and once a minute while a Mac is connected.</summary>
    private async Task ReportAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        TimeMachineState state;
        try { state = CreateState(); }
        finally { _turn.Release(); }
        if (state.Shares.Count == 0) return;
        const long noticeable = 100_000_000, noticeableOnDisk = 1_000_000_000;
        var key = string.Join('\n', state.Shares.Select(item => $"{item.Name}|{item.HasFolder}|{item.UsedBytes / noticeable}|{item.DiskFreeBytes / noticeableOnDisk}|{item.DiskTotalBytes}|{item.LastBackupDate:O}|{item.IsConnected}|{item.Message}")
            .Prepend($"{state.IsRunning}|{state.Port}|{state.Error}"));
        if (_reported is { } last && last.Key == key && (Stopwatch.GetElapsedTime(last.Date) < ReportWhileConnected || state.Shares.All(item => !item.IsConnected))) return;
        try { await reports.DeliverAsync(state, cancellationToken); }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The Macs go on; the newest figures follow as soon as the Primary answers again.
            if (!_isPrimaryAway) logger.LogWarning("The Primary cannot be told about the Time Machine server at the moment: {Reason}", ex.Message);
            _isPrimaryAway = true;
            return;
        }
        (_isPrimaryAway, _reported) = (false, (key, Stopwatch.GetTimestamp()));
    }

    // ---- What is kept over a restart ----------------------------------------------------------------------------------------------

    private string SettingsPath => Path.Combine(_folder, "settings");
    private string UsagePath => Path.Combine(_folder, "usage.json");

    /// <summary>What the folders took last, so that a Mac can go on right after a restart although counting takes a while.</summary>
    private Dictionary<string, FolderUsage> Known
    {
        get
        {
            if (_known is not null) return _known;
            try { if (File.Exists(UsagePath)) return _known = RepositoryJson.FromBytes<Dictionary<string, FolderUsage>>(File.ReadAllBytes(UsagePath)); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { logger.LogWarning(ex, "The last figures of the Time Machine folders cannot be read; they are counted anew"); }
            return _known = [];
        }
    }

    private void Remember()
    {
        foreach (var share in _shares.Values.Where(item => item.Usage is not null && item.HasFolder)) Known[share.Settings.Folder] = share.Usage!;
        SaveKnown();
    }

    private void SaveKnown()
    {
        Directory.CreateDirectory(_folder);
        Write(UsagePath, Encoding.UTF8.GetString(RepositoryJson.ToBytes(Known)));
    }

    /// <summary>With what is worth as much as the passwords in it, so it is encrypted like everything of that kind.</summary>
    private void Save(TimeMachineSettings settings)
    {
        Directory.CreateDirectory(_folder);
        var temporary = SettingsPath + ".new";
        File.WriteAllText(temporary, store.ProtectSecondaryCommandPayload(Encoding.UTF8.GetString(RepositoryJson.ToBytes(settings))));
        File.Move(temporary, SettingsPath, overwrite: true);
    }

    private TimeMachineSettings? Load()
    {
        if (!File.Exists(SettingsPath)) return null;
        try { return RepositoryJson.FromBytes<TimeMachineSettings>(Encoding.UTF8.GetBytes(store.UnprotectSecondaryCommandPayload(File.ReadAllText(SettingsPath)))); }
        catch (Exception ex) when (ex is IOException or CryptographicException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "The settings of the Time Machine server cannot be read; the Primary sends them again");
            return null;
        }
    }
}

/// <summary>Brings what a server says to the pages: at the Primary directly, from a Secondary over HTTPS. Only the newest counts, so nothing is kept for later.</summary>
public sealed class TimeMachineReports(PersistentStore store, IHttpClientFactory clients)
{
    private readonly bool _isSecondary = MatBuRole.IsSecondary;
    private readonly string _primaryEndpoint = (Environment.GetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT") ?? "").TrimEnd('/');
    private readonly string _token = Environment.GetEnvironmentVariable("MATBU_INSTANCE_TOKEN") ?? "";

    public async Task DeliverAsync(TimeMachineState state, CancellationToken cancellationToken)
    {
        if (!_isSecondary)
        {
            if (store.Query(data => data.Instances.FirstOrDefault(item => item.Role == InstanceRole.Primary)) is { } primary) TimeMachineRules.Record(store, primary.Id, state);
            return;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, _primaryEndpoint + "/api/secondary/time-machine-report") { Content = new ByteArrayContent(RepositoryJson.ToBytes(state)) };
        request.Headers.TryAddWithoutValidation("X-MatBu-Instance-Token", _token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await clients.CreateClient("PrimaryConnection").SendAsync(request, limit.Token);
        response.EnsureSuccessStatusCode();
    }
}
