using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.TimeMachine;
using MatBu.Tests.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.TimeMachine;

/// <summary>The accesses from the page to the files of Samba, on a Primary with a stand-in for Samba itself.</summary>
public sealed class TimeMachineHostTests : IDisposable
{
    private const long GB = TimeMachineLogic.Gigabyte;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-tm-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly PersistentStore _store;
    private readonly FakeSamba _samba;
    private readonly SambaFiles _files;
    private readonly List<IHostedService> _running = [];

    public TimeMachineHostTests()
    {
        Directory.CreateDirectory(Disk);
        _services = MatBuHost.Create(Path.Combine(_root, "data"));
        File.WriteAllText(Path.Combine(_root, "data", "users"), "root:x:0:0:root:/root:/bin/bash\n");
        _store = _services.GetRequiredService<PersistentStore>();
        _samba = (FakeSamba)_services.GetRequiredService<ISambaServer>();
        _files = _services.GetRequiredService<SambaFiles>();
        _store.Update(data =>
        {
            data.Objects.Add(new BackupObject { Id = 5, InstanceId = 1, Name = "Platte", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = Disk });
            data.Objects.Add(new BackupObject { Id = 6, InstanceId = 1, Name = "Kopie", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = Path.Combine(_root, "copy") });
        });
    }

    private string Disk => Path.Combine(_root, "disk");
    private string FolderOf(string name) => Path.Combine(Disk, "MatBu", "time-machine", name);
    private TimeMachineHost Host => _services.GetRequiredService<TimeMachineHost>();
    private TimeMachineAccessWorker Worker => _services.GetRequiredService<TimeMachineAccessWorker>();
    private Biz Biz => new(_store, _store.Read().Users.First(user => user.Role == UserRole.Admin), _services);
    private TimeMachineAccess Access(string name) => _store.Query(data => data.TimeMachineAccesses.Single(item => item.Name == name));

    private async Task StartAsync()
    {
        foreach (var service in new IHostedService[] { Host, Worker })
        {
            await service.StartAsync(CancellationToken.None);
            _running.Add(service);
        }
    }

    /// <summary>With another one that knows nothing but what lies on the disk, as after a restart.</summary>
    private TimeMachineHost CreateHost() => new(_store, _samba, _files, _services.GetRequiredService<TimeMachineReports>(), NullLogger<TimeMachineHost>.Instance, Path.Combine(_root, "data"));

