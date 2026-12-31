using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Desktop;
using MatBu.Services.Repository;

namespace MatBu.Logic;

/// <summary>A computer in the lists. <see cref="LastVersion"/> and <see cref="Active"/> are its newest finished and its current run.</summary>
/// <param name="LastVersion">Null when nothing was saved yet.</param>
public sealed record ComputerRow(DesktopDevice Device, string UserName, TransferJob? LastVersion, TransferJob? Active, TransferJob? LastRun, int VersionCount, bool IsHeld)
{
    /// <summary>After this time without a backup somebody should look.</summary>
    public static readonly TimeSpan Late = TimeSpan.FromDays(SourceJobs.ComputerPatience);

    public bool IsConnected => Device.TokenHash.Length > 0;
    public bool IsLate(DateTimeOffset now) => IsConnected && Active is null && now - (LastVersion?.CreateDate ?? Device.CreateDate) > Late;
    public string PlatformName => Device.SystemVersion.Length > 0 ? Device.SystemVersion : Device.Platform switch { "windows" => "Windows", "macos" => "macOS", _ => "Computer" };
}

/// <summary>The computers of one person and their space.</summary>
public sealed record MyComputers(IReadOnlyList<ComputerRow> Computers, long UsedBytes, long LimitBytes, string? Obstacle)
{
    public bool IsFull => LimitBytes > 0 && UsedBytes >= LimitBytes;
    public bool IsAlmostFull => LimitBytes > 0 && !IsFull && UsedBytes >= LimitBytes * 9 / 10;
}

public sealed record DesktopProfileInput(bool Enabled, long TargetId, long LimitGiB, string? Retention, int KeepAtLeast, long CopyTargetId, string? CopyRetention);

/// <summary>The computers of people: everybody connects and disconnects their own, administrators say where to and how much, and delete.</summary>
public static class DesktopLogic
{
    public const long GiB = 1024L * 1024 * 1024;
    public const long MaximumLimitGiB = 1024 * 1024;

    public static MyComputers Mine(Biz biz)
    {
        biz.RequireSignedIn();
        var userId = biz.UserId;
        return biz.Store.Query(data =>
        {
            var profile = DesktopRules.EffectiveProfileOf(data, userId);
            return new MyComputers(Rows(data, item => item.UserId == userId), profile is { UserId: > 0 } ? profile.UsedBytes : 0, profile?.LimitBytes ?? 0, DesktopRules.FindObstacle(data, profile));
        });
    }

    /// <summary>The computers of everybody, with their state and size and nothing of what is in them.</summary>
    public static IReadOnlyList<ComputerRow> All(Biz biz)
    {
        biz.RequireEditor();
        return biz.Store.Query(data => Rows(data, _ => true));
    }

    public static ComputerRow? Get(Biz biz, long id)
    {
        biz.RequireSignedIn();
        return biz.Store.Query(data => Rows(data, item => item.Id == id && biz.MaySee(item.UserId))).FirstOrDefault();
    }

    private static List<ComputerRow> Rows(AppData data, Func<DesktopDevice, bool> filter)
    {
        var devices = data.DesktopDevices.Where(filter).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (devices.Count == 0) return [];
        var runs = data.TransferJobs.Where(item => item.OwnerUserId > 0 && !TransferJobLogic.IsRestore(item)).ToLookup(item => item.TaskId);
        return [.. devices.Select(device =>
        {
            var own = runs[device.TaskId].OrderByDescending(item => item.CreateDate).ToList();
            return new ComputerRow(device, data.Users.FirstOrDefault(user => user.Id == device.UserId)?.UserName ?? "",
                own.FirstOrDefault(TransferJobLogic.IsRestorable), own.FirstOrDefault(item => TransferJobLogic.IsActive(item.State)), own.FirstOrDefault(), own.Count(TransferJobLogic.IsRestorable),
                data.Tasks.FirstOrDefault(task => task.Id == device.TaskId)?.RetentionHold == true);
        })];
    }

    // ---- Connecting ---------------------------------------------------------------------------------------------------------------

