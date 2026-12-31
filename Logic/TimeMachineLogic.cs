using System.Security.Cryptography;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;

namespace MatBu.Logic;

/// <summary>An access of a Mac with what its row shows.</summary>
public sealed record TimeMachineAccessRow(TimeMachineAccess Access, BackupTask? Job = null)
{
    public string Title => Job?.Name ?? Access.Name;
    public bool IsReady => Access is { Enabled: true, IsReady: true };
    /// <summary>No Mac has written anything yet, so it still has to be set up there.</summary>
    public bool IsUnused => Access.LastWriteDate is null;
    /// <summary>The Mac does not get more space than its limit, but a limit can be set below what it already takes.</summary>
    public bool IsOver => Access.UsedBytes > Access.LimitBytes;
    public int UsedPercent => Access.LimitBytes <= 0 ? 0 : (int)Math.Clamp(Access.UsedBytes * 100d / Access.LimitBytes, Access.UsedBytes > 0 ? 1 : 0, 100);
}

/// <summary>How a Mac finds the server of an instance.</summary>
/// <param name="IsOnPrimary">The address of a Secondary is not known here.</param>
/// <param name="HasOwnPort">
/// Time Machine keeps the password of an address without its port and then does not find it again ("Authentication error" with macOS 27.2). With a port of its own the
/// server is therefore chosen by its name in the network; the Finder takes the address all the same.
/// </param>
public sealed record MacServer(bool IsOnPrimary, bool HasOwnPort, string Name, string Address)
{
    /// <param name="host">The name under which the person has opened this MatBu.</param>
    public static MacServer Of(MatBuInstance instance, string host)
    {
        var (isOnPrimary, hasOwnPort) = (instance.Role == InstanceRole.Primary, instance.TimeMachinePort != TimeMachineRules.DefaultPort);
        return new MacServer(isOnPrimary, hasOwnPort, TimeMachineRules.ServerNameOf(instance.Name),
            $"smb://{(isOnPrimary ? host : $"<Adresse von {instance.Name}>")}{(hasOwnPort ? $":{instance.TimeMachinePort}" : "")}/{TimeMachineRules.ShareName}");
    }
}

/// <summary>The page of a target for the backups of Macs: who may, how much, and what the disk has left.</summary>
public sealed record TimeMachineView(BackupObject Object, MatBuInstance Instance, IReadOnlyList<TimeMachineAccessRow> Accesses, long DiskFreeBytes, long DiskTotalBytes, long PromisedBytes)
{
    /// <summary>If every Mac used what it may, the disk would be full before.</summary>
    public bool IsOverbooked => DiskTotalBytes > 0 && PromisedBytes > DiskFreeBytes;
}

/// <summary>
/// The server through which Macs back up with Time Machine to a target. Each Mac has a job (<see cref="BackupTaskLogic"/>) with a password and a space of its own. Only
/// administrators and operators see and change something. The server itself runs at the instance of the target (<see cref="TimeMachineHost"/>).
/// </summary>
public static class TimeMachineLogic
{
    /// <summary>As the Mac counts it: 1000 GB are 1 TB.</summary>
    public const long Gigabyte = 1_000_000_000;
    public const long MaxLimitGigabytes = 1_000_000;
    /// <summary>Without the characters that are mistaken for each other when somebody types them.</summary>
    private const string PasswordCharacters = "abcdefghjkmnpqrstuvwxyz23456789";

    public const string NotEncrypted = "Dieses Ziel ist verschlüsselt, und Time Machine schreibt hier lesbar. Bitte ein anderes Ziel nehmen; der Mac kann seine Sicherung auch selbst verschlüsseln.";


    /// <summary>Only what lies on a disk of the instance itself: Samba cannot pass on a share of another server.</summary>
    public static bool CanServe(BackupObject item) => item.Direction != ObjectDirection.Source && item.Kind == ObjectKind.LocalFolder;

    public static TimeMachineView? Get(Biz biz, long objectId)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        if (data.Objects.FirstOrDefault(item => item.Id == objectId) is not { } target || !CanServe(target)) return null;
        var accesses = data.TimeMachineAccesses.Where(item => item.ObjectId == objectId).OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
        // They all lie on the same disk, so the newest figure is the one that counts.
        var newest = accesses.Where(item => item.DiskTotalBytes > 0).MaxBy(item => item.ServerDate);
        return new TimeMachineView(target, data.Instances.FirstOrDefault(item => item.Id == target.InstanceId) ?? new MatBuInstance { Name = "Unbekannt" },
            [.. accesses.Select(item => new TimeMachineAccessRow(item, SourceJobs.Find(data, item.SourceObjectId, objectId)))], newest?.DiskFreeBytes ?? 0, newest?.DiskTotalBytes ?? 0,
            accesses.Where(item => item.Enabled).Sum(item => Math.Max(0, item.LimitBytes - item.UsedBytes)));
    }

    /// <summary>The port of the server at the instance of this target. A NAS shares its own folders on 445, so MatBu needs another one there.</summary>
    public static void SavePort(Biz biz, long objectId, int port)
    {
        biz.RequireEditor();
        var target = RequireTarget(biz, objectId);
        if (port is < 1 or > 65535) throw new BizException("Der Port muss zwischen 1 und 65535 liegen.", "Port");
        biz.Store.Update(data =>
        {
            var instance = data.Instances.FirstOrDefault(item => item.Id == target.InstanceId) ?? throw new BizException("Die Instanz dieses Ziels gibt es nicht mehr.");
            if (instance.TimeMachinePort == port) return;
            instance.TimeMachinePort = port;
            biz.Stamp(instance, created: false);
        });
        biz.Service<TimeMachineAccessWorker>().Wake();
    }

    /// <summary>What the server said before the change does not count any more.</summary>
    internal static void Forget(TimeMachineAccess access) => (access.IsReady, access.IsConnected, access.ServerMessage, access.ServerDate) = (false, false, "", null);

    private static BackupObject RequireTarget(Biz biz, long objectId) =>
        biz.Store.Query(data => data.Objects.FirstOrDefault(item => item.Id == objectId)) is { } target && CanServe(target) ? target : throw new BizException("Dieses Ziel gibt es nicht mehr.");

    internal static string NewPassword() => string.Join('-', Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetString(PasswordCharacters, 5)));
}
