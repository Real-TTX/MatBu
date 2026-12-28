using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Logic;

/// <summary>
/// Whether a target is encrypted, and what becomes of its key while objects are changed, moved and deleted. The key belongs to the place
/// (<see cref="RepositoryRules.FindKey"/>): it never goes with one object while another one still backs up there, and nobody chooses any more once something was written.
/// </summary>
internal static class TargetEncryption
{
    private const string Field = "Input.IsEncrypted";

    /// <summary>Nothing lies there yet: a repository stays as it was made.</summary>
    public static bool CanChange(AppData data, BackupObject target) => FindUse(data, target, IdsAt(data, target), RepositoryRules.FindKey(data, target)) is null;

    /// <summary>With this object goes the only key of the backups there.</summary>
    public static bool IsLastWithKey(AppData data, BackupObject item) => RepositoryRules.FindKey(data, item) is { HasKey: true } && FindHeir(data, item, item) is null;

    /// <summary>
    /// After <paramref name="item"/> was changed, still inside the same update: an exception takes everything back. <paramref name="before"/>: the place it named until now,
    /// null for a new object. <paramref name="wish"/> null leaves it as it is.
    /// </summary>
    public static void Apply(Biz biz, AppData data, BackupObject? before, BackupObject item, bool? wish)
    {
        if (before is not null && !RepositoryRules.IsSamePlace(before, item)) Move(biz, data, before, item, wish);
        else Stay(biz, data, item, wish, isNew: before is null);
    }

    /// <summary>The object goes, or is no target any more. Another one for the same place still needs the key, and that something lies there stays known.</summary>
    public static void Release(AppData data, BackupObject item)
    {
        var heir = FindHeir(data, item, item);
        if (heir is not null && data.Repositories.All(record => record.ObjectId != heir.Id) && data.Repositories.FirstOrDefault(record => record.ObjectId == item.Id) is { } known) known.ObjectId = heir.Id;
        if (data.TargetKeys.FirstOrDefault(key => key.ObjectId == item.Id) is not { } own) return;
        if (heir is not null && data.TargetKeys.All(key => key.ObjectId != heir.Id)) own.ObjectId = heir.Id;
        else data.TargetKeys.Remove(own);
    }

    private static void Stay(Biz biz, AppData data, BackupObject item, bool? wish, bool isNew)
    {
        var ids = IdsAt(data, item);
        var key = RepositoryRules.FindKey(data, item);
        if (!RepositoryLogic.CanHoldRepository(item))
        {
            // Only a source from now on. The place stays as it is for the others.
            if (key is not null && FindHeir(data, item, item) is null && FindUse(data, item, ids, key) is { } reason) throw new BizException(reason, Field);
            Release(data, item);
            return;
        }
        // Whoever sets up another object for an encrypted folder need not say so once more.
        if (key is not null && (isNew || wish != false) || key is null && wish != true) return;
        if (key is null)
        {
            RequireEncryptable(data, item, ids, ids);
            biz.Store.SetTargetKey(data, item.Id, RepositoryKey.Create(), isConfirmed: false, biz.UserId);
            return;
        }
        if (FindUse(data, item, ids, key) is { } use) throw new BizException(use, Field);
        data.TargetKeys.RemoveAll(row => ids.Contains(row.ObjectId));
    }

    private static void Move(Biz biz, AppData data, BackupObject before, BackupObject item, bool? wish)
    {
        var old = RepositoryRules.FindKey(data, new BackupObject { Id = item.Id, Kind = before.Kind, Location = before.Location, InstanceId = before.InstanceId });
        // The backups at the old place stay there, and whoever goes on writing there needs the key.
        var heir = FindHeir(data, before, item);
        if (old is not null && old.ObjectId == item.Id && heir is not null)
        {
            Copy(biz, data, old, heir.Id).WantedKeyId = old.WantedKeyId;
            if (data.Repositories.All(record => record.ObjectId != heir.Id) && data.Repositories.FirstOrDefault(record => record.ObjectId == item.Id) is { } known)
            {
                var copy = new RepositoryRecord { Id = biz.Store.NextId(data.Repositories.Select(record => record.Id)), ObjectId = heir.Id, RepositoryId = known.RepositoryId };
                biz.Stamp(copy, created: true);
                data.Repositories.Add(copy);
            }
        }

        var others = IdsAt(data, item);
        others.Remove(item.Id);
        var there = data.TargetKeys.Where(row => others.Contains(row.ObjectId)).OrderByDescending(row => row.HasKey).FirstOrDefault();
        var own = data.TargetKeys.FirstOrDefault(row => row.ObjectId == item.Id);
        if (!RepositoryLogic.CanHoldRepository(item) || wish == false && old is not null)
        {
            // Nobody at the old place would have the key any more.
            if (old is not null && heir is null && FindUse(data, before, [item.Id], old) is { } use) throw new BizException(use, Field);
            if (own is not null) data.TargetKeys.Remove(own);
            own = old = null;
            if (there is null || !RepositoryLogic.CanHoldRepository(item)) return;
        }

        if (there is not null)
        {
            if (old is { HasKey: true } && old.KeyId != (there.HasKey ? there.KeyId : there.WantedKeyId))
                throw new BizException("An diesem Ort liegt schon ein Repository mit einem anderen Schlüssel. Bitte einen anderen Ordner nehmen.", "Input.Location");
            RequireNothingReadable(data, [item.Id]);
            // MatBu has been looking for this one there.
            if (!there.HasKey && old is { HasKey: true }) Copy(biz, data, old, there.ObjectId);
            if (own is not null) data.TargetKeys.Remove(own);
            return;
        }
        if (old is null && wish != true) return;
        // Its own backups are at the old place, but readable ones among them would be taken for encrypted ones.
        RequireEncryptable(data, item, old is null ? [.. others, item.Id] : others, [.. others, item.Id]);
        // What the repository at the old place asked for does not matter any more.
        if (own is not null) own.WantedKeyId = "";
        if (old is { HasKey: true }) Copy(biz, data, old, item.Id);
        else biz.Store.SetTargetKey(data, item.Id, RepositoryKey.Create(), isConfirmed: false, biz.UserId);
    }

