using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MatBu.Models;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;

namespace MatBu.Logic;

/// <summary>An access of a Mac with what its row shows.</summary>
public sealed record TimeMachineAccessRow(TimeMachineAccess Access)
{
    public bool IsReady => Access is { Enabled: true, IsReady: true };
    /// <summary>No Mac has written anything yet, so it still has to be set up there.</summary>
    public bool IsUnused => Access.LastWriteDate is null;
    /// <summary>The Mac does not get more space than its limit, but a limit can be set below what it already takes.</summary>
    public bool IsOver => Access.UsedBytes > Access.LimitBytes;
    public int UsedPercent => Access.LimitBytes <= 0 ? 0 : (int)Math.Clamp(Access.UsedBytes * 100d / Access.LimitBytes, Access.UsedBytes > 0 ? 1 : 0, 100);
}

/// <summary>The page of a target for the backups of Macs: who may, how much, and what the disk has left.</summary>
public sealed record TimeMachineView(BackupObject Object, MatBuInstance Instance, IReadOnlyList<TimeMachineAccessRow> Accesses, long DiskFreeBytes, long DiskTotalBytes, long PromisedBytes)
{
    /// <summary>If every Mac used what it may, the disk would be full before.</summary>
    public bool IsOverbooked => DiskTotalBytes > 0 && PromisedBytes > DiskFreeBytes;
}

/// <summary>What a person enters for an access of a Mac.</summary>
public sealed record TimeMachineAccessInput(string? Name, bool Enabled, long LimitGigabytes);

/// <summary>
/// The accesses through which Macs back up with Time Machine to a target, each with its own password and its own space. Only administrators
/// and operators see and change something. The server itself runs at the instance of the target (<see cref="TimeMachineHost"/>).
/// </summary>
public static partial class TimeMachineLogic
{
    /// <summary>As the Mac counts it: 1000 GB are 1 TB.</summary>
    public const long Gigabyte = 1_000_000_000;
    public const long MaxLimitGigabytes = 1_000_000;
    /// <summary>Without the characters that are mistaken for each other when somebody types them.</summary>
    private const string PasswordCharacters = "abcdefghjkmnpqrstuvwxyz23456789";

    public const string NotEncrypted = "Dieses Ziel ist verschlüsselt, und Time Machine schreibt hier lesbar. Bitte ein anderes Ziel nehmen; der Mac kann seine Sicherung auch selbst verschlüsseln.";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,22}[a-z0-9]$")] private static partial Regex AccessName();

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
            [.. accesses.Select(item => new TimeMachineAccessRow(item))], newest?.DiskFreeBytes ?? 0, newest?.DiskTotalBytes ?? 0,
            accesses.Where(item => item.Enabled).Sum(item => Math.Max(0, item.LimitBytes - item.UsedBytes)));
    }

    /// <summary>Creates (<paramref name="accessId"/> null) or changes an access. A new one answers with its password, which is not kept anywhere.</summary>
    public static (long Id, string? Password) SaveAccess(Biz biz, long objectId, long? accessId, TimeMachineAccessInput input)
    {
        biz.RequireEditor();
        var target = RequireTarget(biz, objectId);
        if (biz.Store.Query(data => RepositoryRules.IsEncrypted(data, target))) throw new BizException(NotEncrypted);
        // The Mac does not tell upper from lower case in a name, and neither does this.
        var name = (input.Name ?? "").Trim().ToLowerInvariant();
        if (accessId is null && !AccessName().IsMatch(name))
            throw new BizException("Der Name braucht 3 bis 24 Zeichen: Buchstaben ohne Umlaute, Ziffern und Bindestrich, am Anfang und Ende kein Bindestrich.", "Access.Name");
        if (input.LimitGigabytes is < 1 or > MaxLimitGigabytes) throw new BizException($"Die Grenze muss zwischen 1 und {RunFormat.Count(MaxLimitGigabytes)} GB liegen.", "Access.LimitGigabytes");

        var password = accessId is null ? NewPassword() : null;
        var savedId = accessId ?? 0;
        biz.Store.Update(data =>
        {
            var access = data.TimeMachineAccesses.FirstOrDefault(item => item.Id == accessId && item.ObjectId == objectId);
            if (accessId is not null && access is null) throw new BizException("Diesen Zugang gibt es nicht mehr.");
            if (access is null)
            {
                // Several targets of one computer share its server, and the name is how the Mac signs in there.
                if (data.TimeMachineAccesses.Any(item => item.Name == name)) throw new BizException("Diesen Namen gibt es schon.", "Access.Name");
                access = new TimeMachineAccess { Id = biz.Store.NextId(data.TimeMachineAccesses.Select(item => item.Id)), ObjectId = objectId, Name = name, ProtectedHash = biz.Store.ProtectTimeMachineHash(SambaFiles.HashOf(password!)) };
                biz.Stamp(access, created: true);
                data.TimeMachineAccesses.Add(access);
                savedId = access.Id;
            }
            else biz.Stamp(access, created: false);
            (access.Enabled, access.LimitBytes) = (accessId is null || input.Enabled, input.LimitGigabytes * Gigabyte);
            if (!access.Enabled) Forget(access);
        });
        biz.Service<TimeMachineAccessWorker>().Wake();
        return (savedId, password);
    }

    /// <summary>A new password for an access; the Mac cannot get in with the old one any more.</summary>
    public static string RenewPassword(Biz biz, long objectId, long accessId)
    {
        biz.RequireEditor();
        var password = NewPassword();
        biz.Store.Update(data =>
        {
            var access = data.TimeMachineAccesses.FirstOrDefault(item => item.Id == accessId && item.ObjectId == objectId) ?? throw new BizException("Diesen Zugang gibt es nicht mehr.");
            access.ProtectedHash = biz.Store.ProtectTimeMachineHash(SambaFiles.HashOf(password));
            Forget(access);
            biz.Stamp(access, created: false);
        });
        biz.Service<TimeMachineAccessWorker>().Wake();
        return password;
    }

    /// <summary>The Mac cannot get in any more. Its backups stay where they are; an access with the same name takes them up again.</summary>
    public static void DeleteAccess(Biz biz, long objectId, long accessId)
    {
        biz.RequireEditor();
        biz.Store.Update(data => data.TimeMachineAccesses.RemoveAll(item => item.Id == accessId && item.ObjectId == objectId));
        biz.Service<TimeMachineAccessWorker>().Wake();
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

    /// <summary>Waits a moment for the server, so that the page can say right after a change whether a Mac can get in.</summary>
    public static async Task WaitForServerAsync(Biz biz, long accessId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (biz.Store.Query(data => data.TimeMachineAccesses.FirstOrDefault(item => item.Id == accessId)) is not { } access || access.ServerDate is not null) return;
            await Task.Delay(250, cancellationToken);
        }
    }

    /// <summary>What the server said before the change does not count any more.</summary>
    private static void Forget(TimeMachineAccess access) => (access.IsReady, access.IsConnected, access.ServerMessage, access.ServerDate) = (false, false, "", null);

    private static BackupObject RequireTarget(Biz biz, long objectId) =>
        biz.Store.Query(data => data.Objects.FirstOrDefault(item => item.Id == objectId)) is { } target && CanServe(target) ? target : throw new BizException("Dieses Ziel gibt es nicht mehr.");

    private static string NewPassword() => string.Join('-', Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetString(PasswordCharacters, 5)));
}
