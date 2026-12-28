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

    /// <summary>
    /// With the credentials and, for an encrypted target, with its key. Nobody writes there before somebody has said that the key is kept safely, nor while it is missing:
    /// also when the repository is gone, or a readable one would begin at a target that everybody takes for an encrypted one.
    /// </summary>
    public RepositoryTarget Describe(BackupObject target, bool isForWriting)
    {
        var place = PlaceOf(target);
        if (store.Query(data => RepositoryRules.FindKey(data, target)) is not { } stored) return place;
        var key = store.UnprotectTargetKey(stored);
        if (isForWriting)
        {
            // A confirmed key may fit again: for a while another folder was mounted there.
            if (key is null || stored is { IsKeyMissing: true, ConfirmedDate: null })
                throw new RepositoryKeyException($"Für das Ziel „{target.Name}“ fehlt der Schlüssel. Bitte auf der Seite seines Repositorys den Wiederherstellungsschlüssel eingeben oder dort neu anfangen.", stored.FoundKeyId);
            if (stored.ConfirmedDate is null) throw new RepositoryException(ExplainUnconfirmed(store.Query(data => data.Objects.FirstOrDefault(item => item.Id == stored.ObjectId)) ?? target));
        }
        // Whoever only reads without a key hears from the repository itself that it needs one, or that it is gone.
        return key is null ? place : place with { Encrypted = true, Key = key.ToRecoveryText() };
    }

    public static string ExplainUnconfirmed(BackupObject target) =>
        $"Das Ziel „{target.Name}“ ist verschlüsselt. Bitte zuerst auf der Seite seines Repositorys den Wiederherstellungsschlüssel aufbewahren und das bestätigen.";

    /// <summary>
    /// The key for the lists of files a computer keeps while it backs up to this target or restores from it. A computer with an encrypted target keeps nothing readably, also
    /// about a job that goes elsewhere: its files may lie in the encrypted one as well. Null when no encrypted target has to do with it.
    /// </summary>
    public string? StateKeyFor(long instanceId, BackupObject target)
    {
        var stored = store.Query(data => RepositoryRules.FindKey(data, target) is { HasKey: true } own ? own
            : data.TargetKeys.Where(item => item.HasKey && data.Objects.Any(place => place.Id == item.ObjectId && place.InstanceId == instanceId)).MinBy(item => item.Id));
        return stored is null ? null : store.UnprotectTargetKey(stored)?.ForState().ToRecoveryText();
    }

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
            await using var session = await OpenAsGivenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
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

    /// <summary>
    /// This MatBu works on the repository from now on, whoever did before. Nothing new is made, so a key nobody has confirmed yet is no obstacle: it does not fit, and the page
    /// asks for the right one.
    /// </summary>
    public async Task TakeOverAsync(BackupObject target, CancellationToken cancellationToken)
    {
        await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
            new RepositoryOpenOrder { Target = Describe(target, isForWriting: false), Mode = RepositoryOpenMode.TakeOver }, cancellationToken);
    }

    /// <summary>
    /// After somebody deleted the folder on purpose: the next backup may start a new repository. One that is there after all stays known. An encrypted target stays one:
    /// when its key was missing it gets a new one, which a person has to keep first.
    /// </summary>
    public async Task ForgetAsync(BackupObject target, CancellationToken cancellationToken)
    {
        try
        {
            await using var session = await OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage },
                new RepositoryOpenOrder { Target = Describe(target, isForWriting: false), Mode = RepositoryOpenMode.Existing, Forget = true }, cancellationToken);
        }
        catch (RepositoryNotFoundException)
        {
            store.Update(data =>
            {
                if (RepositoryRules.FindKey(data, target) is not { } stored) return;
                if (store.UnprotectTargetKey(stored) is null) store.SetTargetKey(data, stored.ObjectId, RepositoryKey.Create(), isConfirmed: false, userId: 0);
                stored.FoundKeyId = "";
            });
        }
    }

    private async Task<IRepositorySession> OpenAsync(BackupObject target, SessionRequest request, RepositoryOpenOrder order, CancellationToken cancellationToken)
    {
        try { return await OpenAsGivenAsync(target, request, order, cancellationToken); }
        // MatBu had the right key after all and has just taken it (RememberFoundKey), so nobody has to be asked.
        catch (RepositoryKeyException ex) when (ex.KeyId.Length > 0 && store.Query(data => RepositoryRules.FindKey(data, target)) is { } stored && stored.KeyId == ex.KeyId && store.UnprotectTargetKey(stored) is { } key)
        {
            return await OpenAsGivenAsync(target, request, order with { Target = order.Target with { Encrypted = true, Key = key.ToRecoveryText() } }, cancellationToken);
        }
    }

    private async Task<IRepositorySession> OpenAsGivenAsync(BackupObject target, SessionRequest request, RepositoryOpenOrder order, CancellationToken cancellationToken)
    {
        var instance = store.Query(data => data.Instances.FirstOrDefault(item => item.Id == target.InstanceId))
            ?? throw new RepositoryException($"Die Instanz des Ziels „{target.Name}“ gibt es nicht mehr.");
        try
        {
            var session = await OpenAsync(instance, request, order, cancellationToken);
            try
            {
                var keyId = order.Target.ReadKey()?.Id ?? "";
                if (order.Mode == RepositoryOpenMode.CreateIfNew) RememberRepository(target, session.Info.RepositoryId, keyId);
                RememberFoundKey(target, keyId);
                return session;
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }
        catch (RepositoryKeyException ex) when (ex.KeyId.Length > 0)
        {
            RememberFoundKey(target, ex.KeyId);
            throw;
        }
        // Another MatBu has worked there until now. That comes after the key, so this one fits.
        catch (RepositoryOwnershipException)
        {
            RememberFoundKey(target, order.Target.ReadKey()?.Id ?? "");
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

    /// <summary>
    /// Before the first block is written: from now on something lies there, and nobody chooses any more whether the target is encrypted (TargetEncryption). Whoever did so
    /// while the repository was being opened comes first.
    /// </summary>
    private void RememberRepository(BackupObject target, string repositoryId, string keyId)
    {
        if (repositoryId.Length == 0 || store.Query(data => data.Repositories.Any(item => item.ObjectId == target.Id && item.RepositoryId.Length > 0) || data.Objects.All(item => item.Id != target.Id))) return;
        store.Update(data =>
        {
            if ((RepositoryRules.FindKey(data, target) is { HasKey: true } key ? key.KeyId : "") != keyId)
                throw new RepositoryException($"Ob das Ziel „{target.Name}“ verschlüsselt ist, hat sich gerade geändert. Bitte noch einmal starten.");
            var now = DateTimeOffset.UtcNow;
            var record = data.Repositories.FirstOrDefault(item => item.ObjectId == target.Id);
            if (record is null) data.Repositories.Add(record = new RepositoryRecord { Id = store.NextId(data.Repositories.Select(item => item.Id)), ObjectId = target.Id, CreateDate = now });
            (record.RepositoryId, record.UpdateDate) = (repositoryId, now);
        });
    }

    /// <summary>
    /// Which key the repository has that lies there; empty for a readable one. A key MatBu has already, from another target or kept from one that is gone, it takes by
    /// itself. For any other the page of the repository asks from now on.
    /// </summary>
    private void RememberFoundKey(BackupObject target, string keyId)
    {
        if ((store.Query(data => RepositoryRules.FindKey(data, target))?.FoundKeyId ?? "") == keyId) return;
        store.Update(data =>
        {
            // Deleted while its repository was being opened.
            if (data.Objects.All(item => item.Id != target.Id)) return;
            var now = DateTimeOffset.UtcNow;
            var stored = RepositoryRules.FindKey(data, target);
            if (keyId.Length == 0 && stored is { HasKey: false })
            {
                data.TargetKeys.Remove(stored);
                return;
            }
            if (stored is null) data.TargetKeys.Add(stored = new TargetKey { Id = store.NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = target.Id, CreateDate = now });
            (stored.FoundKeyId, stored.UpdateDate) = (keyId, now);
            if (stored.IsKeyMissing && store.FindConfirmedKey(data, keyId) is { } key) store.SetTargetKey(data, stored.ObjectId, key, isConfirmed: true, userId: 0);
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
