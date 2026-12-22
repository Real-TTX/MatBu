using MatBu.Data;
using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>What the Primary asks a Secondary to open; carried by <see cref="RepositoryRelay"/>.</summary>
public sealed record RepositoryOpenOrder
{
    public RepositoryTarget Target { get; init; } = new();
    public RepositoryOpenMode Mode { get; init; }
    /// <summary>Forget what was known about this place first (<see cref="RepositoryHost.ForgetAsync"/>).</summary>
    public bool Forget { get; init; }
}

/// <summary>For the Primary: the repository of a target object, wherever it lies - on this computer or behind a Secondary.</summary>
public sealed class RepositoryAccess(PersistentStore store, RepositoryHost host, RepositoryRelay relay)
{
    public static bool CanHoldRepository(ObjectKind kind) => kind is ObjectKind.LocalFolder or ObjectKind.Smb;

    public RepositoryTarget Describe(BackupObject target)
    {
        if (!CanHoldRepository(target.Kind)) throw new RepositoryException("Deduplizierende Backups brauchen als Ziel einen Ordner oder eine SMB-Freigabe.");
        var credential = target.Kind == ObjectKind.Smb ? store.GetSmbCredential(target.Id) : null;
        return new RepositoryTarget { Kind = target.Kind, Location = target.Location, Username = credential?.Username, Password = credential?.Password, Name = target.Name };
    }

    public Task<IRepositorySession> OpenAsync(BackupObject target, SessionRequest request, CancellationToken cancellationToken) =>
        OpenAsync(target, request, new RepositoryOpenOrder
        {
            Target = Describe(target),
            Mode = request.Purpose == SessionPurpose.Backup ? RepositoryOpenMode.CreateIfNew : RepositoryOpenMode.Existing
        }, cancellationToken);

    /// <summary>The repository for looking around in; where there never was one, a new one is made.</summary>
    public Task<IRepositorySession> OpenOrCreateAsync(BackupObject target, CancellationToken cancellationToken) =>
        OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, new RepositoryOpenOrder { Target = Describe(target), Mode = RepositoryOpenMode.CreateIfNew }, cancellationToken);

    /// <summary>This MatBu works on the repository from now on, whoever did before.</summary>
    public async Task TakeOverAsync(BackupObject target, CancellationToken cancellationToken)
    {
        await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
            new RepositoryOpenOrder { Target = Describe(target), Mode = RepositoryOpenMode.TakeOver }, cancellationToken);
    }

    /// <summary>After somebody deleted the folder on purpose: the next backup may start a new repository. One that is there after all stays known.</summary>
    public async Task ForgetAsync(BackupObject target, CancellationToken cancellationToken)
    {
        try
        {
            await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
                new RepositoryOpenOrder { Target = Describe(target), Mode = RepositoryOpenMode.Existing, Forget = true }, cancellationToken);
        }
        catch (RepositoryNotFoundException) { }
    }

    private async Task<IRepositorySession> OpenAsync(BackupObject target, SessionRequest request, RepositoryOpenOrder order, CancellationToken cancellationToken)
    {
        var instance = store.Query(data => data.Instances.FirstOrDefault(item => item.Id == target.InstanceId))
            ?? throw new RepositoryException($"Die Instanz des Ziels „{target.Name}“ gibt es nicht mehr.");
        if (instance.Role == InstanceRole.Primary) return await OpenLocalAsync(host, request, order, cancellationToken);
        MatBuCapabilities.Require(instance, MatBuCapabilities.Repository);
        return await relay.OpenAsync(instance.Id, request, System.Text.Encoding.UTF8.GetString(RepositoryJson.ToBytes(order)), cancellationToken);
    }

    /// <summary>On the computer that has the repository (the Primary itself, or a Secondary for its Primary).</summary>
    public static async Task<IRepositorySession> OpenLocalAsync(RepositoryHost host, SessionRequest request, RepositoryOpenOrder order, CancellationToken cancellationToken)
    {
        if (order.Forget) await host.ForgetAsync(order.Target, cancellationToken);
        return await (await host.OpenAsync(order.Target, order.Mode, cancellationToken)).OpenSessionAsync(request, cancellationToken);
    }

    public static async Task<IRepositorySession> OpenLocalAsync(RepositoryHost host, SessionRequest request, string order, CancellationToken cancellationToken) =>
        await OpenLocalAsync(host, request, RepositoryJson.FromBytes<RepositoryOpenOrder>(System.Text.Encoding.UTF8.GetBytes(order)), cancellationToken);
}
