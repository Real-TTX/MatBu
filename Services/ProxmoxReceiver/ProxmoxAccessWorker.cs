using System.Collections.Concurrent;
using System.Text;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// At the Primary: sees to it that every MatBu with a repository Proxmox may write into runs its receiver with the current accesses - this one directly, a Secondary
/// by a command. A changed password of a share or a moved target is brought there as well, because everything is compared again and again.
/// </summary>
public sealed class ProxmoxAccessWorker(
    PersistentStore store, RepositoryAccess repositories, RepositoryRelay relay, SecondaryCommandService commands, ProxmoxReceiverHost host, ILogger<ProxmoxAccessWorker> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RepeatAfterError = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CommandPatience = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<long, (string Fingerprint, string? Host, ReceiverState State, DateTimeOffset Date)> _applied = new();
    private readonly ConcurrentDictionary<long, Task> _pushing = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly bool _isActive = !MatBuRole.IsSecondary && !MatBuRole.IsTransferWorker;

    /// <summary>Somebody has just changed an access.</summary>
    public void Wake() => _signal.Release();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_isActive) return;
        var isWoken = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var instance in store.Query(data => data.Instances.Where(item => item.Enabled).ToList()))
                {
                    if (!_pushing.TryGetValue(instance.Id, out var running) || running.IsCompleted) _pushing[instance.Id] = PushAsync(instance, stoppingToken);
                    // Something was changed while the last change is still on its way: look again as soon as that has arrived.
                    else if (isWoken) _ = running.ContinueWith(_ => _signal.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            catch (Exception ex) { logger.LogError(ex, "Looking after the Proxmox accesses failed"); }
            try { isWoken = await _signal.WaitAsync(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        await Task.WhenAll(_pushing.Values);
    }

    internal ReceiverSettings SettingsFor(long instanceId)
    {
        var accesses = store.Query(data => data.ProxmoxAccesses.Where(item => item.Enabled)
            .Join(data.Objects.Where(item => item.InstanceId == instanceId && RepositoryAccess.CanHoldRepository(item.Kind)), access => access.ObjectId, target => target.Id, (access, target) => (Access: access, Target: target))
            .OrderBy(item => item.Access.Name, StringComparer.Ordinal).ToList());
        return new ReceiverSettings
        {
            Accesses = [.. accesses.Where(item => FindObstacle(item.Target) is null)
                .Select(item => new ReceiverAccess { Name = item.Access.Name, TokenId = item.Access.TokenId, SecretHash = item.Access.SecretHash, Target = repositories.Describe(item.Target, isForWriting: true) })]
        };
    }

    /// <summary>Why nothing may be written to an encrypted target yet (its key is not confirmed or not readable, its Secondary is too old); null when it may.</summary>
    private string? FindObstacle(BackupObject target)
    {
        try
        {
            if (!repositories.Describe(target, isForWriting: true).Encrypted) return null;
            return store.Query(data => data.Instances.FirstOrDefault(item => item.Id == target.InstanceId)) is { } instance ? MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.RepositoryEncryption) : null;
        }
        catch (RepositoryException ex) { return ex.Message; }
    }

    private async Task PushAsync(MatBuInstance instance, CancellationToken cancellationToken)
    {
        try
        {
            ShowObstacles(instance);
            var settings = SettingsFor(instance.Id);
            var fingerprint = settings.Fingerprint();
            var isKnown = _applied.TryGetValue(instance.Id, out var applied) && applied.Fingerprint == fingerprint;
            if (instance.Role == InstanceRole.Primary)
            {
                var state = isKnown ? host.State : await host.ApplyAsync(settings, cancellationToken);
                if (!isKnown || state != applied.State) Remember(instance, fingerprint, hostId: null, state);
                return;
            }
            // After a new start it may have lost its settings, or not have got its port.
            var hostId = relay.HostOf(instance.Id);
            isKnown &= hostId is null || hostId == applied.Host;
            if (isKnown && (applied.State.Error.Length == 0 || DateTimeOffset.UtcNow - applied.Date < RepeatAfterError)) return;
            var obstacle = MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.ProxmoxReceiver);
            if (obstacle is not null || !relay.IsConnected(instance.Id))
            {
                if (settings.Accesses.Count > 0 && !isKnown) Show(instance, null, obstacle ?? $"Wartet auf die Secondary „{instance.Name}“.");
                return;
            }
            var commandId = commands.Queue(instance.Id, SecondaryCommandKind.ConfigureProxmoxReceiver, $"proxmox-receiver-{instance.Id}", settings);
            var command = await commands.WaitForCompletionAsync(commandId, CommandPatience, cancellationToken);
            if (command.State != "Completed") throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary hat nicht geantwortet." : command.Error);
            var answer = RepositoryJson.FromBytes<ReceiverState>(Encoding.UTF8.GetBytes(command.ResultJson));
            // It becomes part of a command that an administrator runs as root on a Proxmox host.
            if (answer.Fingerprint.Length > 0 && !ProxmoxCertificate.IsFingerprint(answer.Fingerprint)) throw new InvalidDataException($"Die Secondary „{instance.Name}“ meldet einen ungültigen Fingerabdruck.");
            Remember(instance, fingerprint, hostId, answer);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The Proxmox accesses could not be brought to instance {Instance}", instance.Name);
            Show(instance, null, ex.Message);
        }
    }

    private void Remember(MatBuInstance instance, string fingerprint, string? hostId, ReceiverState state)
    {
        _applied[instance.Id] = (fingerprint, hostId, state, DateTimeOffset.UtcNow);
        Show(instance, state, state.Error.Length > 0 ? $"Der Empfang auf „{instance.Name}“ läuft nicht: {state.Error}" : "");
    }

    private List<BackupObject> TargetsAt(MatBuInstance instance) => store.Query(data =>
    {
        var used = data.ProxmoxAccesses.Select(item => item.ObjectId).ToHashSet();
        return data.Objects.Where(item => item.InstanceId == instance.Id && used.Contains(item.Id) && RepositoryAccess.CanHoldRepository(item.Kind)).ToList();
    });

    private void ShowObstacles(MatBuInstance instance)
    {
        foreach (var target in TargetsAt(instance))
        {
            if (FindObstacle(target) is not { } obstacle || store.Query(data => data.ProxmoxAccesses.All(item => item.ObjectId != target.Id || item.ReceiverMessage == obstacle))) continue;
            store.Update(data =>
            {
                foreach (var access in data.ProxmoxAccesses.Where(item => item.ObjectId == target.Id)) (access.ReceiverMessage, access.ReceiverDate) = (obstacle, DateTimeOffset.UtcNow);
            });
        }
    }

    /// <summary>For the page of the repository.</summary>
    private void Show(MatBuInstance instance, ReceiverState? state, string message)
    {
        var ids = TargetsAt(instance).Where(item => FindObstacle(item) is null).Select(item => item.Id).ToHashSet();
        if (!store.Query(data => data.ProxmoxAccesses.Any(item => ids.Contains(item.ObjectId) && (state is not null || item.ReceiverMessage != message)))) return;
        store.Update(data =>
        {
            foreach (var access in data.ProxmoxAccesses.Where(item => ids.Contains(item.ObjectId)))
            {
                (access.ReceiverMessage, access.ReceiverDate) = (message, DateTimeOffset.UtcNow);
                if (state is { Fingerprint.Length: > 0 }) (access.ReceiverPort, access.ReceiverFingerprint) = (state.Port, state.Fingerprint);
            }
        });
    }
}
