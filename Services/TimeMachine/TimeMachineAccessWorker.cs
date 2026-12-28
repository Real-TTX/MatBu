using System.Collections.Concurrent;
using System.Text;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services.TimeMachine;

/// <summary>
/// At the Primary: sees to it that every MatBu with a target Macs may back up to runs its server with the current accesses - this one directly, a Secondary by a
/// command. A changed limit or a moved target is brought there as well, because everything is compared again and again.
/// </summary>
public sealed class TimeMachineAccessWorker(
    PersistentStore store, RepositoryRelay relay, SecondaryCommandService commands, TimeMachineHost host, ILogger<TimeMachineAccessWorker> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CommandPatience = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<long, (string Fingerprint, string? Host)> _applied = new();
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
            catch (Exception ex) { logger.LogError(ex, "Looking after the Time Machine accesses failed"); }
            try { isWoken = await _signal.WaitAsync(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        await Task.WhenAll(_pushing.Values);
    }

    internal TimeMachineSettings SettingsFor(MatBuInstance instance)
    {
        var accesses = store.Query(data => data.TimeMachineAccesses.Where(item => item.Enabled)
            .Join(data.Objects.Where(item => item.InstanceId == instance.Id && item.Kind == ObjectKind.LocalFolder).ToList().Where(item => !RepositoryRules.IsEncrypted(data, item)), access => access.ObjectId, target => target.Id, (access, target) => (Access: access, target.Location))
            .OrderBy(item => item.Access.Name, StringComparer.Ordinal).ToList());
        return new TimeMachineSettings
        {
            ServerName = TimeMachineRules.ServerNameOf(instance.Name),
            Port = instance.TimeMachinePort,
            // Without its keys nobody gets in; an empty hash would be a password.
            Shares = [.. accesses.Select(item => (item.Access, item.Location, Hash: store.UnprotectTimeMachineHash(item.Access.ProtectedHash))).Where(item => item.Hash is { Length: 32 })
                .Select(item => new TimeMachineShare { Id = item.Access.Id, Name = item.Access.Name, PasswordHash = item.Hash!, Location = item.Location, LimitBytes = item.Access.LimitBytes, HasFolder = item.Access.HasFolder })]
        };
    }

    private async Task PushAsync(MatBuInstance instance, CancellationToken cancellationToken)
    {
        try
        {
            var settings = SettingsFor(instance);
            // Once the server has made the folder it knows so itself; that alone is no reason to send everything again.
            var fingerprint = (settings with { Shares = [.. settings.Shares.Select(item => item with { HasFolder = false })] }).Fingerprint();
            var isKnown = _applied.TryGetValue(instance.Id, out var applied) && applied.Fingerprint == fingerprint;
            ShowUnreadable(instance);
            ShowEncrypted(instance);
            if (instance.Role == InstanceRole.Primary)
            {
                if (isKnown) return;
                Remember(instance, fingerprint, hostId: null, await host.ApplyAsync(settings, cancellationToken));
                return;
            }
            // After a new start it goes on with what it had, but what it had may be old.
            var hostId = relay.HostOf(instance.Id);
            if (isKnown && (hostId is null || hostId == applied.Host)) return;
            var obstacle = MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.TimeMachine);
            if (obstacle is not null || !relay.IsConnected(instance.Id))
            {
                if (settings.Shares.Count > 0) Show(instance, obstacle ?? $"Wartet auf die Secondary „{instance.Name}“.");
                return;
            }
            var commandId = commands.Queue(instance.Id, SecondaryCommandKind.ConfigureTimeMachine, $"time-machine-{instance.Id}", settings);
            SecondaryCommand command;
            try { command = await commands.WaitForCompletionAsync(commandId, CommandPatience, cancellationToken); }
            finally
            {
                // A MatBu from before Time Machine cannot read a database with a command it does not know, and this one comes with every Secondary, also when nobody uses Time Machine.
                // One without an answer is sent again anyway.
                store.Update(data => data.SecondaryCommands.RemoveAll(item => item.Kind == SecondaryCommandKind.ConfigureTimeMachine && item.InstanceId == instance.Id));
            }
            if (command.State != "Completed") throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary hat nicht geantwortet." : command.Error);
            Remember(instance, fingerprint, hostId, RepositoryJson.FromBytes<TimeMachineState>(Encoding.UTF8.GetBytes(command.ResultJson)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The Time Machine accesses could not be brought to instance {Instance}", instance.Name);
            Show(instance, ex.Message);
        }
    }

    private void Remember(MatBuInstance instance, string fingerprint, string? hostId, TimeMachineState state)
    {
        _applied[instance.Id] = (fingerprint, hostId);
        TimeMachineRules.Record(store, instance.Id, state);
    }

    /// <summary>After a move without the folder with the keys the passwords are lost, and the page has to say so.</summary>
    private void ShowUnreadable(MatBuInstance instance)
    {
        var names = store.Query(data => data.TimeMachineAccesses.Where(item => item.Enabled && data.Objects.Any(target => target.Id == item.ObjectId && target.InstanceId == instance.Id)).ToList())
            .Where(item => store.UnprotectTimeMachineHash(item.ProtectedHash) is null).Select(item => item.Name).ToHashSet();
        if (names.Count > 0) Show(instance, "Das Passwort ist nicht mehr lesbar. Bitte ein neues Passwort erzeugen.", names);
    }

    /// <summary>An encrypted repository lies in their folder now: the server leaves these accesses out, and a Mac that stops backing up must not look ready.</summary>
    private void ShowEncrypted(MatBuInstance instance)
    {
        var names = store.Query(data => data.TimeMachineAccesses.Where(item => item.Enabled).ToList()
            .Where(item => data.Objects.FirstOrDefault(target => target.Id == item.ObjectId && target.InstanceId == instance.Id) is { } target && RepositoryRules.IsEncrypted(data, target)).Select(item => item.Name).ToHashSet());
        if (names.Count > 0) Show(instance, Logic.TimeMachineLogic.NotEncrypted, names);
    }

    /// <summary>For the page of the target: why the accesses there cannot be used at the moment.</summary>
    private void Show(MatBuInstance instance, string message, IReadOnlySet<string>? names = null)
    {
        bool IsMeant(AppData data, TimeMachineAccess access) => access.Enabled && (names is null || names.Contains(access.Name)) && data.Objects.Any(item => item.Id == access.ObjectId && item.InstanceId == instance.Id);
        if (!store.Query(data => data.TimeMachineAccesses.Any(item => item.ServerMessage != message && IsMeant(data, item)))) return;
        store.Update(data =>
        {
            foreach (var access in data.TimeMachineAccesses.Where(item => IsMeant(data, item)))
                (access.ServerMessage, access.IsReady, access.IsConnected, access.ServerDate) = (message, false, false, DateTimeOffset.UtcNow);
        });
    }
}
