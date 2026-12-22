using MatBu.Models;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>A job has at most one version, also when MatBu ended after recording it and the job is repeated.</summary>
public sealed class RecordedVersionTests
{
    [Fact]
    public async Task A_run_that_ended_between_its_version_and_completed_is_finished_by_the_next_attempt()
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental);
        rig.Write("a.bin", "eins"u8.ToArray());
        var job = await rig.RunSuccessfullyAsync();
        // What the start of MatBu makes of a run it finds "Running"; the version is already recorded.
        rig.Store.UpdateJob(job.Id, current => { current.State = "Fehler"; current.SnapshotId = 0; current.ResolvedDestination = ""; });
        rig.Write("a.bin", "zwei"u8.ToArray());

        var again = await rig.RunSuccessfullyAsync();

        Assert.Equal(job.Id, again.Id);
        var version = Assert.Single(rig.Store.ReadOverview().BackupSnapshots);
        Assert.Equal(version.Id, again.SnapshotId);
        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(again));
    }

    [Fact]
    public async Task The_same_goes_for_a_native_proxmox_backup()
    {
        await using var proxmox = await FakeProxmox.StartAsync();
        using var rig = new SecondaryRig(BackupMethod.ProxmoxNative, proxmox.Source, new BackupObject { Kind = ObjectKind.ProxmoxBackupServer, Location = proxmox.PbsLocation }, FakeProxmox.Token);
        var job = await rig.RunSuccessfullyAsync();
        rig.Store.UpdateJob(job.Id, current => { current.State = "Fehler"; current.SnapshotId = 0; });

        var again = await rig.RunSuccessfullyAsync();

        Assert.Equal(job.Id, again.Id);
        Assert.Equal(Assert.Single(rig.Store.ReadOverview().BackupSnapshots).Id, again.SnapshotId);
    }
}
