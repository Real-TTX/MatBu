using MatBu.Logic;
using MatBu.Models;

namespace MatBu.Tests.Engine;

/// <summary>Sources that start themselves, set up as on the pages: the object first, then its job.</summary>
internal static class SourceJob
{
    public static long Object(Biz biz, ObjectKind kind, string name, string location = "", string? tokenId = null, string? token = null) =>
        BackupObjectLogic.Save(biz, null, new BackupObjectInput(name, kind, ObjectDirection.Source, location, "", 1, tokenId, token));

    /// <summary>A job that Proxmox or a Mac starts itself, with the token or password when it got one.</summary>
    public static BackupTask Create(Biz biz, ObjectKind kind, string name, long targetId, Action<BackupTask>? change = null)
    {
        var job = New(kind, name, Object(biz, kind, name), targetId);
        change?.Invoke(job);
        return BackupTaskLogic.Save(biz, null, job);
    }

    public static BackupTask Change(Biz biz, long id, Action<BackupTask> change)
    {
        var job = BackupTaskLogic.Get(biz, id)!;
        // What the form sends back.
        job.LimitGigabytes = job.LimitBytes / TimeMachineLogic.Gigabyte;
        change(job);
        return BackupTaskLogic.Save(biz, id, job);
    }

    public static BackupTask New(ObjectKind kind, string name, long sourceId, long targetId) => new()
    {
        Name = name, SourceId = sourceId, TargetId = targetId, StartsAtSource = true, Method = kind == ObjectKind.Mac ? BackupMethod.TimeMachine : BackupMethod.Deduplicated,
        Schedule = "Daily 03:30", Retention = "30 Tage", KeepAtLeast = 3, Enabled = true, LimitGigabytes = 100
    };
}
