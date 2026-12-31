using System.Security.Cryptography;
using System.Text;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.TimeMachine;

namespace MatBu.Logic;

/// <summary>The access of a Proxmox with the command that sets it up there; the secret is only known right after it was made.</summary>
public sealed record ProxmoxAccessRow(ProxmoxAccess Access)
{
    public bool IsReady => Access.ReceiverFingerprint.Length > 0 && Access.ReceiverMessage.Length == 0;

    /// <summary>The name of the storage in Proxmox.</summary>
    public string StorageName => "matbu-" + Access.Name;

    /// <summary>Behind a proxy Proxmox checks the certificate of that proxy, like a browser; the receiver's own one it only knows by the fingerprint.</summary>
    public string CommandFor(ProxmoxAddress address, string? secret) =>
        $"pvesm add pbs {StorageName} --server {address.Server} --port {address.Port} --datastore {Access.Name} --username '{Access.TokenId}' --password '{secret ?? "<Token>"}'{(address.IsHttps ? "" : $" --fingerprint '{Access.ReceiverFingerprint}'")} --content backup --prune-backups keep-all=1";

    /// <summary>With a new token only the password of the storage changes.</summary>
    public string RenewCommandFor(string? secret) => $"pvesm set {StorageName} --password '{secret ?? "<Token>"}'";
}

/// <summary>How the source of a job signs in at MatBu; exactly one of <see cref="Proxmox"/> and <see cref="Mac"/> is set.</summary>
/// <param name="Instance">The MatBu at the target, which the source talks to.</param>
public sealed record SourceConnection(BackupTask Task, BackupObject Source, BackupObject Target, MatBuInstance Instance, ProxmoxAccessRow? Proxmox, TimeMachineAccessRow? Mac)
{
    public bool IsEnabled => Proxmox?.Access.Enabled ?? Mac!.Access.Enabled;
    public bool IsReady => Proxmox?.IsReady ?? Mac!.IsReady;
    /// <summary>Why the source cannot sign in at the moment; empty = it can, or nothing is known yet.</summary>
    public string Message => Proxmox?.Access.ReceiverMessage ?? Mac!.Access.ServerMessage;
}

/// <summary>
/// The accesses of the sources that sign in at MatBu themselves: Proxmox and Macs. Nobody makes them by hand. The first job from a source to a target makes one, the last one that is
/// deleted takes it away.
/// </summary>
public static class SourceConnectionLogic
{
    private const int MaxNameLength = 24;