    private static TimeMachineAccessInput Input(string? name, long limit = 100, bool enabled = true) => new(name, enabled, limit);

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var end = DateTime.UtcNow.AddSeconds(20); !condition() && DateTime.UtcNow < end;) await Task.Delay(50);
        Assert.True(condition());
    }

    private void Write(string name, string file, int length)
    {
        var path = Path.Combine(FolderOf(name), file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)1, length).ToArray());
    }

    [Fact]
    public async Task An_access_is_ready_at_once_and_its_limit_can_be_changed_while_the_server_runs()
    {
        await StartAsync();
        Assert.False(_samba.IsRunning);

        var (id, password) = TimeMachineLogic.SaveAccess(Biz, 5, null, Input(" Lisa-MacBook "));
        await UntilAsync(() => Access("lisa-macbook").IsReady);

        Assert.Matches("^([a-z2-9]{5}-){3}[a-z2-9]{5}$", password);
        Assert.True(Directory.Exists(FolderOf("lisa-macbook")));
        Assert.Contains($"tm-lisa-macbook:10000{id}:XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX:{SambaFiles.HashOf(password!)}:", File.ReadAllText(_files.PasswordPath));
        Assert.DoesNotContain(password!, File.ReadAllText(_files.PasswordPath));
        Assert.DoesNotContain(SambaFiles.HashOf(password!), Access("lisa-macbook").ProtectedHash);
        Assert.Contains("tm-lisa-macbook:", File.ReadAllText(_files.SystemUserPath));
        Assert.StartsWith($"{100 * GB / 1024} ", File.ReadAllText(_files.SpacePath("lisa-macbook")));
        Assert.True(File.Exists(Path.Combine(_root, "data", "time-machine", "announce.json")));

        TimeMachineLogic.SaveAccess(Biz, 5, id, Input(null, limit: 1));
        await UntilAsync(() => File.ReadAllText(_files.SpacePath("lisa-macbook")).StartsWith($"{GB / 1024} "));
        Assert.Equal(1, _samba.Starts);
    }

    [Fact]
    public async Task What_a_Mac_writes_takes_its_space_and_the_page_shows_it()
    {
        await StartAsync();
        var (id, _) = TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa", limit: 1));
        await UntilAsync(() => Access("lisa").IsReady);

        _samba.Connect(7, "lisa");
        Write("lisa", "Mac.sparsebundle/bands/0", 40_000_000);
        File.WriteAllText(Path.Combine(FolderOf("lisa"), "Mac.sparsebundle", "com.apple.TimeMachine.SnapshotHistory.plist"),
            "<plist><dict><key>Snapshots</key><array><dict><key>com.apple.backupd.SnapshotCompletionDate</key><date>2026-12-20T08:15:00Z</date></dict><dict><key>com.apple.backupd.SnapshotCompletionDate</key>\n<date>2026-12-21T09:30:00Z</date></dict></array></dict></plist>");
        // A changed limit is only the occasion: the host looks again at once.
        TimeMachineLogic.SaveAccess(Biz, 5, id, Input(null, limit: 2));
        await UntilAsync(() => Access("lisa") is { IsConnected: true, UsedBytes: >= 40_000_000 });

        var access = Access("lisa");
        Assert.InRange(access.UsedBytes, 40_000_000, 41_000_000);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero), access.LastBackupDate);
        Assert.True(TimeMachineRules.IsBackingUp(access, DateTimeOffset.UtcNow));
        var space = File.ReadAllText(_files.SpacePath("lisa")).Split(' ');
        Assert.InRange(long.Parse(space[1]), 0, (2 * GB - 40_000_000) / 1024);

        var view = TimeMachineLogic.Get(Biz, 5)!;
        Assert.Equal((2, false), (Assert.Single(view.Accesses).UsedPercent, view.Accesses[0].IsOver));
    }

    [Theory]
    [InlineData("<array/>")]
    [InlineData("<array>\n\t</array>")]
    public async Task A_first_backup_that_is_still_running_is_not_yet_the_last_backup(string emptyList)
    {
        await StartAsync();
        var (id, _) = TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa", limit: 1));
        await UntilAsync(() => Access("lisa").IsReady);

        _samba.Connect(7, "lisa");
        Write("lisa", "Mac.sparsebundle/bands/0", 40_000_000);
        // As macOS 27.2 writes it when its first backup begins.
        File.WriteAllText(Path.Combine(FolderOf("lisa"), "Mac.sparsebundle", "com.apple.TimeMachine.SnapshotHistory.plist"),
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Snapshots</key>\n\t{emptyList}\n</dict>\n</plist>\n");
        TimeMachineLogic.SaveAccess(Biz, 5, id, Input(null, limit: 2));
        await UntilAsync(() => Access("lisa") is { IsConnected: true, UsedBytes: >= 40_000_000 });

        Assert.Null(Access("lisa").LastBackupDate);
        Assert.NotNull(Access("lisa").LastWriteDate);
    }

    [Fact]
    public async Task A_new_password_and_a_deleted_access_end_the_connection_but_a_new_limit_does_not()
    {
        await StartAsync();
        var (lisa, first) = TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa"));
        var (tom, _) = TimeMachineLogic.SaveAccess(Biz, 5, null, Input("tom"));
        await UntilAsync(() => Access("lisa").IsReady && Access("tom").IsReady);
        _samba.Connect(7, "lisa");
        _samba.Connect(8, "tom");

        TimeMachineLogic.SaveAccess(Biz, 5, lisa, Input(null, limit: 50));
        await UntilAsync(() => File.ReadAllText(_files.SpacePath("lisa")).StartsWith($"{50 * GB / 1024} "));
        Assert.Equal(2, _samba.Sessions.Count);

        var second = TimeMachineLogic.RenewPassword(Biz, 5, lisa);
        await UntilAsync(() => !_samba.Sessions.ContainsKey(7));
        Assert.NotEqual(first, second);
        Assert.True(_samba.Sessions.ContainsKey(8));

        TimeMachineLogic.DeleteAccess(Biz, 5, tom);
        await UntilAsync(() => _samba.Sessions.IsEmpty);
        Assert.False(File.Exists(_files.PersonPath("tom")));
        Assert.DoesNotContain("tm-tom", File.ReadAllText(_files.SystemUserPath) + File.ReadAllText(_files.PasswordPath));
        Assert.True(Directory.Exists(FolderOf("tom")));

        TimeMachineLogic.DeleteAccess(Biz, 5, lisa);
        await UntilAsync(() => !_samba.IsRunning);
        // Neither the password nor the user of the last access stays behind.
        await UntilAsync(() => File.ReadAllText(_files.PasswordPath).Length == 0 && !File.ReadAllText(_files.SystemUserPath).Contains(SambaFiles.UserPrefix) && !Directory.EnumerateFiles(_files.PeopleFolder).Any());
        Assert.False(File.Exists(Path.Combine(_root, "data", "time-machine", "announce.json")));
    }

    [Fact]
    public async Task On_a_disk_that_is_not_mounted_no_new_backup_begins()
    {
        await StartAsync();
        var (id, _) = TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa"));
        await UntilAsync(() => Access("lisa") is { IsReady: true, HasFolder: true });
        Directory.Delete(Path.Combine(Disk, "MatBu"), recursive: true);

        TimeMachineLogic.SaveAccess(Biz, 5, id, Input(null, limit: 50));
        await UntilAsync(() => Access("lisa").ServerMessage.Contains("nicht an ihrem Platz"));

        Assert.False(Directory.Exists(FolderOf("lisa")));
        Assert.False(File.Exists(_files.PersonPath("lisa")));
        Assert.False(Access("lisa").IsReady);

        // Deleted on purpose: with a new access it begins anew.
        TimeMachineLogic.DeleteAccess(Biz, 5, id);
        await UntilAsync(() => !_samba.IsRunning);
        TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa"));
        await UntilAsync(() => Access("lisa").IsReady);
        Assert.True(Directory.Exists(FolderOf("lisa")));
    }

    /// <summary>Another MatBu has made an encrypted repository in the folder: the server leaves the access out, so it must not look ready any more.</summary>
    [Fact]
    public async Task An_access_to_a_folder_that_is_encrypted_now_says_why_it_does_not_work()
    {
        await StartAsync();
        TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa"));
        await UntilAsync(() => Access("lisa").IsReady);
        _store.Update(data => data.TargetKeys.Add(new TargetKey { Id = 1, ObjectId = 5, WantedKeyId = new string('a', 32) }));
        Worker.Wake();
        await UntilAsync(() => Access("lisa") is { IsReady: false, ServerMessage: TimeMachineLogic.NotEncrypted });
        await UntilAsync(() => !_samba.IsRunning);

        // Nothing encrypted lies there any more.
        _store.Update(data => data.TargetKeys.Clear());
        Worker.Wake();
        await UntilAsync(() => Access("lisa") is { IsReady: true, ServerMessage: "" });
    }

    [Fact]
    public async Task A_port_that_is_taken_is_named_and_another_one_helps()
    {
        _samba.StartError = "Port 445 ist auf diesem Rechner schon belegt.";
        await StartAsync();
        TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa"));
        await UntilAsync(() => Access("lisa").ServerMessage == _samba.StartError);

        _samba.StartError = null;
        TimeMachineLogic.SavePort(Biz, 5, 1445);
        // It may still come up on the old port for a moment, because that one is free now as well.
        await UntilAsync(() => _samba is { IsRunning: true, Port: 1445 } && Access("lisa").IsReady);
        Assert.Throws<BizException>(() => TimeMachineLogic.SavePort(Biz, 5, 0));
    }

    [Fact]
    public async Task After_a_restart_the_last_figures_count_until_the_folder_is_counted_again()
    {
        var share = new TimeMachineShare { Id = 1, Name = "lisa", PasswordHash = new string('A', 32), Location = Disk, LimitBytes = GB, HasFolder = true };
        Write("lisa", "Mac.sparsebundle/bands/0", 30_000_000);
        using (var first = CreateHost())
        {
            // Backups are there, but nobody has counted them yet: no Mac may write before that.
            var state = await first.ApplyAsync(new TimeMachineSettings { Shares = [share] }, CancellationToken.None);
            Assert.Contains("ermittelt", Assert.Single(state.Shares).Message);
            Assert.False(File.Exists(_files.PersonPath("lisa")));
            await first.StartAsync(CancellationToken.None);
            await UntilAsync(() => File.Exists(_files.PersonPath("lisa")));
            await UntilAsync(() => File.Exists(Path.Combine(_root, "data", "time-machine", "usage.json")));
            await first.StopAsync(CancellationToken.None);
        }
        Assert.False(_samba.IsRunning);

        using var second = CreateHost();
        var known = Assert.Single((await second.ApplyAsync(new TimeMachineSettings { Shares = [share] }, CancellationToken.None)).Shares);
        Assert.Equal("", known.Message);
        Assert.InRange(known.UsedBytes, 30_000_000, 31_000_000);
    }

    [Fact]
    public void The_rules_for_an_access()
    {
        Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(Biz, 5, null, Input("ab")));
        Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(Biz, 5, null, Input("../root")));
        Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(Biz, 5, null, Input("müller")));
        Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa", limit: 0)));
        Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(Biz, 99, null, Input("lisa")));
        TimeMachineLogic.SaveAccess(Biz, 5, null, Input("lisa"));
        Assert.Equal("Access.Name", Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(Biz, 6, null, Input("LISA"))).Field);

        var reader = new Biz(_store, new AppUser { Id = 9, UserName = "reader", Role = UserRole.User }, _services);
        Assert.Throws<ForbiddenException>(() => TimeMachineLogic.Get(reader, 5));
        Assert.Throws<ForbiddenException>(() => TimeMachineLogic.SaveAccess(reader, 5, null, Input("tom")));
        Assert.Throws<ForbiddenException>(() => TimeMachineLogic.RenewPassword(reader, 5, 1));
        Assert.Throws<ForbiddenException>(() => TimeMachineLogic.DeleteAccess(reader, 5, 1));

        Assert.Throws<BizException>(() => BackupObjectLogic.Delete(Biz, 5));
        Assert.Throws<BizException>(() => BackupObjectLogic.Save(Biz, 5, new BackupObjectInput("Platte", ObjectKind.DockerVolume, ObjectDirection.Source, "volume", "", 1, null, null)));
    }

    [Fact]
    public void A_job_waits_while_a_Mac_writes_into_its_source_but_not_forever()
    {
        var now = DateTimeOffset.UtcNow;
        _store.Update(data =>
        {
            data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 1, ObjectId = 5, Name = "lisa", ProtectedHash = "x", IsConnected = true, LastWriteDate = now, ServerDate = now, CreateDate = now, UpdateDate = now });
            BackupTask Planned(long id, long source, string selection = "[]") => new() { Id = id, Name = $"Job {id}", SourceId = source, TargetId = 6, State = "Geplant", Method = BackupMethod.Deduplicated, SourceSelectionJson = selection };
            data.Tasks.Add(Planned(1, 5));
            data.Tasks.Add(Planned(2, 5, "[\"MatBu/time-machine/lisa/Mac.sparsebundle\"]"));
            data.Tasks.Add(Planned(3, 5, "[\"MatBu/time-machine/lisa2\", \"Fotos\"]"));
            data.Tasks.Add(Planned(4, 6));
        });
        var worker = ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(_services);

        Assert.Equal([3, 4], worker.PlannedJobs().Select(item => item.Task.Id));
        Assert.Equal("lisa", TimeMachineRules.FindWriter(_store.Read(), _store.Read().Tasks.First(item => item.Id == 1), now)?.Name);

        _store.Update(data => data.TimeMachineAccesses[0].LastWriteDate = now.AddMinutes(-11));
        Assert.Equal([1, 2, 3, 4], worker.PlannedJobs().Select(item => item.Task.Id));
        // Nothing has been heard of the server for a while, so nobody knows whether the Mac is still at it.
        _store.Update(data => (data.TimeMachineAccesses[0].LastWriteDate, data.TimeMachineAccesses[0].ServerDate) = (now, now.AddMinutes(-6)));
        Assert.Equal(4, worker.PlannedJobs().Count);
    }

    [Fact]
    public async Task A_run_during_which_a_Mac_has_written_says_so()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        Directory.CreateDirectory(Path.Combine(rig.Source, "MatBu", "time-machine", "lisa"));
        File.WriteAllText(Path.Combine(rig.Source, "MatBu", "time-machine", "lisa", "band"), "x");
        rig.Store.Update(data => data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 1, ObjectId = 1, Name = "lisa", ProtectedHash = "x", LastWriteDate = DateTimeOffset.UtcNow.AddHours(1), CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow }));

        var job = await rig.RunSuccessfullyAsync();

        Assert.Contains(rig.Store.Read().JobSteps, item => item.TransferJobId == job.Id && item.State == "Warning" && item.Message.Contains("lisa"));
    }

    public void Dispose()
    {
        foreach (var service in _running) service.StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(20));
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}

