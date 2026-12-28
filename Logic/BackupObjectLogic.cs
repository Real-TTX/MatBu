using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Logic;

/// <summary>An object in the list with the name of the instance it runs on.</summary>
public sealed record BackupObjectRow(BackupObject Object, string InstanceLabel);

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
/// The objects: sources and targets (SMB, local folder, Docker volume, Proxmox VE, Proxmox Backup Server, MatBu instance), each run by one
/// MatBu instance. Only administrators and operators see, create, change, test and delete them.
/// </summary>
public static class BackupObjectLogic
{
    /// <summary>The kinds that log in with a user and a secret (SMB user, Proxmox API token).</summary>
    public static bool UsesCredentials(ObjectKind kind) => kind is ObjectKind.Smb or ObjectKind.Proxmox or ObjectKind.ProxmoxBackupServer;

    /// <summary>For everything that raises an alarm: an object nobody has tested yet is not unreachable.</summary>
    public static bool HasFailedTest(BackupObject item) => item.Status != ObjectStatus.Healthy && item.LastTestDate is not null;

    public static IReadOnlyList<BackupObjectRow> List(Biz biz, string? search = null, ObjectKind? kind = null, string? sort = null)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var instances = data.Instances.ToDictionary(item => item.Id, item => $"{item.Name} ({item.Role})");
        // A computer of a person stands on the page of the computers.
        var objects = data.Objects.Where(item => item.OwnerUserId == 0);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            objects = objects.Where(item => item.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || item.Location.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        if (kind is not null) objects = objects.Where(item => item.Kind == kind);
        objects = sort == "updated"
            ? objects.OrderByDescending(item => item.UpdateDate)
            : objects.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var encrypted = data.TargetKeys.Where(key => key.IsEncrypted).Select(key => key.ObjectId).ToHashSet();
        foreach (var item in data.Objects) item.IsEncrypted = encrypted.Contains(item.Id);
        return objects.Select(item => new BackupObjectRow(item, instances.GetValueOrDefault(item.InstanceId, "Unbekannt"))).ToList();
    }

    public static BackupObjectDetail? Get(Biz biz, long id)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var item = data.Objects.FirstOrDefault(current => current.Id == id && current.OwnerUserId == 0);
        if (item is null) return null;
        item.IsEncrypted = data.TargetKeys.Any(key => key.ObjectId == id && key.IsEncrypted);
        var credential = UsesCredentials(item.Kind) ? biz.Store.GetSmbCredential(id) : null;
        return new BackupObjectDetail(item, credential?.Username, credential is not null, !HasBackups(data, item));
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
        if (!Enum.IsDefined(input.Kind) || input.Kind == ObjectKind.DesktopClient) throw new BizException("Der Typ ist ungültig.", "Input.Kind");
        if (location.Length == 0) throw new BizException("Die Adresse ist erforderlich.", "Input.Location");
        if (data.Instances.All(instance => instance.Id != input.InstanceId)) throw new BizException("Die ausgewählte Instanz existiert nicht.", "Input.InstanceId");

