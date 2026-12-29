using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;

namespace MatBu.Logic;

/// <summary>What a repository holds of one job or one guest of Proxmox.</summary>
public sealed record RepositoryGroup(string Key, string Name, bool HasRule, IReadOnlyList<RepositoryVersion> Versions)
{
    public RepositoryVersion Newest => Versions[0];
}

/// <summary>A version; <see cref="JobId"/> is the run it opens with in the restore explorer.</summary>
public sealed record RepositoryVersion(string Id, long JobId, DateTimeOffset CreateDate, long Bytes, long StoredBytes, bool IsDamaged);

/// <summary>An access of Proxmox with the command that sets it up there; the secret is only known right after it was made.</summary>
public sealed record ProxmoxAccessRow(ProxmoxAccess Access, string? CopyTargetName)
{
    public bool IsReady => Access.ReceiverFingerprint.Length > 0 && Access.ReceiverMessage.Length == 0;

    /// <summary>The name of the storage in Proxmox.</summary>
    public string StorageName => "matbu-" + Access.Name;

    /// <summary>Behind a proxy Proxmox checks the certificate of that proxy, like a browser; the receiver's own one it only knows by the fingerprint.</summary>
    public string CommandFor(ProxmoxAddress address, string? secret) =>
        $"pvesm add pbs {StorageName} --server {address.Server} --port {address.Port} --datastore {Access.Name} --username '{Access.TokenId}' --password '{secret ?? "<Token>"}'{(address.IsHttps ? "" : $" --fingerprint '{Access.ReceiverFingerprint}'")} --content backup --prune-backups keep-all=1";
}

/// <summary>The page of a repository: its state, its versions, the accesses for Proxmox and the jobs whose old versions are held.</summary>
public sealed record RepositoryView(
    BackupObject Object,
    MatBuInstance Instance,
    RepositoryRecord? Record,
    string Activity,
    string Copying,
    IReadOnlyList<RepositoryGroup> Groups,
    IReadOnlyList<ProxmoxAccessRow> Accesses,
    IReadOnlyList<BackupTask> HeldTasks,
    IReadOnlyList<BackupObject> CopyTargets,
    RepositoryKeyState Key,
    // MatBu knows of no repository there, and the last run could not make one.
    bool HasNeverSucceeded);

public enum RepositoryKeyState
{
    /// <summary>The target is not encrypted.</summary>
    None,
    /// <summary>Made, but nobody has said yet that it is kept safely; nothing is written there until then.</summary>
    Unconfirmed,
    Ready,
    /// <summary>The repository there is encrypted with a key MatBu does not have (any more).</summary>
    Wanted
}

/// <summary>What a person enters for an access of Proxmox.</summary>
public sealed record ProxmoxAccessInput(string? Name, bool Enabled, string? Retention, int KeepAtLeast, long CopyTargetId, string? CopyRetention);

/// <summary>
/// The repository of a target object: what it holds, looking after it by hand, and the accesses through which Proxmox backs up straight into it. Only
/// administrators and operators see and change something. Long work goes on in the background (<see cref="RepositoryCare"/>).
/// </summary>
public static partial class RepositoryLogic
{
    /// <summary>What Proxmox accepts as the name of a datastore and as a part of the name of a storage.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{1,22}[A-Za-z0-9]$")] private static partial Regex AccessName();

    public static bool CanHoldRepository(BackupObject item) => item.Direction != ObjectDirection.Source && RepositoryAccess.CanHoldRepository(item.Kind);

