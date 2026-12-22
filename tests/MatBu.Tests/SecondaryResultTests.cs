using System.Text.Json;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>What a Secondary reports at the end of a command arrives at the Primary, however the Secondary wrote it.</summary>
public sealed class SecondaryResultTests
{
    [Fact]
    public async Task A_native_proxmox_backup_through_a_secondary_records_its_snapshots()
    {
        await using var proxmox = await FakeProxmox.StartAsync();
        using var rig = new SecondaryRig(BackupMethod.ProxmoxNative, proxmox.Source, new BackupObject { Kind = ObjectKind.ProxmoxBackupServer, Location = proxmox.PbsLocation }, FakeProxmox.Token);
        rig.Task.SourceSelectionJson = SourceSelection.Serialize(["qemu/101", "lxc/102"]);

        var job = await rig.RunSuccessfullyAsync();

        Assert.Contains(rig.Store.Read().SecondaryCommands, command => command.Kind == SecondaryCommandKind.CreateProxmoxNativeBackup);
        var snapshot = Assert.Single(rig.Store.ReadOverview().BackupSnapshots);
        Assert.Equal((job.Id, 2, 8192L), (snapshot.TransferJobId, snapshot.FileCount, snapshot.TotalBytes));
        Assert.Equal([("qemu", 101, true), ("lxc", 102, true)],
            JsonSerializer.Deserialize<List<ProxmoxNativeSnapshotResult>>(snapshot.ManifestPath)!.Select(result => (result.GuestType, result.GuestId, result.CatalogVerified)));
        Assert.Equal(8192, job.StoredBytes);
    }

    [Fact]
    public async Task The_retention_on_a_secondary_reports_what_it_removed()
    {
        using var rig = new SecondaryRig(BackupMethod.ReverseIncremental);
        File.WriteAllText(Path.Combine(rig.Source, "a.txt"), "eins");
        var first = await rig.RunSuccessfullyAsync();
        File.WriteAllText(Path.Combine(rig.Source, "a.txt"), "zwei");
        await rig.RunSuccessfullyAsync();
        rig.Store.UpdateJob(first.Id, job => job.CreateDate = DateTimeOffset.UtcNow.AddDays(-40));
        var data = rig.Store.ReadOverview();

        var result = await rig.OnPrimary<BackupRetentionService>().ApplyForTaskAsync(rig.Task, data.Objects.Single(item => item.Id == 2), data.Instances.Single(item => item.Id == 2), CancellationToken.None);

        Assert.Equal((1, 1), (result.ExpiredVersions, result.DeletedChunks));
        Assert.Contains("1 Version(en) und 1 nicht mehr benötigte Chunk(s) entfernt", result.Message);
    }
}