    /// <summary>The computer that waits behind a code, for the question "is this yours?".</summary>
    public static DesktopComputer? FindWaiting(Biz biz, string? code)
    {
        biz.RequireSignedIn();
        return biz.Service<DesktopPairing>().Find(code)?.Computer;
    }

    /// <summary>Why the signed-in person cannot connect a computer, or null.</summary>
    public static string? FindObstacle(Biz biz)
    {
        biz.RequireSignedIn();
        var userId = biz.UserId;
        return biz.Store.Query(data => DesktopRules.FindObstacle(data, DesktopRules.EffectiveProfileOf(data, userId)));
    }

    public static void Connect(Biz biz, string? code)
    {
        biz.RequireSignedIn();
        if (FindObstacle(biz) is { } obstacle) throw new BizException(obstacle);
        if (!biz.Service<DesktopPairing>().Approve(code, biz.User!.UserName, computer => Create(biz, computer))) throw new BizException("Dieser Code gilt nicht mehr. Bitte auf dem Computer noch einmal beginnen.", "Code");
    }

    public static void Refuse(Biz biz, string? code)
    {
        biz.RequireSignedIn();
        biz.Service<DesktopPairing>().Deny(code);
    }

    private static string Create(Biz biz, DesktopComputer computer)
    {
        var token = DesktopRules.NewToken();
        var userId = biz.UserId;
        biz.Store.Update(data =>
        {
            var now = Biz.Now;
            var profile = DesktopRules.ProfileOf(data, userId);
            if (profile is null)
            {
                var preset = DesktopRules.ProfileOf(data, DesktopRules.PresetUserId) ?? throw new BizException("Für dich ist noch kein Speicherplatz eingerichtet. Bitte frag deinen Admin.");
                profile = new DesktopProfile
                {
                    Id = biz.Store.NextId(data.DesktopProfiles.Select(item => item.Id)), UserId = userId, Enabled = preset.Enabled, TargetId = preset.TargetId, LimitBytes = preset.LimitBytes,
                    Retention = preset.Retention, KeepAtLeast = preset.KeepAtLeast, CopyTargetId = preset.CopyTargetId, CopyRetention = preset.CopyRetention
                };
                biz.Stamp(profile, created: true);
                data.DesktopProfiles.Add(profile);
            }

            // The same computer again, after a new installation or after it was disconnected: it goes on with its old versions.
            var device = data.DesktopDevices.FirstOrDefault(item => item.UserId == userId && item.TokenHash.Length == 0 && item.Platform == computer.Platform && item.Name.Equals(computer.Name, StringComparison.OrdinalIgnoreCase));
            if (device is null)
            {
                var source = new BackupObject
                {
                    Id = biz.Store.NextId(data.Objects.Select(item => item.Id)), Name = computer.Name, Kind = ObjectKind.DesktopClient, Direction = ObjectDirection.Source,
                    Location = computer.SystemVersion, Status = ObjectStatus.Healthy, OwnerUserId = userId
                };
                biz.Stamp(source, created: true);
                data.Objects.Add(source);
                // Not enabled: MatBu never starts it. The computer does.
                var task = new BackupTask
                {
                    Id = biz.Store.NextId(data.Tasks.Select(item => item.Id)), Name = computer.Name, OwnerUserId = userId, SourceId = source.Id, Method = BackupMethod.Deduplicated,
                    Enabled = false, StartsAtSource = true, WarnAfterDays = SourceJobs.ComputerPatience, State = DesktopRules.Connected
                };
                biz.Stamp(task, created: true);
                DesktopRules.Apply(profile, task, now);
                data.Tasks.Add(task);
                device = new DesktopDevice { Id = biz.Store.NextId(data.DesktopDevices.Select(item => item.Id)), UserId = userId, ObjectId = source.Id, TaskId = task.Id, Name = computer.Name, Platform = computer.Platform };
                biz.Stamp(device, created: true);
                data.DesktopDevices.Add(device);
            }

            (device.SystemVersion, device.AppVersion, device.TokenHash, device.LastSeenDate, device.DisconnectedDate) = (computer.SystemVersion, computer.AppVersion, DesktopRules.HashOf(token), now, null);
            if (data.Tasks.FirstOrDefault(item => item.Id == device.TaskId) is { } watched) SourceJobs.Watch(watched, now);
            biz.Stamp(device, created: false);
        });
        return token;
    }

