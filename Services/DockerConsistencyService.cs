using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace MatBu.Services;

public sealed record BackupConsistencySettings(
    Models.BackupConsistencyMode Mode,
    string ContainerNames,
    string PreCommand,
    string PostCommand,
    int TimeoutSeconds)
{
    public static BackupConsistencySettings FromTask(Models.BackupTask task) => new(
        task.ConsistencyMode,
        task.ConsistencyContainerNames,
        task.PreBackupCommand,
        task.PostBackupCommand,
        Math.Clamp(task.ConsistencyTimeoutSeconds, 5, 900));
}

public sealed record DockerConsistencyLease(
    string Id,
    Models.BackupConsistencyMode Mode,
    IReadOnlyList<string> PausedContainerIds,
    string ExecContainer);

public sealed class DockerConsistencyService
{
    private readonly ILogger<DockerConsistencyService> _logger;
    private readonly IDataProtector _protector;
    private readonly string _leasePath;
    private readonly object _leaseGate = new();
    /// <summary>The leases of the backups that run in this process.</summary>
    private readonly HashSet<string> _inUse = [];
    private bool _isRepeating;
    private static readonly JsonSerializerOptions LeaseJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public DockerConsistencyService(ILogger<DockerConsistencyService> logger, IHostEnvironment environment, IDataProtectionProvider protectionProvider)
    {
        _logger = logger;
        _protector = protectionProvider.CreateProtector("MatBu.DockerConsistencyLeases.v1");
        var directory = Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? Path.Combine(environment.ContentRootPath, "data");
        Directory.CreateDirectory(directory);
        _leasePath = Path.Combine(directory, "consistency-leases.protected");
    }

    /// <summary>When a container that could not be released is tried again; tests shorten it.</summary>
    internal TimeSpan RepeatAfter { get; set; } = TimeSpan.FromMinutes(1);