    /// <summary>The connection of a job; null when its source does not sign in here.</summary>
    public static SourceConnection? Get(Biz biz, long taskId)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        if (data.Tasks.FirstOrDefault(item => item.Id == taskId) is not { } task || data.Objects.FirstOrDefault(item => item.Id == task.SourceId) is not { } source
            || !SourceJobs.NeedsAccess(task, source) || data.Objects.FirstOrDefault(item => item.Id == task.TargetId) is not { } target) return null;
        var proxmox = data.ProxmoxAccesses.FirstOrDefault(item => item.SourceObjectId == source.Id && item.ObjectId == target.Id);
        var mac = data.TimeMachineAccesses.FirstOrDefault(item => item.SourceObjectId == source.Id && item.ObjectId == target.Id);
        return proxmox is null && mac is null ? null : new SourceConnection(task, source, target, data.Instances.FirstOrDefault(item => item.Id == target.InstanceId) ?? new MatBuInstance { Name = "Unbekannt" },
            proxmox is null ? null : new ProxmoxAccessRow(proxmox), mac is null ? null : new TimeMachineAccessRow(mac));
    }

    /// <summary>A new token or password for the source of this job; it cannot get in with the old one any more. Shown once and not kept.</summary>
    public static string Renew(Biz biz, long taskId)
    {
        var connection = Get(biz, taskId) ?? throw new BizException("Diesen Job gibt es nicht mehr.");
        var secret = connection.Mac is null ? NewToken() : TimeMachineLogic.NewPassword();
        biz.Store.Update(data =>
        {
            if (connection.Proxmox?.Access.Id is { } proxmoxId && data.ProxmoxAccesses.FirstOrDefault(item => item.Id == proxmoxId) is { } proxmox)
            {
                proxmox.SecretHash = ReceiverAccess.Hash(secret);
                biz.Stamp(proxmox, created: false);
            }
            else if (connection.Mac?.Access.Id is { } macId && data.TimeMachineAccesses.FirstOrDefault(item => item.Id == macId) is { } mac)
            {
                mac.ProtectedHash = biz.Store.ProtectTimeMachineHash(SambaFiles.HashOf(secret));
                TimeMachineLogic.Forget(mac);
                biz.Stamp(mac, created: false);
            }
            else throw new BizException("Diesen Job gibt es nicht mehr.");
        });
        Wake(biz);
        return secret;
    }

    /// <summary>
    /// Brings the accesses of a source in line with its jobs, in the change that saves or deletes one of them. Answers the token or password when an access was made for
    /// <paramref name="task"/>; it is not kept anywhere.
    /// </summary>
    internal static string? Sync(Biz biz, AppData data, BackupTask? task, IEnumerable<long> sourceIds)
    {
        string? secret = null;
        var source = task is null ? null : data.Objects.FirstOrDefault(item => item.Id == task.SourceId);
        var target = task is null ? null : data.Objects.FirstOrDefault(item => item.Id == task.TargetId);
        if (task is not null && source is not null && target is not null && SourceJobs.NeedsAccess(task, source))
            secret = source.Kind == ObjectKind.Mac ? RequireMac(biz, data, source, target) : RequireProxmox(biz, data, source, target);

        foreach (var sourceId in sourceIds.Where(id => id > 0).Distinct().ToList())
        {
            foreach (var access in data.ProxmoxAccesses.Where(item => item.SourceObjectId == sourceId).ToList())
            {
                if (SourceJobs.JobsOf(data, access).Count == 0) data.ProxmoxAccesses.Remove(access);
                else SourceJobs.Apply(data, access);
            }
            foreach (var access in data.TimeMachineAccesses.Where(item => item.SourceObjectId == sourceId).ToList())
            {
                if (SourceJobs.Find(data, sourceId, access.ObjectId) is not { } job)
                {
                    data.TimeMachineAccesses.Remove(access);
                    continue;
                }
                if (access.Enabled && !job.Enabled) TimeMachineLogic.Forget(access);
                (access.Enabled, access.LimitBytes) = (job.Enabled, job.LimitBytes);
            }
        }
        return secret;
    }

    internal static void Wake(Biz biz)
    {
        biz.Service<ProxmoxAccessWorker>().Wake();
        biz.Service<TimeMachineAccessWorker>().Wake();
    }

    /// <summary>Waits a moment for the MatBu at the target, so that the page can say right after a change what the source needs and whether it can get in.</summary>
    public static async Task WaitAsync(Biz biz, long taskId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (Get(biz, taskId) is not { } connection) return;
            if (connection.Proxmox is { } proxmox && (proxmox.Access.ReceiverFingerprint.Length > 0 || proxmox.Access.ReceiverMessage.Length > 0)) return;
            if (connection.Mac?.Access.ServerDate is not null) return;
            await Task.Delay(250, cancellationToken);
        }
    }

    private static string? RequireProxmox(Biz biz, AppData data, BackupObject source, BackupObject target)
    {
        if (data.ProxmoxAccesses.Any(item => item.SourceObjectId == source.Id && item.ObjectId == target.Id)) return null;
        // The job now goes to another target: the access moves along, and in Proxmox everything stays as it is.
        if (data.ProxmoxAccesses.FirstOrDefault(item => item.SourceObjectId == source.Id && SourceJobs.JobsOf(data, item).Count == 0) is { } free)
        {
            if (data.Objects.FirstOrDefault(item => item.Id == free.ObjectId)?.InstanceId != target.InstanceId) (free.ReceiverPort, free.ReceiverFingerprint) = (0, "");
            (free.ObjectId, free.ReceiverMessage) = (target.Id, "");
            biz.Stamp(free, created: false);
            return null;
        }
        // The name is the datastore at the receiver, and several targets of one instance share that receiver.
        var name = NameFor(source.Name, "pve", data.ProxmoxAccesses.Select(item => item.Name));
        var secret = NewToken();
        var access = new ProxmoxAccess
        {
            Id = biz.Store.NextId(data.ProxmoxAccesses.Select(item => item.Id)), SourceObjectId = source.Id, ObjectId = target.Id, Name = name, TokenId = $"matbu@pbs!{name}", SecretHash = ReceiverAccess.Hash(secret)
        };
        biz.Stamp(access, created: true);
        data.ProxmoxAccesses.Add(access);
        return secret;
    }

    private static string? RequireMac(Biz biz, AppData data, BackupObject source, BackupObject target)
    {
        if (data.TimeMachineAccesses.Any(item => item.SourceObjectId == source.Id && item.ObjectId == target.Id)) return null;
        if (data.TimeMachineAccesses.FirstOrDefault(item => item.SourceObjectId == source.Id && SourceJobs.Find(data, source.Id, item.ObjectId) is null) is { } free)
        {
            // Its backups stay at the old target; at the new one the Mac begins from the start.
            (free.ObjectId, free.HasFolder, free.UsedBytes, free.LastBackupDate, free.LastWriteDate) = (target.Id, false, 0, null, null);
            (free.DiskFreeBytes, free.DiskTotalBytes) = (0, 0);
            TimeMachineLogic.Forget(free);
            biz.Stamp(free, created: false);
            return null;
        }
        // Several targets of one instance share its server, and the name is how the Mac signs in there.
        var password = TimeMachineLogic.NewPassword();
        var access = new TimeMachineAccess
        {
            Id = biz.Store.NextId(data.TimeMachineAccesses.Select(item => item.Id)), SourceObjectId = source.Id, ObjectId = target.Id,
            Name = NameFor(source.Name, "mac", data.TimeMachineAccesses.Select(item => item.Name)), ProtectedHash = biz.Store.ProtectTimeMachineHash(SambaFiles.HashOf(password))
        };
        biz.Stamp(access, created: true);
        data.TimeMachineAccesses.Add(access);
        return password;
    }

    /// <summary>
    /// "Lisas MacBook" → "lisas-macbook": 3 to 24 lower-case letters, digits and hyphens, which Proxmox accepts as the name of a datastore, a Mac as a user and every disk as a folder.
    /// </summary>
    internal static string NameFor(string objectName, string fallback, IEnumerable<string> taken)
    {
        var text = new StringBuilder();
        foreach (var letter in objectName.ToLowerInvariant().Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss"))
        {
            if (char.IsAsciiLetterOrDigit(letter)) text.Append(letter);
            else if (text.Length > 0 && text[^1] != '-' && letter is not ('\'' or '’')) text.Append('-');
        }
        var name = Cut(text.ToString(), MaxNameLength);
        if (name.Length < 3) name = name.Length == 0 ? fallback : $"{fallback}-{name}";
        var known = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = name;
        for (var number = 2; known.Contains(free); number++) free = $"{Cut(name, MaxNameLength - 1 - number.ToString().Length)}-{number}";
        return free;

        static string Cut(string value, int length) => (value.Length > length ? value[..length] : value).Trim('-');
    }

    private static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
}