    /// <summary>The computer is out at once, also in the middle of a run. Its versions stay.</summary>
    public static async Task DisconnectAsync(Biz biz, long id)
    {
        biz.RequireSignedIn();
        var device = biz.Store.Query(data => data.DesktopDevices.FirstOrDefault(item => item.Id == id));
        if (device is null || !biz.Owns(device.UserId) && !biz.IsAdmin) throw new BizException("Diesen Computer gibt es nicht.");
        await DisconnectAsync(biz.Store, biz.Service<RepositorySessionRegistry>(), device.Id, biz.UserId);
    }

    /// <summary>For the computer itself, which has no signed-in person.</summary>
    internal static async Task DisconnectAsync(Data.PersistentStore store, RepositorySessionRegistry sessions, long deviceId, long userId)
    {
        store.Update(data =>
        {
            if (data.DesktopDevices.FirstOrDefault(item => item.Id == deviceId) is not { } device) return;
            var now = Biz.Now;
            (device.TokenHash, device.DisconnectedDate, device.UpdateDate, device.UpdateUserId) = ("", now, now, userId);
            foreach (var job in data.TransferJobs.Where(item => item.TaskId == device.TaskId && item.OwnerUserId > 0 && TransferJobLogic.IsActive(item.State)))
                (job.State, job.Phase, job.CancelRequested, job.UpdateDate) = (TransferJobLogic.Cancelled, JobPhase.Cancelled, false, now);
            if (data.Tasks.FirstOrDefault(item => item.Id == device.TaskId) is { State: "Läuft" } task) task.State = DesktopRules.Connected;
        });
        await sessions.ReleaseAllAsync(DesktopRules.SessionKeyOf(deviceId));
    }

    /// <summary>Deletes a computer with all its versions, also those of the second copy. Only for administrators: a computer that was taken over must not be able to do it.</summary>
    public static async Task DeleteAsync(Biz biz, long id, CancellationToken cancellationToken)
    {
        biz.RequireAdmin();
        var (device, task, targets) = biz.Store.Query(data =>
        {
            var found = data.DesktopDevices.FirstOrDefault(item => item.Id == id);
            var job = found is null ? null : data.Tasks.FirstOrDefault(item => item.Id == found.TaskId);
            // Also where it was backed up to before its person got another target.
            var ids = job is null ? [] : data.TransferJobs.Where(item => item.TaskId == job.Id && item.SnapshotId > 0).Select(item => item.TargetObjectId).Concat([job.TargetId, job.CopyTargetId]).ToHashSet();
            return (found, job, data.Objects.Where(item => ids.Contains(item.Id)).ToList());
        });
        if (device is null || task is null) throw new BizException("Diesen Computer gibt es nicht mehr.");
        await DisconnectAsync(biz.Store, biz.Service<RepositorySessionRegistry>(), device.Id, biz.UserId);
        var group = RepositoryRules.GroupOf(task);
        foreach (var target in targets)
        {
            try
            {
                await using var session = await biz.Service<RepositoryAccess>().OpenAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
                var versions = (await session.ListSnapshotsAsync(group, cancellationToken)).Select(item => item.Id).ToList();
                if (versions.Count == 0) continue;
                await session.DeleteSnapshotsAsync(versions, cancellationToken);
                biz.Store.Update(data => RepositoryRules.MarkDeleted(data, versions, Biz.Now));
            }
            catch (RepositoryNotFoundException) { }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or RepositoryException)
            {
                throw new BizException($"Die Sicherungen in „{target.Name}“ konnten nicht gelöscht werden: {exception.Message}");
            }
        }

