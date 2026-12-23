using System.Text;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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
        // What has been saved can be restored all the same.
        Assert.True(TransferJobLogic.IsRestorable(failed));
        Assert.False(TransferJobLogic.IsBackupVersion(failed));
        // Also while the next attempt is running, and when that one is cancelled.
        foreach (var state in new[] { TransferJobLogic.Running, TransferJobLogic.Cancelled })
        {
            rig.Store.UpdateJob(failed.Id, job => job.State = state);
            Assert.True(TransferJobLogic.IsRestorable(rig.Store.Query(data => data.TransferJobs.First(job => job.Id == failed.Id))));
        }
        rig.Store.UpdateJob(failed.Id, job => job.State = TransferJobLogic.Failed);
        AssertSame(proxmox.Disks[101], await DownloadAsync(rig, failed, "drive-scsi0.img.fidx"));

        proxmox.Exits.Remove(102);
        var job = await rig.RunSuccessfullyAsync();
        Assert.Equal(failed.Id, job.Id);
        Assert.Equal([101, 102, 102], proxmox.Started);
        Assert.Equal(["pve/pve-buero/ct/102", "pve/pve-buero/vm/101"], rig.Store.Query(data => data.BackupSnapshots.Where(item => item.TransferJobId == job.Id).Select(item => item.ManifestPath).Order(StringComparer.Ordinal).ToList()));
        Assert.True(TransferJobLogic.IsBackupVersion(job));
    }

    [Fact]
    public async Task The_next_start_saves_every_guest_again_after_a_run_that_was_given_up()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        rig.Store.Update(data => data.Tasks.First().MaxRetryAttempts = 1);
        proxmox.Exits[102] = "job errors";
        var failed = await rig.RunAsync();
        Assert.Equal("Fehler", TaskOf(rig).State);

        // The next night one guest has changed and the other one works again.
        proxmox.Disks[101][0] ^= 1;
        proxmox.Exits.Remove(102);
        var job = await rig.RunSuccessfullyAsync();
        Assert.NotEqual(failed.Id, job.Id);
        Assert.Equal([101, 102, 101, 102], proxmox.Started);
        AssertSame(proxmox.Disks[101], await DownloadAsync(rig, job, "vm-101/drive-scsi0.img.fidx"));
    }

    [Fact]
    public async Task A_guest_that_fails_every_night_holds_up_neither_the_others_nor_the_schedule()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        var scheduler = new BackupScheduler(rig.Store, NullLogger<BackupScheduler>.Instance, rig.OnPrimary<GeneralSettingsStore>());
        proxmox.Exits[102] = "job errors";
        var nights = new List<long> { (await rig.RunAsync()).Id };

        // An attempt that is due goes on with the same run.
        Due(task => task.NextRetryDate = DateTimeOffset.UtcNow.AddSeconds(-1));
        nights.Add((await rig.RunAsync()).Id);
        Assert.Equal([101, 102, 102], proxmox.Started);
        Assert.Equal(nights[0], nights[1]);

        // The next night comes before the attempts are used up: it is a start of its own, with every guest and with a failure of its own to report.
        Due(task => task.NextRunDate = DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.True(TaskOf(rig).NextRunDate > DateTimeOffset.UtcNow);
        nights.Add((await rig.RunAsync()).Id);
        Assert.Equal([101, 102, 102, 101, 102], proxmox.Started);
        Assert.NotEqual(nights[0], nights[2]);
        Assert.Equal(["Fehler", "Fehler"], rig.Store.ReadOverview().TransferJobs.Select(job => job.State));

        void Due(Action<BackupTask> change)
        {
            Assert.Equal(BackupScheduler.RetryWaitingState, TaskOf(rig).State);
            rig.Store.UpdateTask(rig.Task.Id, change);
            scheduler.ScheduleDueTasks();
            Assert.Equal("Geplant", TaskOf(rig).State);
        }
    }

    [Fact]
    public async Task After_a_restart_of_MatBu_the_run_goes_on_with_the_guests_that_are_missing()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        proxmox.Exits[102] = "job errors";
        var interrupted = await rig.RunAsync();
        rig.Store.UpdateJob(interrupted.Id, job => job.State = "Running");
        rig.Store.UpdateTask(rig.Task.Id, task => (task.State, task.NextRetryDate) = ("Läuft", null));
        ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(rig.OnPrimary<IServiceProvider>()).RecoverInterruptedJobs();
        Assert.Equal("Geplant", TaskOf(rig).State);

        proxmox.Exits.Remove(102);
        // However long it had to wait for its turn; no site was away.
        rig.Store.UpdateJob(interrupted.Id, job => job.UpdateDate = DateTimeOffset.UtcNow.AddDays(-2));
        Assert.Equal(interrupted.Id, (await rig.RunSuccessfullyAsync()).Id);
        Assert.Equal([101, 102, 102], proxmox.Started);
    }

    [Fact]
    public async Task When_the_next_start_is_due_before_a_run_goes_on_after_a_restart_it_saves_every_guest()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        proxmox.Exits[102] = "job errors";
        var interrupted = await rig.RunAsync();
        rig.Store.UpdateJob(interrupted.Id, job => (job.State, job.Attempt) = ("Running", 2));
        rig.Store.UpdateTask(rig.Task.Id, task => (task.State, task.NextRetryDate, task.NextRunDate) = ("Läuft", null, DateTimeOffset.UtcNow.AddSeconds(-1)));
        ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(rig.OnPrimary<IServiceProvider>()).RecoverInterruptedJobs();

        new BackupScheduler(rig.Store, NullLogger<BackupScheduler>.Instance, rig.OnPrimary<GeneralSettingsStore>()).ScheduleDueTasks();
        proxmox.Exits.Remove(102);

        Assert.NotEqual(interrupted.Id, (await rig.RunSuccessfullyAsync()).Id);
        Assert.Equal([101, 102, 101, 102], proxmox.Started);
        Assert.Equal("Abgebrochen", rig.Store.FindJob(interrupted.Id)!.State);
    }

    [Fact]
    public async Task The_attempts_run_out_when_one_guest_keeps_failing()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        proxmox.Disks[101] = Random(101, 70_000_000);
        proxmox.Exits[102] = "job errors";
        rig.Store.Update(data => data.Tasks.First().MaxRetryAttempts = 2);
        await rig.RunAsync();
        Assert.Equal(BackupScheduler.RetryWaitingState, TaskOf(rig).State);
        // Stores nothing: this was the last one.
        await rig.RunAsync();
        Assert.Equal("Fehler", TaskOf(rig).State);
        Assert.Equal([101, 102, 102], proxmox.Started);
    }

    [Fact]
    public async Task A_guest_whose_version_is_no_longer_at_the_target_is_saved_again()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        proxmox.Exits[102] = "job errors";
        await rig.RunAsync();
        await using (var session = await rig.OnPrimary<RepositoryAccess>().OpenAsync(rig.Store.Query(data => data.Objects.First(item => item.Id == 2)), new SessionRequest { Purpose = SessionPurpose.Manage }, CancellationToken.None))
            await session.DeleteSnapshotsAsync([.. (await session.ListSnapshotsAsync(null, CancellationToken.None)).Select(version => version.Id)], CancellationToken.None);

        proxmox.Exits.Remove(102);
        await rig.RunSuccessfullyAsync();
        Assert.Equal([101, 102, 101, 102], proxmox.Started);
    }

    [Fact]
    public async Task A_job_that_is_cancelled_leaves_no_second_run_behind()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        // The test plays the QEMU of this guest: it is still sending.
        proxmox.Exits[101] = null;
        using var cancel = new CancellationTokenSource();
        var run = rig.OnPrimary<BackupTaskExecutor>().ExecuteAsync(rig.Task, cancel.Token);
        await UntilAsync(() => proxmox.Started.Contains(101));
        var (port, fingerprint) = proxmox.Receiver();
        var client = await ProxmoxReceiver.ProxmoxTestClient.OpenAsync(port, fingerprint, "backup", "vm", "101", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), $"matbu@pbs!{Name}:{Secret}", Name);
        await client.SendFileAsync("qemu-server.conf.blob", "name: x"u8.ToArray());

        var job = rig.Store.ReadOverview().TransferJobs.Single();
        rig.Store.UpdateJob(job.Id, item => item.CancelRequested = true);
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        await client.DisposeAsync();
        Assert.Equal([101], proxmox.Stopped);

        // The next backup is reported after the one that was stopped, and it is none of the business of that job.
        await proxmox.SendToReceiverAsync("lxc", 102);
        await UntilAsync(() => rig.Store.ReadOverview().TransferJobs.Any(item => item.TaskName.Contains("Container 102")));
        Assert.Equal(["Abgebrochen", "Completed"], rig.Store.ReadOverview().TransferJobs.OrderBy(item => item.Id).Select(item => item.State));
    }

    [Fact]
    public async Task A_Secondary_that_starts_without_its_settings_gets_them_again()
    {
        var (proxmox, rig) = await CreateAsync(1, 2);
        await using var _ = proxmox;
        using var __ = rig;
        var before = proxmox.Receiver();

        // MatBu there is started anew, and its data folder is empty.
        await rig.OnSecondary<ProxmoxReceiverHost>().StopAsync(CancellationToken.None);
        await rig.OnSecondary<SecondaryRepositoryWorker>().StopAsync(CancellationToken.None);
        Directory.Delete(Path.Combine(rig.SecondaryData, "proxmox-receiver"), recursive: true);
        await rig.OnSecondary<ProxmoxReceiverHost>().StartAsync(CancellationToken.None);
        await rig.OnSecondary<SecondaryRepositoryWorker>().StartAsync(CancellationToken.None);

        await UntilAsync(() =>
        {
            rig.OnPrimary<ProxmoxAccessWorker>().Wake();
            return proxmox.Receiver() != before;
        }, () => "The Primary did not send the accesses again.");
        Assert.NotEqual(before.Fingerprint, proxmox.Receiver().Fingerprint);
        await proxmox.SendToReceiverAsync("qemu", 101);
    }

    [Fact]
    public async Task A_new_token_ends_what_is_open_with_the_old_one_and_nothing_else()
    {
        var (proxmox, rig) = await CreateAsync(1, 1);
        await using var _ = proxmox;
        using var __ = rig;
        var biz = new Biz(rig.Store, new AppUser { Id = 7, UserName = "test", Role = UserRole.Operator }, rig.OnPrimary<IServiceProvider>());
        rig.Store.Update(data => data.Objects.First(item => item.Id == 2).Direction = ObjectDirection.Target);
        var (_, otherSecret) = RepositoryLogic.SaveAccess(biz, 2, null, new ProxmoxAccessInput("pve-werk", true, "30 Tage", 3, 0, null));
        var (port, fingerprint) = proxmox.Receiver();
        var other = await OpenOtherAsync();
        await using var old = await ProxmoxReceiver.ProxmoxTestClient.OpenAsync(port, fingerprint, "backup", "vm", "101", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), $"matbu@pbs!{Name}:{Secret}", Name);
        await old.SendFileAsync("qemu-server.conf.blob", "name: x"u8.ToArray());

        RepositoryLogic.RenewSecret(biz, 2, 1);
        await UntilAsync(() => rig.Store.ReadOverview().TransferJobs.Any(job => job.State == "Fehler"), () => "The backup with the old token goes on.");
        Assert.Contains("geändert", rig.Store.ReadOverview().TransferJobs.Single().Error);
        await Assert.ThrowsAnyAsync<Exception>(() => old.SendFileAsync("fw.conf.blob", "x"u8.ToArray()));

        await using (other)
        {
            await other.SendFileAsync("qemu-server.conf.blob", "name: y"u8.ToArray());
            await other.FinishAsync();
        }
        await UntilAsync(() => rig.Store.ReadOverview().TransferJobs.Any(job => job.State == "Completed" && job.TaskName.StartsWith("pve-werk")));

        // The new access is brought to the receiver in the background.
        async Task<ProxmoxReceiver.ProxmoxTestClient> OpenOtherAsync()
        {
            for (var end = DateTime.UtcNow.AddSeconds(30); ; await Task.Delay(50))
                try { return await ProxmoxReceiver.ProxmoxTestClient.OpenAsync(port, fingerprint, "backup", "vm", "200", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), $"matbu@pbs!pve-werk:{otherSecret}", "pve-werk"); }
                catch (ProxmoxReceiver.RefusedException) when (DateTime.UtcNow < end) { }
        }
    }

    private static BackupTask TaskOf(SecondaryRig rig) => rig.Store.Query(data => data.Tasks.First());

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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_backup_that_ends_because_MatBu_is_restarted_is_in_the_list_afterwards(long instance)
    {
        var (proxmox, rig) = await CreateAsync(1, instance);
        await using var _ = proxmox;
        using var __ = rig;
        var host = instance == 1 ? rig.OnPrimary<ProxmoxReceiverHost>() : rig.OnSecondary<ProxmoxReceiverHost>();
        var reports = (instance == 1 ? rig.OnPrimary<ReceiverReports>() : rig.OnSecondary<ReceiverReports>()).Folder;
        var (port, fingerprint) = proxmox.Receiver();
        await using var client = await ProxmoxReceiver.ProxmoxTestClient.OpenAsync(port, fingerprint, "backup", "vm", "101", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), $"matbu@pbs!{Name}:{Secret}", Name);
        await client.SendFileAsync("qemu-server.conf.blob", "name: x"u8.ToArray());

        await host.StopAsync(CancellationToken.None);
        Assert.Single(Directory.GetFiles(reports));
        Assert.Empty(rig.Store.ReadOverview().TransferJobs);
        await host.StartAsync(CancellationToken.None);

        await UntilAsync(() => rig.Store.ReadOverview().TransferJobs.Count == 1 && Directory.GetFiles(reports).Length == 0);
        var job = rig.Store.ReadOverview().TransferJobs.Single();
        Assert.Equal(("Fehler", "MatBu wurde während der Sicherung beendet."), (job.State, job.Error));
        Assert.Contains("VM 101", job.TaskName);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_report_stays_with_its_sender_until_the_job_over_the_same_access_has_ended(long instance)
    {
        var (proxmox, rig) = await CreateAsync(1, instance);
        await using var _ = proxmox;
        using var __ = rig;
        var reports = instance == 1 ? rig.OnPrimary<ReceiverReports>() : rig.OnSecondary<ReceiverReports>();
        reports.FirstPause = TimeSpan.FromMilliseconds(50);
        var runs = rig.OnPrimary<ProxmoxRuns>();
        var run = runs.Begin(rig.Store.Query(data => data.ProxmoxAccesses.First()));
        var (port, fingerprint) = proxmox.Receiver();
        await using (var client = await ProxmoxReceiver.ProxmoxTestClient.OpenAsync(port, fingerprint, "backup", "vm", "101", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), $"matbu@pbs!{Name}:{Secret}", Name))
            await client.SendFileAsync("qemu-server.conf.blob", "name: x"u8.ToArray());

        await UntilAsync(() => run.Held.Count == 1);
        await Task.Delay(300);
        Assert.Single(Directory.GetFiles(reports.Folder));
        Assert.Empty(rig.Store.ReadOverview().TransferJobs);

        runs.End(run, []);
        await UntilAsync(() => Directory.GetFiles(reports.Folder).Length == 0);
        Assert.Equal("Fehler", rig.Store.ReadOverview().TransferJobs.Single().State);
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
