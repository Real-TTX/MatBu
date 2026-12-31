using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Logic;

/// <summary>An object in the list with the name of the instance it runs on.</summary>
public sealed record BackupObjectRow(BackupObject Object, string InstanceLabel)
{
    /// <summary>The computer of a person has a page of its own instead of a form.</summary>
    public long ComputerId { get; init; }
    public bool IsComputer => Object.OwnerUserId > 0;
    /// <summary>MatBu cannot reach it, it reports by itself.</summary>
    public bool SignsInItself => ObjectConnectivityTester.SignsInItself(Object);
}

/// <summary>An object as the edit page shows it: the user name of its credential, never the password.</summary>
/// <param name="CanChangeEncryption">Nothing lies there yet: a repository stays as it was made.</param>
public sealed record BackupObjectDetail(BackupObject Object, string? CredentialUserName, bool HasStoredCredential, bool CanChangeEncryption);

/// <summary>
/// What a person enters for an object. An empty password keeps the stored one as long as the user name stays the same; <see cref="IsEncrypted"/> null leaves it as it is.
/// </summary>
public sealed record BackupObjectInput(
    string? Name,
    ObjectKind Kind,
    ObjectDirection Direction,
    string? Location,
    string? Detail,
    long InstanceId,
    string? UserName,
    string? Password,
    bool? IsEncrypted = null);

/// <summary>
/// The objects: sources and targets (SMB, local folder, Docker volume, Proxmox VE, Proxmox Backup Server, Mac), each run by one
/// MatBu instance. Only administrators and operators see, create, change, test and delete them.
/// </summary>
public static class BackupObjectLogic
{
    /// <summary>The kinds that log in with a user and a secret (SMB user, Proxmox API token).</summary>
    public static bool UsesCredentials(ObjectKind kind) => kind is ObjectKind.Smb or ObjectKind.Proxmox or ObjectKind.ProxmoxBackupServer;

    /// <summary>For everything that raises an alarm: an object nobody has tested yet is not unreachable.</summary>
    public static bool HasFailedTest(BackupObject item) => item.Status != ObjectStatus.Healthy && item.LastTestDate is not null;

    /// <summary>What a person can choose for a new object. Computers come by themselves when they are connected.</summary>
    public static IReadOnlyList<ObjectKind> Kinds { get; } = [ObjectKind.LocalFolder, ObjectKind.Smb, ObjectKind.DockerVolume, ObjectKind.Proxmox, ObjectKind.ProxmoxBackupServer, ObjectKind.Mac];