        biz.Store.Update(data =>
        {
            data.DesktopDevices.RemoveAll(item => item.Id == device.Id);
            data.Tasks.RemoveAll(item => item.Id == device.TaskId);
            data.Objects.RemoveAll(item => item.Id == device.ObjectId);
        });
    }

    /// <summary>The computer had lost a large part of its files, and that is right: old versions are deleted again.</summary>
    public static void ReleaseRetention(Biz biz, long id)
    {
        biz.RequireSignedIn();
        if (Get(biz, id) is not { } row) throw new BizException("Diesen Computer gibt es nicht.");
        biz.Store.UpdateTask(row.Device.TaskId, task =>
        {
            task.RetentionHold = false;
            biz.Stamp(task, created: false);
        });
    }

    // ---- What administrators allow ------------------------------------------------------------------------------------------------

    /// <summary>The profile of a person, or what they would get; <paramref name="userId"/> 0 is the preset.</summary>
    public static DesktopProfile GetProfile(Biz biz, long userId)
    {
        biz.RequireAdmin();
        return biz.Store.Query(data => DesktopRules.EffectiveProfileOf(data, userId)) ?? new DesktopProfile { Enabled = false };
    }

    /// <summary>The objects a person can back up into: folders and shares, also behind a Secondary that is new enough.</summary>
    public static IReadOnlyList<BackupObject> Targets(Biz biz)
    {
        biz.RequireAdmin();
        return biz.Store.Query(data => data.Objects.Where(item => item.OwnerUserId == 0 && RepositoryLogic.CanHoldRepository(item)).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static void SaveProfile(Biz biz, long userId, DesktopProfileInput input)
    {
        biz.RequireAdmin();
        var targets = Targets(biz);
        var retention = (input.Retention ?? "").Trim();
        var copyRetention = (input.CopyRetention ?? "").Trim();
        if (input.Enabled && targets.All(item => item.Id != input.TargetId)) throw new BizException("Bitte ein Ziel auswählen.", "Desktop.TargetId");
        if (input.LimitGiB is < 0 or > MaximumLimitGiB) throw new BizException($"Bitte einen Wert zwischen 0 und {MaximumLimitGiB} eingeben.", "Desktop.LimitGiB");
        if (!BackupTaskLogic.RetentionChoices.Contains(retention)) throw new BizException("Bitte eine Aufbewahrung auswählen.", "Desktop.Retention");
        if (input.KeepAtLeast is < 1 or > 1000) throw new BizException("Bitte einen Wert zwischen 1 und 1000 eingeben.", "Desktop.KeepAtLeast");
        if (input.CopyTargetId != 0 && (input.CopyTargetId == input.TargetId || targets.All(item => item.Id != input.CopyTargetId))) throw new BizException("Bitte ein anderes Ziel für die zweite Kopie auswählen.", "Desktop.CopyTargetId");
        if (copyRetention.Length > 0 && !BackupTaskLogic.RetentionChoices.Contains(copyRetention)) throw new BizException("Bitte eine Aufbewahrung auswählen.", "Desktop.CopyRetention");
        biz.Store.Update(data =>
        {
            if (userId != DesktopRules.PresetUserId && data.Users.All(item => item.Id != userId)) throw new BizException("Diesen Benutzer gibt es nicht mehr.");
            if (input.TargetId != 0 && data.Objects.FirstOrDefault(item => item.Id == input.TargetId) is { } target && data.Instances.FirstOrDefault(item => item.Id == target.InstanceId) is { } instance
                && MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.RepositoryOwners) is { } obstacle) throw new BizException(obstacle, "Desktop.TargetId");
            var profile = DesktopRules.ProfileOf(data, userId);
            if (profile is null)
            {
                profile = new DesktopProfile { Id = biz.Store.NextId(data.DesktopProfiles.Select(item => item.Id)), UserId = userId };
                biz.Stamp(profile, created: true);
                data.DesktopProfiles.Add(profile);
            }
            (profile.Enabled, profile.TargetId, profile.LimitBytes, profile.Retention, profile.KeepAtLeast, profile.CopyTargetId, profile.CopyRetention) =
                (input.Enabled, input.TargetId, input.LimitGiB * GiB, retention, input.KeepAtLeast, input.CopyTargetId, copyRetention);
            biz.Stamp(profile, created: false);
            if (userId == DesktopRules.PresetUserId) return;
            foreach (var task in data.Tasks.Where(item => item.OwnerUserId == userId)) DesktopRules.Apply(profile, task, Biz.Now);
        });
    }
}