    public async Task<DockerConsistencyLease> BeginAsync(BackupConsistencySettings settings, CancellationToken cancellationToken)
    {
        if (settings.Mode == Models.BackupConsistencyMode.None)
            return new("", settings.Mode, [], "");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        var lease = settings.Mode switch
        {
            Models.BackupConsistencyMode.DockerPause => await PlanPauseAsync(settings, timeout.Token),
            Models.BackupConsistencyMode.DockerExec => await PlanCommandsAsync(settings, timeout.Token),
            _ => throw new InvalidOperationException("Unbekannter Konsistenzmodus.")
        };
        // On the disk before the first container stands still: whatever happens from here on, somebody knows that it has to go on.
        Persist(settings, lease);
        try
        {
            if (lease.Mode == Models.BackupConsistencyMode.DockerPause) await PauseAllAsync(lease.PausedContainerIds, timeout.Token);
            else if (!string.IsNullOrWhiteSpace(settings.PreCommand)) await ExecAsync(lease.ExecContainer, settings.PreCommand, timeout.Token);
            return lease;
        }
        catch
        {
            // Docker may still pause a container although nobody waits for the answer any more, so that lease stays until a second look.
            var isOver = lease.Mode == Models.BackupConsistencyMode.DockerExec;
            try { await ReleaseAsync(settings, lease, CancellationToken.None); }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Docker consistency lease {LeaseId} could not be rolled back", lease.Id);
                isOver = exception is DockerHookException;
            }
            if (isOver) RemovePersisted(lease.Id);
            else ReleaseLater(lease);
            throw;
        }
    }

    public async Task EndAsync(BackupConsistencySettings settings, DockerConsistencyLease lease, CancellationToken cancellationToken)
    {
        if (lease.Mode == Models.BackupConsistencyMode.None) return;
        try { await ReleaseAsync(settings, lease, cancellationToken); }
        catch (DockerHookException)
        {
            // It ran. The error is in the job, and the next attempt runs it again.
            RemovePersisted(lease.Id);
            throw;
        }
        catch
        {
            ReleaseLater(lease);
            throw;
        }
        RemovePersisted(lease.Id);
    }

    /// <summary>Releases what a process that is gone, or a failed attempt, has left. What cannot be released now is tried again every minute.</summary>
    public async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        if (!await ReleaseUnusedAsync(cancellationToken)) RepeatLater();
    }

    /// <summary>False when something is left.</summary>
    private async Task<bool> ReleaseUnusedAsync(CancellationToken cancellationToken)
    {
        foreach (var item in Unused())
        {
            try
            {
                await ReleaseAsync(item.Settings, item.Lease, cancellationToken);
                _logger.LogWarning("Recovered unfinished Docker consistency lease {LeaseId} ({Mode})", item.Lease.Id, item.Lease.Mode);
            }
            // A command that never succeeds is not repeated for ever; a paused container is.
            catch (Exception exception) when (item.Lease.Mode == Models.BackupConsistencyMode.DockerExec && item.CreateDate < DateTimeOffset.UtcNow.AddDays(-1))
            {
                _logger.LogError(exception, "Docker consistency lease {LeaseId} is given up", item.Lease.Id);
            }
            catch (Exception exception)
            {
                _logger.LogWarning("Docker consistency lease {LeaseId} could not be released yet: {Message}", item.Lease.Id, exception.Message);
                continue;
            }
            RemovePersisted(item.Lease.Id);
        }
        return Unused().Count == 0;
    }

    private void RepeatLater()
    {
        lock (_leaseGate)
        {
            if (_isRepeating) return;
            _isRepeating = true;
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(RepeatAfter);
                try { await ReleaseUnusedAsync(CancellationToken.None); }
                catch (Exception exception) { _logger.LogWarning(exception, "Docker consistency leases could not be released yet"); }
                lock (_leaseGate)
                {
                    if (Unused().Count > 0) continue;
                    _isRepeating = false;
                    return;
                }
            }
        });
    }

    private async Task ReleaseAsync(BackupConsistencySettings settings, DockerConsistencyLease lease, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        if (lease.Mode == Models.BackupConsistencyMode.DockerPause)
        {
            await UnpauseAllAsync(lease.PausedContainerIds, timeout.Token);
            return;
        }
        if (string.IsNullOrWhiteSpace(settings.PostCommand)) return;
        using var client = CreateDockerClient();
        if (await InspectAsync(client, lease.ExecContainer, timeout.Token) is not null) await ExecAsync(lease.ExecContainer, settings.PostCommand, timeout.Token);
    }

    /// <summary>The containers to pause. One that stands still already was paused by somebody else, who also decides when it goes on.</summary>
    private static async Task<DockerConsistencyLease> PlanPauseAsync(BackupConsistencySettings settings, CancellationToken cancellationToken)
    {
        var names = ParseContainers(settings.ContainerNames);
        if (names.Count == 0) throw new InvalidOperationException("Für Docker Pause ist mindestens ein Container erforderlich.");
        var ids = new List<string>();
        using var client = CreateDockerClient();
        foreach (var name in names)
        {
            var container = await InspectAsync(client, name, cancellationToken) ?? throw NotFound(name);
            EnsureNotSelf(container);
            if (container.State.Paused || ids.Contains(container.Id)) continue;
            if (!container.State.Running) throw new InvalidOperationException($"Container '{name}' läuft nicht und kann nicht pausiert werden.");
            ids.Add(container.Id);
        }
        return new(Guid.NewGuid().ToString("N"), Models.BackupConsistencyMode.DockerPause, ids, "");
    }

    private static async Task PauseAllAsync(IReadOnlyList<string> containerIds, CancellationToken cancellationToken)
    {
        using var client = CreateDockerClient();
        foreach (var id in containerIds)
        {
            using var response = await client.PostAsync($"/v1.41/containers/{Uri.EscapeDataString(id)}/pause", null, cancellationToken);
            response.EnsureSuccessStatusCode();
        }
    }

    private static async Task<DockerConsistencyLease> PlanCommandsAsync(BackupConsistencySettings settings, CancellationToken cancellationToken)
    {
        var names = ParseContainers(settings.ContainerNames);
        if (names.Count != 1) throw new InvalidOperationException("Für Docker Exec muss genau ein Container angegeben werden.");
        using var client = CreateDockerClient();
        var container = await InspectAsync(client, names[0], cancellationToken) ?? throw NotFound(names[0]);
        EnsureNotSelf(container);
        if (!container.State.Running || container.State.Paused) throw new InvalidOperationException($"Container '{names[0]}' ist nicht ausführbar.");
        if (string.IsNullOrWhiteSpace(settings.PreCommand) && string.IsNullOrWhiteSpace(settings.PostCommand))
            throw new InvalidOperationException("Für Docker Exec ist mindestens ein Pre- oder Post-Kommando erforderlich.");
        return new(Guid.NewGuid().ToString("N"), Models.BackupConsistencyMode.DockerExec, [], container.Id);
    }

    private static async Task ExecAsync(string containerId, string command, CancellationToken cancellationToken)
    {
        using var client = CreateDockerClient();
        var createdResponse = await client.PostAsJsonAsync($"/v1.41/containers/{Uri.EscapeDataString(containerId)}/exec", new
        {
            AttachStdout = true,
            AttachStderr = true,
            Tty = true,
            Cmd = new[] { "/bin/sh", "-c", command }
        }, cancellationToken);
        createdResponse.EnsureSuccessStatusCode();
        var created = await createdResponse.Content.ReadFromJsonAsync<DockerExecCreate>(cancellationToken: cancellationToken)
            ?? throw new IOException("Docker lieferte keine Exec-ID.");
        using var started = await client.PostAsJsonAsync($"/v1.41/exec/{created.Id}/start", new { Detach = false, Tty = true }, cancellationToken);
        var output = await started.Content.ReadAsStringAsync(cancellationToken);
        started.EnsureSuccessStatusCode();
        var inspected = await client.GetFromJsonAsync<DockerExecInspect>($"/v1.41/exec/{created.Id}/json", cancellationToken)
            ?? throw new IOException("Docker lieferte keinen Exec-Status.");
        if (inspected.ExitCode != 0) throw new DockerHookException($"Docker Hook endete mit Exit-Code {inspected.ExitCode}: {Limit(output)}");
    }

    private static async Task UnpauseAllAsync(IReadOnlyCollection<string> containerIds, CancellationToken cancellationToken)
    {
        if (containerIds.Count == 0) return;
        using var client = CreateDockerClient();
        List<Exception>? errors = null;
        foreach (var id in containerIds.Reverse())
        {
            try
            {
                // Removed, restarted or continued by hand in the meantime.
                if (await InspectAsync(client, id, cancellationToken) is not { State.Paused: true }) continue;
                using var response = await client.PostAsync($"/v1.41/containers/{Uri.EscapeDataString(id)}/unpause", null, cancellationToken);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception exception) { (errors ??= []).Add(exception); }
        }
        if (errors is not null) throw new AggregateException("Mindestens ein Docker-Container konnte nicht fortgesetzt werden.", errors);
    }

    private static InvalidOperationException NotFound(string name) => new($"Docker-Container '{name}' wurde nicht gefunden.");

    /// <summary>Null when there is no such container.</summary>
    private static async Task<DockerContainerInspect?> InspectAsync(HttpClient client, string name, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync($"/v1.41/containers/{Uri.EscapeDataString(name)}/json", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DockerContainerInspect>(cancellationToken: cancellationToken)
            ?? throw new IOException($"Docker lieferte keinen Status für Container '{name}'.");
    }

    private static void EnsureNotSelf(DockerContainerInspect container)
    {
        var self = Environment.GetEnvironmentVariable("HOSTNAME") ?? "";
        if (!string.IsNullOrWhiteSpace(self) && container.Id.StartsWith(self, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MatBu kann den Container, in dem der aktive Worker läuft, nicht pausieren oder per Hook verändern.");
    }

    private static IReadOnlyList<string> ParseContainers(string value) => (value ?? "")
        .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private void Persist(BackupConsistencySettings settings, DockerConsistencyLease lease)
    {
        lock (_leaseGate)
        {
            var entries = ReadPersistedLocked().ToList();
            entries.RemoveAll(item => item.Lease.Id == lease.Id);
            entries.Add(new PersistedLease(settings, lease, DateTimeOffset.UtcNow));
            WritePersistedLocked(entries);
            _inUse.Add(lease.Id);
        }
    }

    /// <summary>The backup is over, but its lease is not.</summary>
    private void ReleaseLater(DockerConsistencyLease lease)
    {
        lock (_leaseGate) _inUse.Remove(lease.Id);
        RepeatLater();
    }

    private void RemovePersisted(string id)
    {
        lock (_leaseGate)
        {
            _inUse.Remove(id);
            var entries = ReadPersistedLocked().ToList();
            if (entries.RemoveAll(item => item.Lease.Id == id) == 0) return;
            try { WritePersistedLocked(entries); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The containers run again, that is what counts; the entry goes with the next look.
                _logger.LogWarning(exception, "Docker consistency lease {LeaseId} could not be removed yet", id);
                RepeatLater();
            }
        }
    }

    /// <summary>The leases no backup in this process works with.</summary>
    private IReadOnlyList<PersistedLease> Unused()
    {
        lock (_leaseGate) return [.. ReadPersistedLocked().Where(item => !_inUse.Contains(item.Lease.Id))];
    }

    private IReadOnlyList<PersistedLease> ReadPersistedLocked()
    {
        if (!File.Exists(_leasePath)) return [];
        try
        {
            var json = _protector.Unprotect(File.ReadAllText(_leasePath));
            return JsonSerializer.Deserialize<List<PersistedLease>>(json, LeaseJson) ?? [];
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Protected Docker consistency lease file could not be read");
            return [];
        }
    }

    private void WritePersistedLocked(IReadOnlyCollection<PersistedLease> entries)
    {
        if (entries.Count == 0)
        {
            File.Delete(_leasePath);
            return;
        }
        DurableFile.Write(_leasePath, _protector.Protect(JsonSerializer.Serialize(entries, LeaseJson)));
    }

    private static HttpClient CreateDockerClient()
    {
        var socketPath = Environment.GetEnvironmentVariable("DOCKER_SOCKET_PATH") ?? "/var/run/docker.sock";
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var endpoint = new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath);
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, 0);
                await socket.ConnectAsync(endpoint, cancellationToken);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
        };
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost"), Timeout = Timeout.InfiniteTimeSpan };
    }

    private static string Limit(string value) => string.IsNullOrWhiteSpace(value) ? "keine Ausgabe" : value.Trim().Length <= 500 ? value.Trim() : value.Trim()[..500];
    private sealed record DockerContainerInspect(string Id, string Name, DockerContainerState State);
    private sealed record DockerContainerState(bool Running, bool Paused);
    private sealed record DockerExecCreate(string Id);
    private sealed record DockerExecInspect(bool Running, long ExitCode);
    /// <summary>The command of the user ran, and failed.</summary>
    private sealed class DockerHookException(string message) : InvalidOperationException(message);

    private sealed record PersistedLease(BackupConsistencySettings Settings, DockerConsistencyLease Lease, DateTimeOffset CreateDate);
}
