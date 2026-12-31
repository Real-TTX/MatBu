using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests.Engine;

/// <summary>Jobs whose source starts itself: their accesses, what an update makes of the accesses of before, and the alarm when nothing arrives any more.</summary>
public sealed class SourceJobTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-source-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly PersistentStore _store;

    public SourceJobTests()
    {
        _services = MatBuHost.Create(Path.Combine(_root, "data"));
        _store = _services.GetRequiredService<PersistentStore>();
        _store.Update(data =>
        {
            foreach (var id in new[] { 5, 6, 7 })
                data.Objects.Add(new BackupObject { Id = id, InstanceId = 1, Name = $"Ziel {id}", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = Path.Combine(_root, $"target-{id}") });
        });
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private Biz Biz => new(_store, _store.Read().Users.First(user => user.Role == UserRole.Admin), _services);
    private BackupTask Task(long id) => _store.Query(data => data.Tasks.Single(item => item.Id == id));
    private ProxmoxAccess Access() => _store.Query(data => data.ProxmoxAccesses.Single());

    /// <summary>The store as after an update to this version; the second start changes nothing any more.</summary>
    private void Restart()
    {
        var tasks = 0;
        for (var start = 0; start < 2; start++)
        {
            using (var again = MatBuHost.Create(Path.Combine(_root, "data"))) { }
            var count = _store.Query(data => data.Tasks.Count());
            if (start == 1) Assert.Equal(tasks, count);
            tasks = count;
        }
    }

    [Fact]
    public void Two_jobs_of_one_Proxmox_share_the_access_and_the_longer_retention_counts()
    {
        var pve = SourceJob.Object(Biz, ObjectKind.Proxmox, "Büro", "https://pve.test:8006", "matbu@pve!x", "secret");
        var push = SourceJob.New(ObjectKind.Proxmox, "Nachts", pve, 5);
        var first = BackupTaskLogic.Save(Biz, null, push);
        Assert.Matches("^[0-9a-f]{48}$", first.NewSecret!);
        Assert.Equal(("buero", 5L, "30 Tage", 3), (Access().Name, Access().ObjectId, Access().Retention, Access().KeepAtLeast));

        var pull = SourceJob.New(ObjectKind.Proxmox, "Monatlich", pve, 5);
        (pull.StartsAtSource, pull.Retention, pull.KeepAtLeast) = (false, "365 Tage", 1);
        var second = BackupTaskLogic.Save(Biz, null, pull);
        Assert.Null(second.NewSecret);
        Assert.Equal(("365 Tage", 3), (Access().Retention, Access().KeepAtLeast));

        // Switching off the way of Proxmox does not lock out the job of MatBu.
        SourceJob.Change(Biz, first.Id, item => item.Enabled = false);
        Assert.True(Access().Enabled);
        BackupTaskLogic.Delete(Biz, second.Id);
        Assert.Equal((false, "30 Tage"), (Access().Enabled, Access().Retention));

        // To another target it goes with the same name and token: nothing changes in Proxmox.
        var hash = Access().SecretHash;
        Assert.Null(SourceJob.Change(Biz, first.Id, item => (item.TargetId, item.Enabled) = (6, true)).NewSecret);
        Assert.Equal((6L, "buero", hash, true), (Access().ObjectId, Access().Name, Access().SecretHash, Access().Enabled));
        BackupTaskLogic.Delete(Biz, first.Id);
        Assert.Empty(_store.Query(data => data.ProxmoxAccesses.ToList()));
    }

    [Theory]
    [InlineData("Lisas MacBook", "lisas-macbook")]
    [InlineData("Lisa’s Mac (alt)", "lisas-mac-alt")]
    [InlineData("Büro/Größe", "buero-groesse")]
    [InlineData("X", "mac-x")]
    [InlineData("東京", "mac")]
    [InlineData("Ein sehr langer Name für einen Mac", "ein-sehr-langer-name-fue")]
    public void An_access_gets_its_name_from_the_object(string objectName, string expected)
    {
        Assert.Equal(expected, SourceConnectionLogic.NameFor(objectName, "mac", []));
        var second = SourceConnectionLogic.NameFor(objectName, "mac", [expected.ToUpperInvariant()]);
        Assert.EndsWith("-2", second);
        Assert.InRange(second.Length, 3, 24);
    }

    [Fact]
    public void An_update_turns_an_access_that_Proxmox_uses_into_an_object_with_a_job()
    {
        _store.Update(data =>
        {
            data.ProxmoxAccesses.Add(new ProxmoxAccess { Id = 1, ObjectId = 5, Name = "pve", TokenId = "matbu@pbs!pve", SecretHash = "hash", Enabled = true, Retention = "90 Tage", KeepAtLeast = 4, CopyTargetId = 6, CopyRetention = "30 Tage" });
            for (var day = 1; day <= 22; day += 7)
                data.TransferJobs.Add(new TransferJob { Id = 100 + day, TaskId = 0, TaskToken = "pve/pve/vm/101", TransferId = $"r{day}", State = "Completed", Method = BackupMethod.Deduplicated, TargetObjectId = 5, CreateDate = Now.AddDays(-day) });
            data.BackupSnapshots.Add(new BackupSnapshot { Id = 1, TaskId = 0, TransferJobId = 101, Token = "v1", Method = BackupMethod.Deduplicated });
        });
        Restart();

        var data = _store.Read();
        var access = Assert.Single(data.ProxmoxAccesses);
        Assert.Equal(("pve", "matbu@pbs!pve", "hash"), (access.Name, access.TokenId, access.SecretHash));
        var source = data.Objects.Single(item => item.Id == access.SourceObjectId);
        Assert.Equal((ObjectKind.Proxmox, "pve", ""), (source.Kind, source.Name, source.Location));
        var job = data.Tasks.Single(item => item.SourceId == source.Id);
        Assert.Equal((5L, true, true, BackupMethod.Deduplicated, "90 Tage", 4, 6L, "30 Tage"), (job.TargetId, job.StartsAtSource, job.Enabled, job.Method, job.Retention, job.KeepAtLeast, job.CopyTargetId, job.CopyRetention));
        // Once a week is no reason for an alarm every third day.
        Assert.Equal(8, job.WarnAfterDays);
        Assert.NotEmpty(job.Token);
        Assert.Equal(Now.AddDays(-1), job.LastRun!.Value, TimeSpan.FromSeconds(5));
        Assert.All(data.TransferJobs.Where(item => item.TargetObjectId == 5), item => Assert.Equal((job.Id, "pve/pve/vm/101"), (item.TaskId, item.TaskToken)));
        Assert.Equal(job.Id, Assert.Single(data.BackupSnapshots).TaskId);
        // The form takes it as it is.
        SourceJob.Change(Biz, job.Id, _ => { });
        Assert.Equal(("90 Tage", 4, 6L, "hash"), (Access().Retention, Access().KeepAtLeast, Access().CopyTargetId, Access().SecretHash));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_update_gives_an_access_to_the_Proxmox_whose_job_uses_it(bool isAlsoStartedThere)
    {
        var pve = SourceJob.Object(Biz, ObjectKind.Proxmox, "Keller", "https://pve.test:8006", "matbu@pve!x", "secret");
        _store.Update(data =>
        {
            data.Tasks.Add(new BackupTask { Id = 50, Name = "Gäste", SourceId = pve, TargetId = 5, Method = BackupMethod.Deduplicated, Retention = "7 Tage", KeepAtLeast = 1, Token = "t50", Enabled = true });
            data.ProxmoxAccesses.Add(new ProxmoxAccess { Id = 1, ObjectId = 5, Name = "pve", TokenId = "matbu@pbs!pve", SecretHash = "hash", Enabled = true, Retention = "90 Tage", KeepAtLeast = 4 });
            data.TransferJobs.Add(new TransferJob { Id = 100, TaskId = 0, TaskToken = "pve/pve/vm/101", TransferId = "r", State = "Completed", TargetObjectId = 5, CreateDate = Now.AddDays(isAlsoStartedThere ? -1 : -100) });
        });
        Restart();

        Assert.Equal((pve, "pve", "90 Tage"), (Access().SourceObjectId, Access().Name, Access().Retention));
        // What the access said until now is what the versions of the job were kept by.
        Assert.Equal((false, "90 Tage", 4), (Task(50).StartsAtSource, Task(50).Retention, Task(50).KeepAtLeast));
        var added = _store.Query(data => data.Tasks.Where(item => item.SourceId == pve && item.StartsAtSource).ToList());
        Assert.Equal(isAlsoStartedThere ? 1 : 0, added.Count);
    }

    [Fact]
    public void An_update_makes_objects_and_jobs_of_Macs_and_watches_the_computers()
    {
        _store.Update(data =>
        {
            data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 1, ObjectId = 5, Name = "lisa", ProtectedHash = "p", Enabled = true, LimitBytes = 200 * TimeMachineLogic.Gigabyte, LastBackupDate = Now.AddHours(-3) });
            data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 2, ObjectId = 5, Name = "tom", ProtectedHash = "p", Enabled = false, LimitBytes = TimeMachineLogic.Gigabyte });
            data.Tasks.Add(new BackupTask { Id = 60, Name = "PC", OwnerUserId = 3, SourceId = 9, TargetId = 5, Token = "t60" });
        });
        Restart();

        var data = _store.Read();
        BackupTask JobOf(string name) => data.Tasks.Single(item => item.SourceId == data.TimeMachineAccesses.Single(access => access.Name == name).SourceObjectId);
        Assert.Equal((BackupMethod.TimeMachine, true, 200 * TimeMachineLogic.Gigabyte, 7), (JobOf("lisa").Method, JobOf("lisa").Enabled, JobOf("lisa").LimitBytes, JobOf("lisa").WarnAfterDays));
        // One that was never set up at a Mac is not missed either.
        Assert.Equal((false, 0), (JobOf("tom").Enabled, JobOf("tom").WarnAfterDays));
        Assert.Equal((true, 7), (Task(60).StartsAtSource, Task(60).WarnAfterDays));
    }

    [Fact]
    public void Silence_raises_one_alarm_until_something_arrives()
    {
        var job = SourceJob.Create(Biz, ObjectKind.Proxmox, "pve", 5, item => item.WarnAfterDays = 2);
        Assert.Empty(SourceJobs.WarnAboutSilence(_store, Now.AddDays(1)));
        Assert.Equal(job.Id, Assert.Single(SourceJobs.WarnAboutSilence(_store, Now.AddDays(3))).Id);
        Assert.Empty(SourceJobs.WarnAboutSilence(_store, Now.AddDays(4)));
        var alarm = Assert.Single(_store.Query(data => data.TransferJobs.Where(item => item.TaskId == job.Id).ToList()));
        Assert.Equal(TransferJobLogic.Failed, alarm.State);
        Assert.Contains("wartet der Job auf die erste Sicherung", alarm.Error);
        Assert.Contains("Datacenter → Backup", alarm.Error);
        Assert.False(TransferJobLogic.IsBackupVersion(alarm));
        Assert.Single(DashboardLogic.Overview(Biz).Silent);

        _store.Update(data => SourceJobs.MarkArrived(data, data.Tasks.First(item => item.Id == job.Id), Now.AddDays(4), Now.AddDays(4)));
        Assert.Equal((null, "Gesichert"), (Task(job.Id).OverdueDate, Task(job.Id).State));
        Assert.Empty(SourceJobs.WarnAboutSilence(_store, Now.AddDays(5)));
        Assert.Single(SourceJobs.WarnAboutSilence(_store, Now.AddDays(7)));

        // Nobody asked for it, or the job rests.
        SourceJob.Change(Biz, job.Id, item => item.WarnAfterDays = 0);
        Assert.Empty(SourceJobs.WarnAboutSilence(_store, Now.AddDays(90)));
        SourceJob.Change(Biz, job.Id, item => (item.WarnAfterDays, item.Enabled) = (2, false));
        Assert.Empty(SourceJobs.WarnAboutSilence(_store, Now.AddDays(90)));
    }

    [Fact]
    public void A_computer_is_only_missed_while_it_is_connected()
    {
        _store.Update(data =>
        {
            data.Tasks.Add(new BackupTask { Id = 60, Name = "PC", OwnerUserId = 3, SourceId = 9, TargetId = 5, Token = "t60", StartsAtSource = true, WarnAfterDays = 7, QuietSinceDate = Now.AddDays(-9) });
            data.DesktopDevices.Add(new DesktopDevice { Id = 1, TaskId = 60, TokenHash = "" });
        });
        Assert.Empty(SourceJobs.WarnAboutSilence(_store, Now));
        _store.Update(data => data.DesktopDevices.Single().TokenHash = "x");
        Assert.Single(SourceJobs.WarnAboutSilence(_store, Now));
        Assert.Contains("am Computer", _store.Query(data => data.TransferJobs.Single(item => item.TaskId == 60).Error));
    }

    [Fact]
    public void A_Mac_has_one_run_a_day_that_nobody_can_open()
    {
        var job = SourceJob.Create(Biz, ObjectKind.Mac, "lisa", 5);
        var noon = new DateTimeOffset(Now.UtcDateTime.Date.AddDays(-1).AddHours(12), TimeSpan.Zero);
        void Report(DateTimeOffset date, long bytes) => _store.Update(data =>
        {
            var access = data.TimeMachineAccesses.Single();
            access.UsedBytes = bytes;
            SourceJobs.RecordMac(data, _store, access, date, date.AddMinutes(5));
        });
        Report(noon, 100);
        Report(noon.AddHours(1), 150);
        Report(noon.AddDays(1), 170);

        var runs = _store.Query(data => data.TransferJobs.Where(item => item.TaskId == job.Id).OrderBy(item => item.CreateDate).ToList());
        Assert.Equal([150L, 170L], runs.Select(item => item.SourceBytes));
        Assert.All(runs, run => Assert.Equal((BackupMethod.TimeMachine, TransferJobLogic.Completed), (run.Method, run.State)));
        Assert.All(runs, run => Assert.True(SourceJobs.IsFromSource(run)));
        Assert.Equal(noon.AddDays(1), Task(job.Id).LastRun);
    }

    [Theory]
    [InlineData("pve.lan", "pve", null, null, true, "https://pve.lan:8006/?node=pve")]
    [InlineData("https://pve.lan:8443/", "", "local", "/proxmox-dump", false, "https://pve.lan:8443/?storage=local&path=/proxmox-dump&verifyTls=false")]
    [InlineData("10.0.0.5", " ", "", "", true, "https://10.0.0.5:8006/")]
    [InlineData(" ", "pve", "", "", true, "")]
    public void The_address_of_a_Proxmox_is_made_of_its_fields(string server, string? node, string? storage, string? path, bool verifyTls, string expected)
    {
        var location = ProxmoxLocation.Compose(server, node, storage, path, verifyTls);
        Assert.Equal(expected, location);
        if (location.Length == 0) return;
        var place = ProxmoxLocation.Parse(location);
        Assert.Equal((node?.Trim() ?? "", storage ?? "", path ?? "", verifyTls), (place.Node, place.Storage, place.ExportPath, place.VerifyTls));
    }

    [Fact]
    public void The_address_of_a_PBS_is_made_of_its_fields()
    {
        var location = ProxmoxBackupServerLocation.Compose("pbs.lan", "backup", "pbs-backup", "", verifyTls: false);
        Assert.Equal("https://pbs.lan:8007/?datastore=backup&pveStorage=pbs-backup&verifyTls=false", location);
        var place = ProxmoxBackupServerLocation.Parse(location);
        Assert.Equal(("backup", "pbs-backup", "", false), (place.Datastore, place.PveStorage, place.Namespace, place.VerifyTls));
    }
}