    public static IReadOnlyList<BackupObjectRow> List(Biz biz, string? search = null, ObjectKind? kind = null, string? sort = null)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var instances = data.Instances.ToDictionary(item => item.Id, item => $"{item.Name} ({item.Role})");
        var computers = data.DesktopDevices.ToLookup(item => item.ObjectId, item => item.Id);
        IEnumerable<BackupObject> objects = data.Objects;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            objects = objects.Where(item => item.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || item.Location.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        if (kind is not null) objects = objects.Where(item => item.Kind == kind);
        objects = sort == "updated"
            ? objects.OrderByDescending(item => item.UpdateDate)
            : objects.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.Objects) item.IsEncrypted = RepositoryLogic.CanHoldRepository(item) && RepositoryRules.IsEncrypted(data, item);
        return objects.Select(item => new BackupObjectRow(item, instances.GetValueOrDefault(item.InstanceId, "Unbekannt")) { ComputerId = item.OwnerUserId > 0 ? computers[item.Id].FirstOrDefault() : 0 }).ToList();
    }

    public static BackupObjectDetail? Get(Biz biz, long id)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var item = data.Objects.FirstOrDefault(current => current.Id == id && current.OwnerUserId == 0);
        if (item is null) return null;
        item.IsEncrypted = RepositoryLogic.CanHoldRepository(item) && RepositoryRules.IsEncrypted(data, item);
        var credential = UsesCredentials(item.Kind) ? biz.Store.GetSmbCredential(id) : null;
        return new BackupObjectDetail(item, credential?.Username, credential is not null, TargetEncryption.CanChange(data, item));
    }

    /// <summary>The instances an object can run on.</summary>
    public static IReadOnlyList<MatBuInstance> Instances(Biz biz)
    {
        biz.RequireEditor();
        return biz.Store.ReadOverview().Instances.OrderBy(item => item.Id).ToList();
    }

    /// <summary>
    /// Creates (<paramref name="id"/> null) or changes an object after checking it for its kind (SMB path, Proxmox and PBS addresses and tokens);
    /// a new object counts as not tested yet. Answers the id.
    /// </summary>
    public static long Save(Biz biz, long? id, BackupObjectInput input)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var existing = id is null ? null : data.Objects.FirstOrDefault(item => item.Id == id && item.OwnerUserId == 0) ?? throw new BizException("Das Object gibt es nicht mehr.");
        var name = (input.Name ?? string.Empty).Trim();
        var location = (input.Location ?? string.Empty).Trim();
        var userName = string.IsNullOrWhiteSpace(input.UserName) ? null : input.UserName.Trim();
        var direction = input.Direction;
        if (name.Length == 0) throw new BizException("Der Name ist erforderlich.", "Input.Name");
        if (!Kinds.Contains(input.Kind) && input.Kind != existing?.Kind) throw new BizException("Der Typ ist ungültig.", "Input.Kind");
        // A Mac has no address here, and neither has a Proxmox that only sends by itself.
        var signsIn = input.Kind == ObjectKind.Mac || input.Kind == ObjectKind.Proxmox && location.Length == 0;
        var instanceId = input.Kind == ObjectKind.Mac ? data.Instances.First(instance => instance.Role == InstanceRole.Primary).Id : input.InstanceId;
        if (location.Length == 0 && !signsIn) throw new BizException("Die Adresse ist erforderlich.", "Input.Location");
        if (data.Instances.All(instance => instance.Id != instanceId)) throw new BizException("Die ausgewählte Instanz existiert nicht.", "Input.InstanceId");
        if (existing is not null && existing.Kind != input.Kind && (existing.Kind is ObjectKind.Proxmox or ObjectKind.Mac || input.Kind is ObjectKind.Proxmox or ObjectKind.Mac) &&
            data.Tasks.FirstOrDefault(task => task.SourceId == existing.Id) is { } job)
            throw new BizException($"Der Job „{job.Name}“ sichert dieses Object. Bitte für einen anderen Typ ein neues Object anlegen.", "Input.Kind");

        var stored = existing is null ? null : biz.Store.GetSmbCredential(existing.Id);
        var keepsStoredSecret = stored is not null && string.Equals(stored.Value.Username, userName, StringComparison.OrdinalIgnoreCase);
        switch (input.Kind)
        {
            case ObjectKind.Mac:
                (direction, location, userName) = (ObjectDirection.Source, "", null);
                break;
            case ObjectKind.Proxmox when signsIn:
                direction = ObjectDirection.Source;
                if (userName is not null) throw new BizException("Zum API-Token gehört noch die Adresse von Proxmox.", "Input.Location");
                if (existing is not null && data.Tasks.FirstOrDefault(task => task.SourceId == existing.Id && !task.StartsAtSource) is { } pulling)
                    throw new BizException($"Den Job „{pulling.Name}“ startet MatBu, und das geht nur über die API von Proxmox.", "Input.Location");
                break;
            case ObjectKind.Proxmox:
                direction = ObjectDirection.Source;
                ParseLocation(() => ProxmoxLocation.Parse(location));
                if (userName is null) throw new BizException("Die Proxmox API Token-ID fehlt.", "SmbUsername");
                if (string.IsNullOrEmpty(input.Password) && !keepsStoredSecret) throw new BizException("Das Proxmox API Token-Secret fehlt.", "SmbPassword");
                break;
            case ObjectKind.ProxmoxBackupServer:
                direction = ObjectDirection.Target;
                ParseLocation(() => ProxmoxBackupServerLocation.Parse(location));
                if (userName is null) throw new BizException("Die PBS API Token-ID fehlt.", "SmbUsername");
                if (string.IsNullOrEmpty(input.Password) && !keepsStoredSecret) throw new BizException("Das PBS API Token-Secret fehlt.", "SmbPassword");
                break;
            case ObjectKind.Smb:
                if (!SmbPath.TryParse(location, out var smbLocation, out var pathError)) throw new BizException(pathError ?? "Der SMB-Pfad ist ungültig.", "Input.Location");
                location = smbLocation!.UncPath;
                if (userName is not null && string.IsNullOrEmpty(input.Password) && !keepsStoredSecret)
                {
                    throw new BizException("Für einen neuen SMB-Benutzer muss ein Passwort eingegeben werden.", "SmbPassword");
                }

                break;
        }

        if (existing is not null && !TimeMachineLogic.CanServe(new BackupObject { Kind = input.Kind, Direction = direction }) && data.TimeMachineAccesses.Any(item => item.ObjectId == existing.Id))
            throw new BizException("Hierher sichern Macs mit Time Machine, und das geht nur in einen lokalen Ordner als Ziel. Bitte zuerst deren Jobs löschen.", "Input.Kind");

        var secret = !string.IsNullOrEmpty(input.Password) ? input.Password : keepsStoredSecret ? stored!.Value.Password : null;
        var savedId = id ?? 0;
        biz.Store.Update(current =>
        {
            var item = existing is null ? null : current.Objects.FirstOrDefault(candidate => candidate.Id == existing.Id) ?? throw new BizException("Das Object gibt es nicht mehr.");
            var before = item is null ? null : new BackupObject { Kind = item.Kind, Direction = item.Direction, Location = item.Location, InstanceId = item.InstanceId };
            if (item is null)
            {
                item = new BackupObject { Id = biz.Store.NextId(current.Objects.Select(candidate => candidate.Id)), Status = ObjectStatus.Warning };
                biz.Stamp(item, created: true);
                current.Objects.Add(item);
            }
            else
            {
                biz.Stamp(item, created: false);
            }

            item.Name = name;
            item.Kind = input.Kind;
            item.Direction = direction;
            item.Location = location;
            item.Detail = (input.Detail ?? string.Empty).Trim();
            item.InstanceId = instanceId;
            if (signsIn) (item.Status, item.LastTestDate, item.LastTestMessage) = (ObjectStatus.Healthy, null, "");
            else if (before?.Location.Length == 0) item.Status = ObjectStatus.Warning;
            savedId = item.Id;

            current.SmbCredentials.RemoveAll(credential => credential.ObjectId == item.Id && (!UsesCredentials(input.Kind) || userName is null));
            if (UsesCredentials(input.Kind) && userName is not null && secret is not null)
            {
                biz.Store.SetSmbCredential(current, item.Id, userName, secret, biz.UserId);
            }

            TargetEncryption.Apply(biz, current, before, item, input.IsEncrypted);
        });
        return savedId;
    }

    /// <summary>
    /// Saves, and looks whether the folder of a target that gets a new key already holds a repository, as it does after MatBu was set up again: then its page asks for the old
    /// key right away. The problem: what lies there is readable, so this target cannot be encrypted.
    /// </summary>
    public static async Task<(long Id, string? Problem)> SaveAsync(Biz biz, long? id, BackupObjectInput input, CancellationToken cancellationToken)
    {
        var savedId = Save(biz, id, input);
        return (savedId, await RepositoryLogic.CompareNewKeyAsync(biz, savedId, cancellationToken));
    }

    /// <summary>Deletes an object and its credential; an object a job still uses stays (the job would point at nothing).</summary>
    public static void Delete(Biz biz, long id)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        if (data.Objects.All(item => item.Id != id || item.OwnerUserId > 0)) return;
        if (data.DesktopProfiles.Any(item => item.TargetId == id || item.CopyTargetId == id)) throw new BizException("Hierher sichern Personen ihre Computer. Bitte bei den Benutzern zuerst ein anderes Ziel wählen.");
        var usedBy = data.Tasks.Count(task => task.SourceId == id || task.TargetId == id || task.CopyTargetId == id);
        if (usedBy > 0) throw new BizException($"Das Object wird noch von {usedBy} Job(s) verwendet und kann deshalb nicht gelöscht werden.");
        biz.Store.Update(current =>
        {
            if (current.Objects.FirstOrDefault(item => item.Id == id) is not { } deleted) return;
            // What lies at the target stays; another object for the same place goes on with it, a new one can take it over.
            TargetEncryption.Release(current, deleted);
            current.Objects.Remove(deleted);
            current.Repositories.RemoveAll(item => item.ObjectId == id);
            current.SmbCredentials.RemoveAll(credential => credential.ObjectId == id);
        });
    }

    /// <summary>Tests the object on its instance (directly, or through its Secondary) and keeps the result with the object.</summary>
    public static async Task<GatewayObjectTestResult?> TestAsync(Biz biz, long id, CancellationToken cancellationToken)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var item = data.Objects.FirstOrDefault(candidate => candidate.Id == id && candidate.OwnerUserId == 0);
        if (item is null) return null;
        var instance = data.Instances.FirstOrDefault(candidate => candidate.Id == item.InstanceId);
        var credential = biz.Store.GetSmbCredential(id);
        var result = instance switch
        {
            null => new GatewayObjectTestResult(false, "Die zugeordnete MatBu-Instanz wurde nicht gefunden.", 0),
            { Role: InstanceRole.Secondary } => await biz.Service<SecondaryGatewayClient>().TestObjectAsync(instance, item, credential, cancellationToken),
            _ => await biz.Service<ObjectConnectivityTester>().TestAsync(item, credential?.Username, credential?.Password, cancellationToken),
        };

        biz.Store.Update(current =>
        {
            var tested = current.Objects.FirstOrDefault(candidate => candidate.Id == id);
            if (tested is null) return;
            tested.Status = result.Success ? ObjectStatus.Healthy : ObjectStatus.Warning;
            tested.LastTestDate = DateTimeOffset.UtcNow;
            tested.LastTestMessage = result.Message;
            biz.Stamp(tested, created: false);
        });
        return result;
    }

    /// <summary>"server · Freigabe · Pfad" for a valid SMB address, else null.</summary>
    public static string? SmbSummary(ObjectKind kind, string? location) =>
        kind == ObjectKind.Smb && SmbPath.TryParse(location ?? string.Empty, out var parsed, out _) ? parsed!.Summary : null;

    public static string KindLabel(ObjectKind kind) => kind switch
    {
        ObjectKind.Smb => "SMB",
        ObjectKind.LocalFolder => "Lokaler Ordner",
        ObjectKind.DockerVolume => "Docker Volume",
        ObjectKind.MatBuSlave => "Veraltet",
        ObjectKind.DesktopClient => "Computer",
        ObjectKind.Mac => "Mac (Time Machine)",
        ObjectKind.Proxmox => "Proxmox VE",
        ObjectKind.ProxmoxBackupServer => "Proxmox Backup Server",
        _ => kind.ToString(),
    };

    public static string DirectionLabel(ObjectDirection direction) => direction switch
    {
        ObjectDirection.Source => "Quelle",
        ObjectDirection.Target => "Ziel",
        ObjectDirection.Both => "Quelle & Ziel",
        _ => direction.ToString(),
    };

    private static void ParseLocation(Action parse)
    {
        try
        {
            parse();
        }
        catch (FormatException exception)
        {
            throw new BizException(exception.Message, "Input.Location");
        }
    }
}
