using System.Text;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;

namespace MatBu.Tests.Engine;

/// <summary>Proxmox backs up straight into a repository: started by a job of MatBu, by its own schedule, and with the repository beside the Primary or a Secondary.</summary>
public sealed class ProxmoxReceiverJobTests
{
    private const string Name = "pve-buero";
    private const string Secret = "geheim-0123456789";

    private static byte[] Random(int seed, int length)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    private static async Task<(FakeProxmox Proxmox, SecondaryRig Rig)> CreateAsync(long sourceInstance, long targetInstance)
    {
        var proxmox = await FakeProxmox.StartAsync();
        proxmox.Guests.RemoveAll(guest => guest.Id == 103);
        proxmox.Disks[101] = Random(101, 20_000_000);
        proxmox.Disks[102] = Random(102, 5_000_000);
        proxmox.Access = (Name, $"matbu@pbs!{Name}", Secret);
        var rig = new SecondaryRig(BackupMethod.Deduplicated, proxmox.Source, credential: FakeProxmox.Token, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        rig.Store.Update(data => data.ProxmoxAccesses.Add(new ProxmoxAccess
        {
            Id = 1, ObjectId = 2, Name = Name, TokenId = $"matbu@pbs!{Name}", SecretHash = ReceiverAccess.Hash(Secret), CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow
        }));
        await rig.StartReceiversAsync();
        proxmox.Receiver = () =>
        {
            var access = rig.Store.Query(data => data.ProxmoxAccesses.First());
            return (access.ReceiverPort, access.ReceiverFingerprint);
        };
        await UntilAsync(() => rig.Store.Query(data => data.ProxmoxAccesses.First().ReceiverFingerprint.Length > 0), () => rig.Store.Query(data => data.ProxmoxAccesses.First().ReceiverMessage));
        return (proxmox, rig);
    }

    private static async Task UntilAsync(Func<bool> condition, Func<string>? state = null)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); !condition(); await Task.Delay(50))
            if (DateTime.UtcNow > end) throw new TimeoutException(state?.Invoke() ?? "It did not happen.");
    }

    private static async Task<byte[]> DownloadAsync(SecondaryRig rig, TransferJob version, string path)
    {
        var file = await rig.OnPrimary<RepositoryRestoreService>().OpenFileAsync(version, path, 0, CancellationToken.None);
        using var content = new MemoryStream();
        await using (file.Stream) await file.Stream.CopyToAsync(content);
        return content.ToArray();
    }

    private static void AssertSame(byte[] expected, byte[] actual) => Assert.True(expected.AsSpan().SequenceEqual(actual), "The content differs.");

    /// <summary>1 = Primary, 2 = Secondary; the source is the MatBu that reaches Proxmox, the target the one Proxmox sends to.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(1, 2)]
    public async Task A_job_has_Proxmox_send_only_what_has_changed(long sourceInstance, long targetInstance)
    {
        var (proxmox, rig) = await CreateAsync(sourceInstance, targetInstance);
        await using var _ = proxmox;
        using var __ = rig;
        var first = await rig.RunSuccessfullyAsync();
        Assert.Equal([101, 102], proxmox.Started);
        Assert.True(first.SourceBytes is > 25_000_000 and < 25_100_000, $"{first.SourceBytes}");
        Assert.True(first.StoredBytes > 24_900_000, $"{first.StoredBytes}");

        var before = (byte[])proxmox.Disks[101].Clone();
        proxmox.Disks[101][9_000_000] ^= 1;
        var second = await rig.RunSuccessfullyAsync();
        Assert.Equal([(101, 4 * 1024 * 1024L), (102, 0L)], proxmox.Sent.Skip(2));
        Assert.True(second.StoredBytes < 4_300_000, $"{second.StoredBytes}");
        // The description of a version holds its time and is a few bytes longer or shorter each time.
        Assert.InRange(second.SourceBytes - first.SourceBytes, -100, 100);

        // Both guests as folders, their disks as files, old and new state.
        var restores = rig.OnPrimary<RepositoryRestoreService>();
        Assert.Equal(["ct-102", "vm-101"], (await restores.BrowseAsync(second, "", CancellationToken.None)).Select(entry => entry.Name));
        Assert.Contains(await restores.BrowseAsync(second, "vm-101", CancellationToken.None), entry => entry is { Name: "drive-scsi0.img", FullPath: "vm-101/drive-scsi0.img.fidx", Size: 20_000_000 });
        AssertSame(before, await DownloadAsync(rig, first, "vm-101/drive-scsi0.img.fidx"));
        AssertSame(proxmox.Disks[101], await DownloadAsync(rig, second, "vm-101/drive-scsi0.img.fidx"));
        Assert.Equal("name: gast-101\n", Encoding.UTF8.GetString(await DownloadAsync(rig, second, "vm-101/qemu-server.conf.blob")));
        Assert.Throws<InvalidOperationException>(() => restores.Start(second, new BackupObject { Id = 9, InstanceId = 1, Kind = ObjectKind.LocalFolder, Location = rig.TargetFolder }, [], "zurück", 0));

        // What the receiver reports about these guests belongs to the runs of the job, and makes none of its own.
        await Task.Delay(500);
        Assert.Equal(2, rig.Store.ReadOverview().TransferJobs.Count);
        Assert.Equal(4, rig.Store.Query(data => data.BackupSnapshots.Count));
    }

    [Fact]
    public async Task A_guest_that_fails_is_named_and_the_next_attempt_only_fetches_that_one()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        proxmox.Exits[102] = "job errors";
        var failed = await rig.RunAsync();
        Assert.Equal("Fehler", failed.State);
        Assert.Contains("Container 102", failed.Error);
        Assert.Contains("job errors", failed.Error);
        Assert.Single(rig.Store.Query(data => data.BackupSnapshots.ToList()));

        proxmox.Exits.Remove(102);
        var job = await rig.RunSuccessfullyAsync();
        Assert.Equal(failed.Id, job.Id);
        Assert.Equal([101, 102, 102], proxmox.Started);
        Assert.Equal(["pve/pve-buero/ct/102", "pve/pve-buero/vm/101"], rig.Store.Query(data => data.BackupSnapshots.Where(item => item.TransferJobId == job.Id).Select(item => item.ManifestPath).Order(StringComparer.Ordinal).ToList()));
        Assert.True(TransferJobLogic.IsBackupVersion(job));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_backup_that_Proxmox_starts_itself_appears_as_a_run_and_its_failure_too(long targetInstance)
    {
        var (proxmox, rig) = await CreateAsync(1, targetInstance);
        await using var _ = proxmox;
        using var __ = rig;
        await proxmox.SendToReceiverAsync("qemu", 101);
        await UntilAsync(() => rig.Store.ReadOverview().TransferJobs.Count == 1);
        var job = rig.Store.ReadOverview().TransferJobs.Single();
        Assert.Equal((0L, "Completed", BackupMethod.Deduplicated), (job.TaskId, job.State, job.Method));
        Assert.Contains("VM 101", job.TaskName);
        Assert.True(TransferJobLogic.IsBackupVersion(job));
        AssertSame(proxmox.Disks[101], await DownloadAsync(rig, job, "drive-scsi0.img.fidx"));

        // The connection ends in the middle.
        var (port, fingerprint) = proxmox.Receiver();
        await using (var client = await ProxmoxReceiver.ProxmoxTestClient.OpenAsync(port, fingerprint, "backup", "vm", "101", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds(), $"matbu@pbs!{Name}:{Secret}", Name))
            await client.SendFileAsync("qemu-server.conf.blob", "name: x"u8.ToArray());
        await UntilAsync(() => rig.Store.ReadOverview().TransferJobs.Count == 2);
        var failure = rig.Store.ReadOverview().TransferJobs.MaxBy(item => item.Id)!;
        Assert.Equal("Fehler", failure.State);
        Assert.NotEmpty(failure.Error);
        Assert.Equal(job.TaskToken, failure.TaskToken);
    }

    [Fact]
    public async Task Without_an_access_or_a_storage_in_Proxmox_the_job_says_what_to_do()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        proxmox.Access = null;
        Assert.Contains("noch nicht als Storage eingetragen", (await rig.RunAsync()).Error);
        rig.Store.Update(data => data.ProxmoxAccesses.Clear());
        Assert.Contains("noch keinen Proxmox-Zugang", (await rig.RunAsync()).Error);
        await rig.OnPrimary<ProxmoxAccessWorker>().StopAsync(CancellationToken.None);
    }
}