    private static TargetKey Copy(Biz biz, AppData data, TargetKey key, long objectId)
    {
        var row = data.TargetKeys.FirstOrDefault(item => item.ObjectId == objectId);
        if (row is null) data.TargetKeys.Add(row = new TargetKey { Id = biz.Store.NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = objectId });
        (row.KeyId, row.ProtectedKey, row.ConfirmedDate, row.WantedKeyId) = (key.KeyId, key.ProtectedKey, key.ConfirmedDate, "");
        biz.Stamp(row, created: row.CreateDate == default);
        return row;
    }

    /// <summary>Another target at the same place.</summary>
    private static BackupObject? FindHeir(AppData data, BackupObject place, BackupObject without) =>
        data.Objects.FirstOrDefault(other => other.Id != without.Id && RepositoryLogic.CanHoldRepository(other) && RepositoryRules.IsSamePlace(other, place));

    private static HashSet<long> IdsAt(AppData data, BackupObject place) => [.. RepositoryRules.ObjectsAt(data, place).Select(item => item.Id)];

    /// <summary>Why it is settled whether this place is encrypted; null when it can still be chosen.</summary>
    private static string? FindUse(AppData data, BackupObject place, HashSet<long> ids, TargetKey? key)
    {
        // Nothing is written to an encrypted target before its key is confirmed.
        var mayBeWritten = key is not { HasKey: true, ConfirmedDate: null };
        if (key is { WantedKeyId.Length: > 0 } ||
            data.Repositories.Any(item => ids.Contains(item.ObjectId) && item.RepositoryId.Length > 0) ||
            // Readable archives also lie there when the object they were made with is gone; a repository says itself whether it is encrypted.
            data.TransferJobs.Any(item => TransferJobLogic.IsBackupVersion(item) && (ids.Contains(item.TargetObjectId) || item.Method != BackupMethod.Deduplicated && IsAt(item, place))) ||
            // Its receiver has made the repository already.
            mayBeWritten && data.ProxmoxAccesses.Any(item => ids.Contains(item.ObjectId) && item.ReceiverFingerprint.Length > 0))
            return key is null
                ? "Hier liegen schon Sicherungen. Verschlüsseln geht nur von Anfang an: bitte ein neues Ziel mit einem leeren Ordner anlegen."
                : "Hier liegt schon ein verschlüsseltes Repository, und das bleibt so. Bitte für lesbare Sicherungen ein neues Ziel anlegen.";
        return mayBeWritten && data.TransferJobs.Any(item => ids.Contains(item.TargetObjectId) && TransferJobLogic.IsActive(item.State)) ? "Hierher läuft gerade eine Sicherung. Bitte warten, bis sie fertig ist." : null;
    }

    /// <param name="written">The objects whose backups lie at this place.</param>
    /// <param name="writing">The objects that will write there.</param>
    private static void RequireEncryptable(AppData data, BackupObject place, HashSet<long> written, HashSet<long> writing)
    {
        if (FindUse(data, place, written, key: null) is { } use) throw new BizException(use, Field);
        RequireNothingReadable(data, writing);
        var instance = data.Instances.First(item => item.Id == place.InstanceId);
        if (!MatBuCapabilities.IsAwaited(instance) && MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.RepositoryEncryption) is { } obstacle) throw new BizException(obstacle, Field);
    }

    private static bool IsAt(TransferJob job, BackupObject place) =>
        job.TargetInstanceId == place.InstanceId && job.TargetLocation.Length > 0 && Enum.TryParse<ObjectKind>(job.TargetObjectKind, out var kind) &&
        RepositoryRules.IsSamePlace(new BackupObject { Kind = kind, Location = job.TargetLocation, InstanceId = job.TargetInstanceId }, place);

    /// <summary>Jobs of the older methods and Macs would write readable data beside the repository.</summary>
    private static void RequireNothingReadable(AppData data, HashSet<long> ids)
    {
        if (data.Tasks.FirstOrDefault(task => ids.Contains(task.TargetId) && task.Method != BackupMethod.Deduplicated) is { } task)
            throw new BizException($"Ein verschlüsseltes Ziel nimmt nur die Methode „Deduplizierend“. Bitte zuerst den Job „{task.Name}“ umstellen.", Field);
        if (data.TimeMachineAccesses.Any(item => ids.Contains(item.ObjectId))) throw new BizException("Hierher sichern Macs mit Time Machine, und das geht nur lesbar. Bitte zuerst die Zugänge löschen.", Field);
    }
}