        var stored = existing is null ? null : biz.Store.GetSmbCredential(existing.Id);
        var keepsStoredSecret = stored is not null && string.Equals(stored.Value.Username, userName, StringComparison.OrdinalIgnoreCase);
        switch (input.Kind)
        {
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
            throw new BizException("Hierher sichern Macs mit Time Machine, und das geht nur in einen lokalen Ordner als Ziel. Bitte zuerst die Zugänge löschen.", "Input.Kind");

        var isEncrypted = existing is not null && data.TargetKeys.Any(key => key.ObjectId == existing.Id && key.IsEncrypted);
        var willBeEncrypted = direction != ObjectDirection.Source && RepositoryAccess.CanHoldRepository(input.Kind) && (input.IsEncrypted ?? isEncrypted);
        if (willBeEncrypted != isEncrypted)
        {
            var place = new BackupObject { Id = existing?.Id ?? 0, Kind = input.Kind, Location = location, InstanceId = input.InstanceId };
            if (isEncrypted && HasBackups(data, existing!)) throw new BizException("Hier liegt schon ein verschlüsseltes Repository, und das bleibt so. Bitte für lesbare Sicherungen ein neues Ziel anlegen.", EncryptedField);
            if (willBeEncrypted) RequireEncryptable(data, place);
        }

        var secret = !string.IsNullOrEmpty(input.Password) ? input.Password : keepsStoredSecret ? stored!.Value.Password : null;
        var savedId = id ?? 0;
        biz.Store.Update(current =>
        {
            var item = existing is null ? null : current.Objects.First(candidate => candidate.Id == existing.Id);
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
            item.InstanceId = input.InstanceId;
            savedId = item.Id;

            current.SmbCredentials.RemoveAll(credential => credential.ObjectId == item.Id && (!UsesCredentials(input.Kind) || userName is null));
            if (UsesCredentials(input.Kind) && userName is not null && secret is not null)
            {
                biz.Store.SetSmbCredential(current, item.Id, userName, secret, biz.UserId);
            }

            if (willBeEncrypted == isEncrypted) return;
            if (willBeEncrypted) biz.Store.SetTargetKey(current, item.Id, RepositoryKey.Create(), isConfirmed: false, biz.UserId);
            else current.TargetKeys.RemoveAll(key => key.ObjectId == item.Id);
        });
        return savedId;
    }

    private const string EncryptedField = "Input.IsEncrypted";

    /// <summary>Something MatBu has written lies at this place, also through another object.</summary>
    private static bool HasBackups(AppData data, BackupObject place)
    {
        var ids = ObjectsAt(data, place);
        return data.Repositories.Any(item => ids.Contains(item.ObjectId) && item.RepositoryId.Length > 0) ||
            data.TransferJobs.Any(item => ids.Contains(item.TargetObjectId) && TransferJobLogic.IsBackupVersion(item) && !item.RetentionExpired);
    }

    private static HashSet<long> ObjectsAt(AppData data, BackupObject place) => [.. data.Objects.Where(item => RepositoryRules.IsSamePlace(item, place)).Select(item => item.Id)];

    private static void RequireEncryptable(AppData data, BackupObject place)
    {
        if (HasBackups(data, place)) throw new BizException("Hier liegen schon Sicherungen. Verschlüsseln geht nur von Anfang an: bitte ein neues Ziel mit einem leeren Ordner anlegen.", EncryptedField);
        var ids = ObjectsAt(data, place);
        if (data.Tasks.FirstOrDefault(task => ids.Contains(task.TargetId) && task.Method != BackupMethod.Deduplicated) is { } task)
            throw new BizException($"Ein verschlüsseltes Ziel nimmt nur die Methode „Deduplizierend“. Bitte zuerst den Job „{task.Name}“ umstellen.", EncryptedField);
        if (data.TimeMachineAccesses.Any(item => ids.Contains(item.ObjectId))) throw new BizException("Hierher sichern Macs mit Time Machine, und das geht nur lesbar. Bitte zuerst die Zugänge löschen.", EncryptedField);
        var instance = data.Instances.First(item => item.Id == place.InstanceId);
        if (!MatBuCapabilities.IsAwaited(instance) && MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.RepositoryEncryption) is { } obstacle) throw new BizException(obstacle, EncryptedField);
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
        var accesses = data.ProxmoxAccesses.Count(item => item.ObjectId == id || item.CopyTargetId == id);
        if (accesses > 0) throw new BizException($"Das Object wird noch von {accesses} Proxmox-Zugang/Zugängen verwendet und kann deshalb nicht gelöscht werden.");
        var macs = data.TimeMachineAccesses.Count(item => item.ObjectId == id);
        if (macs > 0) throw new BizException($"Hierher sichern Macs mit Time Machine ({macs} Zugang/Zugänge). Bitte zuerst die Zugänge löschen.");
        biz.Store.Update(current =>
        {
            current.Objects.RemoveAll(item => item.Id == id);
            // What lies at the target stays; a new object for the same place can take it over.
            current.Repositories.RemoveAll(item => item.ObjectId == id);
            current.SmbCredentials.RemoveAll(credential => credential.ObjectId == id);
            current.TargetKeys.RemoveAll(key => key.ObjectId == id);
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
        ObjectKind.MatBuSlave => "MatBu-Instanz",
        ObjectKind.DesktopClient => "Computer",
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