/// <summary>A Mac backs up to the MatBu beside it, and that may be a Secondary.</summary>
public sealed class TimeMachineSecondaryTests
{
    [Fact]
    public async Task A_Secondary_gets_its_accesses_reports_back_and_goes_on_without_its_Primary()
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.TargetFolder);
        rig.Store.Update(data => data.Objects.First(item => item.Id == 2).Direction = ObjectDirection.Target);
        await rig.StartTimeMachineAsync();
        var admin = rig.Store.Read().Users.First(user => user.Role == UserRole.Admin);
        using var scope = rig.OnPrimary<IServiceScopeFactory>().CreateScope();
        var biz = new Biz(rig.Store, admin, scope.ServiceProvider);
        TimeMachineAccess Access() => rig.Store.Query(data => data.TimeMachineAccesses.Single());

        var (_, password) = TimeMachineLogic.SaveAccess(biz, 2, null, new TimeMachineAccessInput("lisa", true, 1));
        await UntilAsync(() => Access().IsReady, () => Access().ServerMessage);
        // The version before Time Machine could not read a database with such a command.
        await UntilAsync(() => rig.Store.Query(data => data.SecondaryCommands.All(command => command.Kind != SecondaryCommandKind.ConfigureTimeMachine)), () => "The command is still there.");

        var samba = (FakeSamba)rig.OnSecondary<ISambaServer>();
        Assert.Equal((true, 445), (samba.IsRunning, samba.Port));
        Assert.True(Directory.Exists(Path.Combine(rig.TargetFolder, "MatBu", "time-machine", "lisa")));
        Assert.True(Access() is { HasFolder: true, DiskTotalBytes: > 0 });

        // The settings lie encrypted at the Secondary, and it goes on with them after a restart.
        var kept = File.ReadAllText(Path.Combine(rig.SecondaryData, "time-machine", "settings"));
        Assert.DoesNotContain(SambaFiles.HashOf(password!), kept);
        await rig.OnSecondary<TimeMachineHost>().StopAsync(CancellationToken.None);
        Assert.False(samba.IsRunning);
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", "Secondary");
        using var again = new TimeMachineHost(rig.OnSecondary<PersistentStore>(), samba, rig.OnSecondary<SambaFiles>(), rig.OnSecondary<TimeMachineReports>(), NullLogger<TimeMachineHost>.Instance, rig.SecondaryData) { CheckInterval = TimeSpan.FromSeconds(1) };
        await again.StartAsync(CancellationToken.None);
        await UntilAsync(() => samba.IsRunning, () => "");

        // What the Mac writes now reaches the Primary by a report.
        File.WriteAllBytes(Path.Combine(rig.TargetFolder, "MatBu", "time-machine", "lisa", "band"), Enumerable.Repeat((byte)1, 5_000_000).ToArray());
        samba.Connect(7, "lisa");
        await UntilAsync(() => Access() is { IsConnected: true, UsedBytes: >= 5_000_000 }, () => $"{Access().IsConnected} {Access().UsedBytes}");
        await again.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void An_instance_speaks_only_for_its_own_targets()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        rig.Store.Update(data => data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 1, ObjectId = 2, Name = "lisa", ProtectedHash = "x", CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow }));
        var state = new TimeMachineState { IsRunning = true, Port = 445, Shares = [new TimeMachineFigures { Name = "lisa", HasFolder = true, UsedBytes = 5, DiskFreeBytes = 6, DiskTotalBytes = 7 }] };

        TimeMachineRules.Record(rig.Store, 2, state);
        Assert.Null(rig.Store.Read().TimeMachineAccesses.Single().ServerDate);

        TimeMachineRules.Record(rig.Store, 1, state);
        Assert.Equal((5, true, true), (rig.Store.Read().TimeMachineAccesses.Single().UsedBytes, rig.Store.Read().TimeMachineAccesses.Single().IsReady, rig.Store.Read().TimeMachineAccesses.Single().HasFolder));
    }

    private static async Task UntilAsync(Func<bool> condition, Func<string> state)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); !condition() && DateTime.UtcNow < end;) await Task.Delay(100);
        Assert.True(condition(), state());
    }
}
