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

/// <summary>A job that saves to a target, or has its second copy there.</summary>
/// <param name="ComputerId">The computer of a person whose job this is, else 0.</param>
public sealed record TargetJob(BackupTask Task, string SourceName, bool IsCopy, long ComputerId);

/// <summary>The page of a repository: its state, its versions, who saves here and the jobs whose old versions are held.</summary>
public sealed record RepositoryView(
    BackupObject Object,
    MatBuInstance Instance,
    RepositoryRecord? Record,
    string Activity,
    string Copying,
    IReadOnlyList<RepositoryGroup> Groups,
    IReadOnlyList<TargetJob> Jobs,
    IReadOnlyList<BackupTask> HeldTasks,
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

/// <summary>
/// The repository of a target object: what it holds, and looking after it by hand. Only administrators and operators see and change something. Long work goes on in the
/// background (<see cref="RepositoryCare"/>).
/// </summary>
public static class RepositoryLogic
{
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
        return new RepositoryView(target, instance, record, care.Activity(objectId), care.Copying(objectId), groups, JobsOf(data, objectId),
            [.. data.Tasks.Where(item => item.RetentionHold && item.Method == BackupMethod.Deduplicated && (item.TargetId == objectId || item.CopyTargetId == objectId))],
            KeyStateOf(biz, RepositoryRules.FindKey(data, target)),
            string.IsNullOrEmpty(record?.RepositoryId) && data.TransferJobs.Where(item => item.TargetObjectId == objectId && item.Method == BackupMethod.Deduplicated).MaxBy(item => item.Id)?.State == TransferJobLogic.Failed);
    }

    private static List<TargetJob> JobsOf(AppData data, long objectId) =>
        [.. data.Tasks.Where(item => item.TargetId == objectId || item.CopyTargetId == objectId).ToList()
            .Select(item => new TargetJob(item, data.Objects.FirstOrDefault(source => source.Id == item.SourceId)?.Name ?? "Unbekannte Quelle", item.TargetId != objectId,
                item.OwnerUserId > 0 ? data.DesktopDevices.FirstOrDefault(device => device.TaskId == item.Id)?.Id ?? 0 : 0))
            .OrderBy(item => item.Task.Name, StringComparer.CurrentCultureIgnoreCase)];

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
        if (group.Split('/') is not [_, var name, var type, var id]) return group;
        var sourceId = data.ProxmoxAccesses.FirstOrDefault(item => item.Name == name)?.SourceObjectId ?? 0;
        return $"{data.Objects.FirstOrDefault(item => item.Id == sourceId)?.Name ?? name} · {ProxmoxRuns.LabelOf($"{type}/{id}")}";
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
}