    public static RepositoryView? Get(Biz biz, long objectId)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        if (data.Objects.FirstOrDefault(item => item.Id == objectId) is not { } target || !CanHoldRepository(target)) return null;
        var record = data.Repositories.FirstOrDefault(item => item.ObjectId == objectId);
        var instance = data.Instances.FirstOrDefault(item => item.Id == target.InstanceId) ?? new MatBuInstance { Name = "Unbekannt" };
        var care = biz.Service<RepositoryCare>();
        var jobs = data.TransferJobs.ToDictionary(item => item.Id);
        var rows = string.IsNullOrEmpty(record?.RepositoryId) ? [] : data.BackupSnapshots
            .Where(item => item.Method == BackupMethod.Deduplicated && item.RootPath == record.RepositoryId && item.State != RepositoryRules.Expired && jobs.ContainsKey(item.TransferJobId)).ToList();
        var rules = care.FindRules(objectId, rows.Select(item => item.ManifestPath).Distinct(StringComparer.Ordinal));
        var groups = rows.GroupBy(item => item.ManifestPath, StringComparer.Ordinal)
            .Select(group => new RepositoryGroup(group.Key, NameOf(data, group.Key, jobs[group.MaxBy(item => item.CreateDate)!.TransferJobId]), rules.ContainsKey(group.Key),
                [.. group.OrderByDescending(item => item.CreateDate).ThenByDescending(item => item.TransferJobId).Select(item => new RepositoryVersion(item.Token, item.TransferJobId, item.CreateDate, item.TotalBytes, item.StoredBytes, item.State == "Damaged"))]))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var accesses = data.ProxmoxAccesses.Where(item => item.ObjectId == objectId).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => new ProxmoxAccessRow(item, data.Objects.FirstOrDefault(copy => copy.Id == item.CopyTargetId)?.Name)).ToList();
        return new RepositoryView(target, instance, record, care.Activity(objectId), care.Copying(objectId), groups, accesses,
            [.. data.Tasks.Where(item => item.RetentionHold && item.Method == BackupMethod.Deduplicated && (item.TargetId == objectId || item.CopyTargetId == objectId))],
            [.. data.Objects.Where(item => item.Id != objectId && CanHoldRepository(item)).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)],
            KeyStateOf(biz, RepositoryRules.FindKey(data, target)),
            string.IsNullOrEmpty(record?.RepositoryId) && data.TransferJobs.Where(item => item.TargetObjectId == objectId && item.Method == BackupMethod.Deduplicated).MaxBy(item => item.Id)?.State == TransferJobLogic.Failed);
    }

    private static RepositoryKeyState KeyStateOf(Biz biz, TargetKey? key) =>
        key is null ? RepositoryKeyState.None
        : key.IsKeyMissing || biz.Store.UnprotectTargetKey(key) is null ? RepositoryKeyState.Wanted
        : key.ConfirmedDate is null ? RepositoryKeyState.Unconfirmed
        : RepositoryKeyState.Ready;

    /// <summary>What has to be done with the key of a target before something is written there; null when nothing is in the way.</summary>
    public static string? KeyHint(Biz biz, long objectId) =>
        biz.CanEdit && biz.Store.Query(data => data.Objects.FirstOrDefault(item => item.Id == objectId)) is { } target ? KeyStateOf(biz, FindKey(biz, target)) switch
        {
            RepositoryKeyState.Unconfirmed => $"Das Ziel „{target.Name}“ ist verschlüsselt. Bitte den Wiederherstellungsschlüssel aufbewahren und das bestätigen.",
            RepositoryKeyState.Wanted => $"Für das Ziel „{target.Name}“ fehlt der Schlüssel. Bitte den Wiederherstellungsschlüssel eingeben.",
            _ => null
        } : null;

    /// <summary>The targets of which a person has to look after the key first.</summary>
    public static IReadOnlyList<(long Id, string Hint)> KeyHints(Biz biz) =>
        [.. biz.Store.Query(data => data.TargetKeys.Where(item => item.ObjectId > 0).Select(item => item.ObjectId).ToList()).Select(id => (Id: id, Hint: KeyHint(biz, id))).Where(item => item.Hint is not null).Select(item => (item.Id, item.Hint!))];

    private static TargetKey? FindKey(Biz biz, BackupObject target) => biz.Store.Query(data => RepositoryRules.FindKey(data, target));

    // ---- The key of an encrypted repository ---------------------------------------------------------------------------------------

    /// <summary>
    /// The recovery key, for the person who keeps it. Whoever sets up the target sees it until it is confirmed, afterwards only administrators do.
    /// </summary>
    public static (string Text, string Id) ReadKey(Biz biz, long objectId)
    {
        biz.RequireEditor();
        var target = Find(biz, objectId);
        var stored = FindKey(biz, target) ?? throw new BizException("Dieses Ziel ist nicht verschlüsselt.");
        if (stored.ConfirmedDate is not null) biz.RequireAdmin();
        var key = biz.Store.UnprotectTargetKey(stored) ?? throw new BizException("Der Schlüssel ist hier nicht mehr lesbar. Bitte den aufbewahrten eingeben.");
        return (key.ToRecoveryText(), key.Id);
    }

    /// <summary>From now on backups may go there. <paramref name="keyId"/>: the key the person has seen.</summary>
    public static void ConfirmKey(Biz biz, long objectId, string? keyId, bool isKept)
    {
        biz.RequireEditor();
        if (!isKept) throw new BizException("Bitte erst den Schlüssel aufbewahren.");
        var target = Find(biz, objectId);
        biz.Store.Update(data =>
        {
            var stored = RepositoryRules.FindKey(data, target) ?? throw new BizException("Dieses Ziel ist nicht verschlüsselt.");
            if (stored.KeyId != keyId || stored.IsKeyMissing) throw new BizException("Der Schlüssel hat sich inzwischen geändert. Bitte den aufbewahren, der jetzt hier steht.");
            if (stored.ConfirmedDate is not null) return;
            var key = biz.Store.UnprotectTargetKey(stored) ?? throw new BizException("Der Schlüssel ist hier nicht mehr lesbar. Bitte den aufbewahrten eingeben.");
            biz.Store.SetTargetKey(data, stored.ObjectId, key, isConfirmed: true, biz.UserId);
        });
        biz.Service<ProxmoxAccessWorker>().Wake();
    }

    /// <summary>The recovery key of a repository that another MatBu has made, or whose key this one cannot read any more.</summary>
    public static async Task EnterKeyAsync(Biz biz, long objectId, string? text, CancellationToken cancellationToken)
    {
        biz.RequireEditor();
        var target = Find(biz, objectId);
        RepositoryKey key;
        try { key = RepositoryKey.Parse(text); }
        catch (FormatException exception) { throw new BizException(exception.Message, KeyField); }

        // The repository has said already which one fits; it need not answer once more.
        var stored = FindKey(biz, target);
        if (key.Id != (stored is { FoundKeyId.Length: > 0 } ? stored.FoundKeyId : stored?.KeyId))
        {
            try { await biz.Service<RepositoryAccess>().CheckKeyAsync(target, key, cancellationToken); }
            catch (RepositoryKeyException exception) when (exception.KeyId.Length > 0)
            {
                // MatBu had the right one itself.
                if (KeyStateOf(biz, FindKey(biz, target)) == RepositoryKeyState.Ready) return;
                throw new BizException("Dieser Schlüssel gehört nicht zu dem Repository an diesem Ziel.", KeyField);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException) { throw new BizException(exception.Message); }
        }
        biz.Store.Update(data =>
        {
            biz.Store.SetTargetKey(data, RepositoryRules.FindKey(data, target)?.ObjectId ?? objectId, key, isConfirmed: true, biz.UserId);
            // That the key was missing is over; everything else the care finds out again.
            var ids = RepositoryRules.ObjectsAt(data, target).Select(item => item.Id).ToHashSet();
            foreach (var record in data.Repositories.Where(item => ids.Contains(item.ObjectId) && item.State == "Fehler")) (record.State, record.Message) = ("Ok", "");
        });
        biz.Service<ProxmoxAccessWorker>().Wake();
        biz.Service<RepositoryCare>().Wake(objectId);
    }

    private const string KeyField = "RecoveryKey";
    private static readonly TimeSpan ComparePatience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Right after a target got a new key: whoever sets up MatBu again ticks the box for a folder that already holds an encrypted repository. Then the new key is of no use, and
    /// the page asks for the old one instead of showing it. Answers what is wrong when a readable repository lies there; a target that does not answer in time says it at the first run.
    /// </summary>
    public static async Task<string?> CompareNewKeyAsync(Biz biz, long objectId, CancellationToken cancellationToken)
    {
        if (biz.Store.Query(data => data.Objects.FirstOrDefault(item => item.Id == objectId)) is not { } target || !CanHoldRepository(target)) return null;
        if (FindKey(biz, target) is not { ConfirmedDate: null, FoundKeyId: "" } stored || biz.Store.UnprotectTargetKey(stored) is not { } key) return null;
        if (biz.Store.Query(data => data.Instances.FirstOrDefault(item => item.Id == target.InstanceId)) is not { } instance) return null;
        if (instance.Role == InstanceRole.Secondary && !biz.Service<RepositoryRelay>().IsConnected(instance.Id)) return null;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(ComparePatience);
        try { await biz.Service<RepositoryAccess>().CheckKeyAsync(target, key, patience.Token).WaitAsync(patience.Token); }
        catch (RepositoryKeyException exception) when (exception.KeyId.Length == 0) { return exception.Message; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        return null;
    }

    private static string NameOf(AppData data, string group, TransferJob newest)
    {
        // Their files cannot be read, so nobody knows what they belong to.
        if (group.Length == 0) return "Unlesbare Versionen";
        if (group.StartsWith("task/", StringComparison.Ordinal))
            return data.Tasks.FirstOrDefault(item => RepositoryRules.GroupOf(item) == group)?.Name ?? $"{newest.TaskName} (Job gelöscht)";
        return group.Split('/') is [_, var access, var type, var id] ? $"{access} · {ProxmoxRuns.LabelOf($"{type}/{id}")}" : group;
    }

    // ---- Looking after it ---------------------------------------------------------------------------------------------------------

    public static void CheckNow(Biz biz, long objectId) => Start(biz, objectId, "Alle Blöcke prüfen", async (session, cancellationToken) =>
    {
        var result = await session.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, cancellationToken);
        return result.DamagedPacks == 0
            ? $"Alles gelesen und geprüft: {RunFormat.Count(result.CheckedPacks)} Blockdateien, kein Schaden."
            : $"{RunFormat.Count(result.DamagedPacks)} von {RunFormat.Count(result.CheckedPacks)} Blockdateien sind beschädigt.";
    });

    /// <summary>Frees what nobody needs at once, without the days for which it otherwise could be fetched back.</summary>
    public static void FreeNow(Biz biz, long objectId)
    {
        var care = biz.Service<RepositoryCare>();
        Start(biz, objectId, "Speicher freigeben", async (session, cancellationToken) =>
        {
            var groups = (await session.ListSnapshotsAsync(null, cancellationToken)).Select(item => item.Group).Distinct(StringComparer.Ordinal).ToList();
            var result = await session.MaintainAsync(new MaintenanceRequest { Retention = care.FindRules(objectId, groups), FreeNow = true }, cancellationToken);
            var summary = $"{RunFormat.Bytes(result.FreedBytes)} freigegeben" + (result.DeletedVersions > 0 ? $", {result.DeletedVersions} abgelaufene Version(en) gelöscht." : ".");
            return string.Join(" ", [summary, .. result.Messages]);
        });
    }

    /// <summary>Versions nobody can restore and that hold back every cleanup. Copies in a second repository are in no list, so they can only go this way.</summary>
    public static void DiscardUnreadable(Biz biz, long objectId) => Start(biz, objectId, "Unlesbare Versionen verwerfen", async (session, cancellationToken) =>
    {
        var unreadable = (await session.ListSnapshotsAsync(null, cancellationToken)).Where(item => item.IsUnreadable).ToList();
        if (unreadable.Count == 0) return "Es gibt keine unlesbare Version. Beschädigte Versionen, die sich noch teilweise wiederherstellen lassen, bleiben erhalten.";
        foreach (var item in unreadable.Where(item => item.Protected)) await session.MarkSnapshotAsync(item.Id, null, false, cancellationToken);
        await session.DeleteSnapshotsAsync([.. unreadable.Select(item => item.Id)], cancellationToken);
        return unreadable.Count == 1 ? "Eine unlesbare Version verworfen." : $"{RunFormat.Count(unreadable.Count)} unlesbare Versionen verworfen.";
    });

    /// <summary>This MatBu works on the repository from now on, and the versions in it appear in the list of runs: after a disaster, or when it was moved.</summary>
    public static void TakeOver(Biz biz, long objectId) => Start(biz, objectId, "Repository übernehmen", (_, _) => Task.FromResult("Das Repository gehört jetzt zu diesem MatBu."), takeOver: true);

    /// <summary>The folder was deleted on purpose: the next backup starts a new repository there.</summary>
    public static async Task ForgetAsync(Biz biz, long objectId, CancellationToken cancellationToken)
    {
        biz.RequireEditor();
        var target = Find(biz, objectId);
        await RunAsync(() => biz.Service<RepositoryAccess>().ForgetAsync(target, cancellationToken));
        biz.Store.Update(data =>
        {
            var ids = RepositoryRules.ObjectsAt(data, target).Select(item => item.Id).ToHashSet();
            data.Repositories.RemoveAll(item => ids.Contains(item.ObjectId));
        });
    }

    public static async Task DeleteVersionAsync(Biz biz, long objectId, string versionId, CancellationToken cancellationToken)
    {
        biz.RequireEditor();
        var target = Find(biz, objectId);
        await RunAsync(async () =>
        {
            await using var session = await biz.Service<RepositoryAccess>().OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
            await session.DeleteSnapshotsAsync([versionId], cancellationToken);
        });
        biz.Store.Update(data => RepositoryRules.MarkDeleted(data, [versionId], Biz.Now));
    }

    private static void Start(Biz biz, long objectId, string activity, Func<IRepositorySession, CancellationToken, Task<string>> work, bool takeOver = false)
    {
        biz.RequireEditor();
        try { biz.Service<RepositoryCare>().Start(Find(biz, objectId), activity, work, biz.Service<IHostApplicationLifetime>().ApplicationStopping, takeOver); }
        catch (RepositoryException exception) { throw new BizException(exception.Message); }
    }

    private static BackupObject Find(Biz biz, long objectId) =>
        biz.Store.Query(data => data.Objects.FirstOrDefault(item => item.Id == objectId)) is { } target && CanHoldRepository(target) ? target : throw new BizException("Dieses Ziel gibt es nicht mehr.");

    private static async Task RunAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException) { throw new BizException(exception.Message); }
    }

    // ---- Accesses for Proxmox -----------------------------------------------------------------------------------------------------

    /// <summary>Creates (<paramref name="accessId"/> null) or changes an access. A new one answers with its secret, which is not kept anywhere.</summary>
    public static (long Id, string? Secret) SaveAccess(Biz biz, long objectId, long? accessId, ProxmoxAccessInput input)
    {
        biz.RequireEditor();
        var target = Find(biz, objectId);
        var name = (input.Name ?? "").Trim();
        var retention = string.IsNullOrWhiteSpace(input.Retention) ? BackupTaskLogic.RetentionChoices[0] : input.Retention.Trim();
        if (accessId is null && !AccessName().IsMatch(name))
            throw new BizException("Der Name braucht 3 bis 24 Zeichen: Buchstaben, Ziffern, Bindestrich und Unterstrich, am Anfang und Ende ein Buchstabe oder eine Ziffer.", "Access.Name");
        if (input.KeepAtLeast is < 1 or > BackupTaskLogic.MaxKeepAtLeast) throw new BizException($"Es bleiben immer 1 bis {BackupTaskLogic.MaxKeepAtLeast} Versionen erhalten.", "Access.KeepAtLeast");
        if (input.CopyTargetId > 0)
        {
            var copy = biz.Store.Query(data => data.Objects.FirstOrDefault(item => item.Id == input.CopyTargetId)) ?? throw new BizException("Bitte ein vorhandenes zweites Ziel auswählen.", "Access.CopyTargetId");
            if (!CanHoldRepository(copy)) throw new BizException("Das ausgewählte Object kann nicht als Ziel verwendet werden.", "Access.CopyTargetId");
            if (BackupRoutePolicy.ValidateCopy(null, target, copy) is { } error) throw new BizException(error, "Access.CopyTargetId");
        }

        var secret = accessId is null ? NewSecret() : null;
        var savedId = accessId ?? 0;
        biz.Store.Update(data =>
        {
            var access = data.ProxmoxAccesses.FirstOrDefault(item => item.Id == accessId && item.ObjectId == objectId);
            if (accessId is not null && access is null) throw new BizException("Diesen Zugang gibt es nicht mehr.");
            if (access is null)
            {
                // The name is the datastore at the receiver, and several targets of one computer share that receiver.
                if (data.ProxmoxAccesses.Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new BizException("Diesen Namen gibt es schon.", "Access.Name");
                access = new ProxmoxAccess { Id = biz.Store.NextId(data.ProxmoxAccesses.Select(item => item.Id)), ObjectId = objectId, Name = name, TokenId = $"matbu@pbs!{name}", SecretHash = ReceiverAccess.Hash(secret!) };
                biz.Stamp(access, created: true);
                data.ProxmoxAccesses.Add(access);
                savedId = access.Id;
            }
            else biz.Stamp(access, created: false);
            (access.Enabled, access.Retention, access.KeepAtLeast) = (accessId is null || input.Enabled, retention, input.KeepAtLeast);
            (access.CopyTargetId, access.CopyRetention) = (Math.Max(0, input.CopyTargetId), input.CopyTargetId > 0 ? (input.CopyRetention ?? "").Trim() : "");
        });
        biz.Service<ProxmoxAccessWorker>().Wake();
        return (savedId, secret);
    }

    /// <summary>A new token for an access; Proxmox cannot get in with the old one any more.</summary>
    public static string RenewSecret(Biz biz, long objectId, long accessId)
    {
        biz.RequireEditor();
        var secret = NewSecret();
        biz.Store.Update(data =>
        {
            var access = data.ProxmoxAccesses.FirstOrDefault(item => item.Id == accessId && item.ObjectId == objectId) ?? throw new BizException("Diesen Zugang gibt es nicht mehr.");
            access.SecretHash = ReceiverAccess.Hash(secret);
            biz.Stamp(access, created: false);
        });
        biz.Service<ProxmoxAccessWorker>().Wake();
        return secret;
    }

    /// <summary>Proxmox cannot get in any more. The versions stay, and nothing deletes them by itself from now on.</summary>
    public static void DeleteAccess(Biz biz, long objectId, long accessId)
    {
        biz.RequireEditor();
        biz.Store.Update(data => data.ProxmoxAccesses.RemoveAll(item => item.Id == accessId && item.ObjectId == objectId));
        biz.Service<ProxmoxAccessWorker>().Wake();
    }

    /// <summary>Waits a moment for the receiver, so that the command for Proxmox can be shown complete right after an access was made.</summary>
    public static async Task WaitForReceiverAsync(Biz biz, long accessId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (biz.Store.Query(data => data.ProxmoxAccesses.FirstOrDefault(item => item.Id == accessId)) is not { } access || access.ReceiverFingerprint.Length > 0 || access.ReceiverMessage.Length > 0) return;
            await Task.Delay(250, cancellationToken);
        }
    }

    private static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
}
