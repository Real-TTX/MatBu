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

    /// <summary>With the credentials and, for an encrypted target, with its key. Nobody writes there before somebody has said that the key is kept safely.</summary>
    public RepositoryTarget Describe(BackupObject target, bool isForWriting)
    {
        var place = PlaceOf(target);
        if (store.Query(data => RepositoryRules.FindKey(data, target)) is not { } stored) return place;
        if (isForWriting && stored.ConfirmedDate is null) throw new RepositoryException(ExplainUnconfirmed(store.Query(data => data.Objects.FirstOrDefault(item => item.Id == stored.ObjectId)) ?? target));
        var key = store.UnprotectTargetKey(stored)
            ?? throw new RepositoryKeyException($"Der Schlüssel des Ziels „{target.Name}“ ist nicht mehr lesbar. Bitte auf der Seite seines Repositorys den Wiederherstellungsschlüssel eingeben.", stored.KeyId);
        return place with { Encrypted = true, Key = key.ToRecoveryText() };
    }

    public static string ExplainUnconfirmed(BackupObject target) =>
        $"Das Ziel „{target.Name}“ ist verschlüsselt. Bitte zuerst auf der Seite seines Repositorys den Wiederherstellungsschlüssel aufbewahren und das bestätigen.";

    private RepositoryTarget PlaceOf(BackupObject target)
    {
        if (!CanHoldRepository(target.Kind)) throw new RepositoryException("Deduplizierende Backups brauchen als Ziel einen Ordner oder eine SMB-Freigabe.");
        var credential = target.Kind == ObjectKind.Smb ? store.GetSmbCredential(target.Id) : null;
        return new RepositoryTarget { Kind = target.Kind, Location = target.Location, Username = credential?.Username, Password = credential?.Password, Name = target.Name };
    }

    /// <summary>
    /// Whether this is the key of the repository that lies there; a <see cref="RepositoryKeyException"/> says no. The computer that has the repository compares it,
    /// nothing is read or changed.
    /// </summary>
    public async Task CheckKeyAsync(BackupObject target, RepositoryKey key, CancellationToken cancellationToken)
    {
        try
        {
            await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
                new RepositoryOpenOrder { Target = PlaceOf(target) with { Encrypted = true, Key = key.ToRecoveryText() }, Mode = RepositoryOpenMode.Existing }, cancellationToken);
        }
        // The key fits, but another MatBu has worked there until now: the next step is to take the repository over.
        catch (RepositoryOwnershipException) { }
    }

    public async Task<IRepositorySession> OpenAsync(BackupObject target, SessionRequest request, CancellationToken cancellationToken)
    {
        var isBackup = request.Purpose == SessionPurpose.Backup;
        return await OpenAsync(target, request, new RepositoryOpenOrder { Target = Describe(target, isBackup), Mode = isBackup ? RepositoryOpenMode.CreateIfNew : RepositoryOpenMode.Existing }, cancellationToken);
    }

    /// <summary>The repository for looking around in; where there never was one, a new one is made.</summary>
    public async Task<IRepositorySession> OpenOrCreateAsync(BackupObject target, CancellationToken cancellationToken) =>
        await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, new RepositoryOpenOrder { Target = Describe(target, isForWriting: true), Mode = RepositoryOpenMode.CreateIfNew }, cancellationToken);

    /// <summary>This MatBu works on the repository from now on, whoever did before.</summary>
    public async Task TakeOverAsync(BackupObject target, CancellationToken cancellationToken)
    {
        await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
            new RepositoryOpenOrder { Target = Describe(target, isForWriting: true), Mode = RepositoryOpenMode.TakeOver }, cancellationToken);
    }

    /// <summary>After somebody deleted the folder on purpose: the next backup may start a new repository. One that is there after all stays known.</summary>
    public async Task ForgetAsync(BackupObject target, CancellationToken cancellationToken)
    {
        try
        {
            await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
                new RepositoryOpenOrder { Target = Describe(target, isForWriting: false), Mode = RepositoryOpenMode.Existing, Forget = true }, cancellationToken);
        }
        catch (RepositoryNotFoundException) { }
    }

    private async Task<IRepositorySession> OpenAsync(BackupObject target, SessionRequest request, RepositoryOpenOrder order, CancellationToken cancellationToken)
    {
        var instance = store.Query(data => data.Instances.FirstOrDefault(item => item.Id == target.InstanceId))
            ?? throw new RepositoryException($"Die Instanz des Ziels „{target.Name}“ gibt es nicht mehr.");
        try
        {
            var session = await OpenAsync(instance, request, order, cancellationToken);
            RememberWantedKey(target.Id, "");
            return session;
        }
        catch (RepositoryKeyException ex) when (ex.KeyId.Length > 0)
        {
            // From now on the page of the repository asks for it.
            RememberWantedKey(target.Id, ex.KeyId);
            throw;
        }
    }

    private async Task<IRepositorySession> OpenAsync(MatBuInstance instance, SessionRequest request, RepositoryOpenOrder order, CancellationToken cancellationToken)
    {
        if (instance.Role == InstanceRole.Primary) return await OpenLocalAsync(host, request, order, cancellationToken);
        MatBuCapabilities.Require(instance, MatBuCapabilities.Repository);
        if (order.Target.Encrypted) MatBuCapabilities.Require(instance, MatBuCapabilities.RepositoryEncryption);
        return await relay.OpenAsync(instance.Id, request, System.Text.Encoding.UTF8.GetString(RepositoryJson.ToBytes(order)), cancellationToken);
    }

    private void RememberWantedKey(long objectId, string keyId)
    {
        var known = store.FindTargetKey(objectId);
        // Somebody has only tried another one.
        if (known is { IsEncrypted: true } && known.KeyId == keyId && store.UnprotectTargetKey(known) is not null) keyId = "";
        if ((known?.WantedKeyId ?? "") == keyId) return;
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            var stored = data.TargetKeys.FirstOrDefault(item => item.ObjectId == objectId);
            if (stored is null) data.TargetKeys.Add(stored = new TargetKey { Id = store.NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = objectId, CreateDate = now });
            (stored.WantedKeyId, stored.UpdateDate) = (keyId, now);
            if (keyId.Length == 0 && !stored.IsEncrypted) data.TargetKeys.Remove(stored);
        });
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
