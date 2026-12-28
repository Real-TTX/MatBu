using System.Text;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;

namespace MatBu.Tests.Engine;

/// <summary>A target with "Sicherungen verschlüsseln" through the real executor, beside the Primary and at a Secondary.</summary>
public sealed class EncryptedTargetTests
{
    private const string Name = "Kündigung Müller.docx", Folder = "Personalakten", Content = "Hiermit kündigen wir das Arbeitsverhältnis";
    private static readonly Dictionary<string, byte[]> Names = Secrets.FormsOf("Personalakten", "Müller", "Kündigung", "Hiermit", "Großauftrag", "Prüfjob");

    private static void Write(string folder, string path, byte[] content)
    {
        var file = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    private static void Fill(string folder)
    {
        Write(folder, $"{Folder}/{Name}", Encoding.UTF8.GetBytes(Content));
        Write(folder, $"{Folder}/Großauftrag.bin", RepositoryFixture.Random(6_000_000, 1));
        for (var index = 0; index < 20; index++) Write(folder, $"{index:D2} {Name}", Encoding.UTF8.GetBytes($"{Content} {index}"));
    }

    private static RepositoryKey Encrypt(PersistentStore store, bool isConfirmed = true, RepositoryKey? key = null)
    {
        key ??= RepositoryKey.Create();
        store.Update(data => store.SetTargetKey(data, 2, key, isConfirmed, 0));
        return key;
    }

    private static string[] FilesOf(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];

    private static async Task<TransferJob> EndOfAsync(PersistentStore store, long id)
    {
        for (var end = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < end; await Task.Delay(50))
            if (store.FindJob(id) is { State: not "Running" } job) return job;
        throw new TimeoutException("The restore did not end: " + store.FindJob(id)?.Phase);
    }

    private static Biz As(SecondaryRig rig, UserRole role = UserRole.Admin) => new(rig.Store, new AppUser { Id = 1, UserName = "wer", Role = role }, new Services(rig));
    private sealed class Services(SecondaryRig rig) : IServiceProvider
    {
        public object? GetService(Type type) => typeof(SecondaryRig).GetMethod(nameof(SecondaryRig.OnPrimary))!.MakeGenericMethod(type).Invoke(rig, null);
    }

    // ---- What a Secondary keeps ---------------------------------------------------------------------------------------------------

    /// <summary>1 = Primary, 2 = Secondary. The target lies at the Secondary, as it does when the second copy is at another site: all of it may be stolen together.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Neither_the_target_nor_the_data_of_its_Secondary_shows_a_name_a_content_or_the_key(long sourceInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: sourceInstance, targetInstance: 2);
        var key = Encrypt(rig.Store);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        var first = await rig.RunSuccessfullyAsync();
        Write(rig.Source, $"{Folder}/neu {Name}", Encoding.UTF8.GetBytes(Content + " fristlos"));
        var second = await rig.RunSuccessfullyAsync();
        Assert.InRange(second.SourceBytes - first.SourceBytes, 1, 100);
        Assert.InRange(second.StoredBytes, 1, 100_000);
        // The most talkative there can be: a pack is gone, and the check names the versions it belongs to.
        var pack = Directory.GetFiles(rig.TargetFolder, "*.pack", SearchOption.AllDirectories).MaxBy(path => new FileInfo(path).Length)!;
        File.Move(pack, pack + ".weg");
        await using (var session = await rig.OnPrimary<RepositoryAccess>().OpenAsync(rig.Store.Query(data => data.Objects.First(item => item.Id == 2)), new SessionRequest { Purpose = SessionPurpose.Manage }, default))
        {
            Assert.NotEmpty((await session.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, default)).DamagedVersions);
            File.Move(pack + ".weg", pack);
            await session.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, default);
        }

        // The Primary shows names, contents and a restored folder; the Secondary has helped with all of that.
        var restores = rig.OnPrimary<RepositoryRestoreService>();
        Assert.Contains(await restores.BrowseAsync(second, Folder, default), entry => entry.Name == Name);
        var file = await restores.OpenFileAsync(first, $"{Folder}/{Name}", 0, default);
        using (var reader = new StreamReader(file.Stream)) Assert.Equal(Content, await reader.ReadToEndAsync());
        foreach (var instance in new[] { 1L, 2L })
        {
            var folder = Path.Combine(rig.TargetFolder + "-zurück", instance.ToString());
            Directory.CreateDirectory(folder);
            var job = await EndOfAsync(rig.Store, restores.Start(second, new BackupObject { Id = 50 + instance, InstanceId = instance, Name = "Rücksicherung", Kind = ObjectKind.LocalFolder, Location = folder }, [], "alles", 0));
            Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
            BackupRig.AssertSame(BackupRig.ReadFolder(rig.Source), BackupRig.ReadFolder(Path.Combine(folder, "alles")));
        }

        Secrets.AssertNone([rig.TargetFolder, rig.SecondaryData, rig.SecondaryLog], Names, Secrets.FormsOf(key));
        // The database of the Primary has the key and every order it ever gave, but not for whoever only reads the file.
        Secrets.AssertNone([rig.PrimaryData], Secrets.FormsOf(key));
    }

    /// <summary>
    /// A computer that only shows a version, writes it back or reads the source keeps lists of files as well. When it has an encrypted target, they may name what lies there,
    /// also for a job that goes elsewhere.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reading_and_restoring_leave_no_names_behind_where_an_encrypted_target_is(bool isRepositoryEncrypted)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: 2, targetInstance: 1);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        if (isRepositoryEncrypted) Encrypt(rig.Store);
        else
            rig.Store.Update(data =>
            {
                data.Objects.Add(new BackupObject { Id = 3, InstanceId = 2, Name = "Zweitkopie", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = rig.TargetFolder + "-verschlüsselt" });
                rig.Store.SetTargetKey(data, 3, RepositoryKey.Create(), isConfirmed: true, 0);
            });
        var version = await rig.RunSuccessfullyAsync();
        var restores = rig.OnPrimary<RepositoryRestoreService>();
        Assert.Contains(await restores.BrowseAsync(version, Folder, default), entry => entry.Name == Name);
        var folder = Directory.CreateDirectory(rig.TargetFolder + "-zurück").FullName;
        var job = await EndOfAsync(rig.Store, restores.Start(version, new BackupObject { Id = 50, InstanceId = 2, Name = "Rücksicherung", Kind = ObjectKind.LocalFolder, Location = folder }, [], "alles", 0));
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        BackupRig.AssertSame(BackupRig.ReadFolder(rig.Source), BackupRig.ReadFolder(Path.Combine(folder, "alles")));

        var kept = Path.Combine(rig.SecondaryData, "source-state");
        Assert.NotEmpty(Directory.GetDirectories(kept, "restore-metadata*"));
        Assert.True(Directory.GetDirectories(kept).Length > 1);
        Secrets.AssertNone([rig.SecondaryData, rig.SecondaryLog], Names);
        // The Primary has only the encrypted repository, and what it kept while it showed the version.
        if (isRepositoryEncrypted) Secrets.AssertNone([Path.Combine(rig.PrimaryData, "source-state")], Names);
    }

    /// <summary>What was kept while nothing here was encrypted is not needed any more.</summary>
    [Fact]
    public async Task Lists_of_files_from_before_the_first_encrypted_target_are_thrown_away()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        Fill(rig.Source);
        var version = await rig.RunSuccessfullyAsync();
        Assert.NotEmpty(await rig.Get<RepositoryRestoreService>().BrowseAsync(version, Folder, default));
        var state = Path.Combine(rig.DataPath, "source-state");
        Assert.True(Directory.Exists(Path.Combine(state, "restore-metadata")));

        rig.Store.Update(data =>
        {
            data.Objects.Add(new BackupObject { Id = 3, InstanceId = 1, Name = "Verschlüsselt", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = rig.Target.Location + "-verschlüsselt" });
            rig.Store.SetTargetKey(data, 3, RepositoryKey.Create(), isConfirmed: true, 0);
        });
        await rig.RunSuccessfullyAsync();
        Assert.NotEmpty(await rig.Get<RepositoryRestoreService>().BrowseAsync(version, Folder, default));
        Secrets.AssertNone([state], Names);
    }

    [Fact]
    public async Task Neither_does_a_Secondary_that_receives_from_Proxmox_and_after_a_restart_it_waits_for_the_key()
    {
        await using var proxmox = await FakeProxmox.StartAsync();
        const string access = "pve-buero", secret = "geheim-0123456789";
        proxmox.Guests.RemoveAll(guest => guest.Id != 102);
        proxmox.Disks[102] = [.. Encoding.UTF8.GetBytes(Content), .. RepositoryFixture.Random(5_000_000, 3)];
        proxmox.Access = (access, $"matbu@pbs!{access}", secret);
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, proxmox.Source, credential: FakeProxmox.Token, sourceInstance: 1, targetInstance: 2);
        Directory.CreateDirectory(rig.TargetFolder);
        var key = Encrypt(rig.Store, isConfirmed: false);
        rig.Store.Update(data => data.ProxmoxAccesses.Add(new ProxmoxAccess { Id = 1, ObjectId = 2, Name = access, TokenId = $"matbu@pbs!{access}", SecretHash = ReceiverAccess.Hash(secret) }));
        await rig.StartReceiversAsync();
        ProxmoxAccess Access() => rig.Store.Query(data => data.ProxmoxAccesses.First());
        await UntilAsync(() => Access().ReceiverMessage.Contains("aufbewahren"), () => Access().ReceiverMessage);
        Assert.Empty(FilesOf(rig.TargetFolder));

        RepositoryLogic.ConfirmKey(As(rig), 2, key.Id, isKept: true);
        await UntilAsync(() => Access() is { ReceiverFingerprint.Length: > 0, ReceiverMessage: "" }, () => Access().ReceiverMessage);
        proxmox.Receiver = () => (Access().ReceiverPort, Access().ReceiverFingerprint);
        var job = await rig.RunSuccessfullyAsync();
        await Task.Delay(300);
        Secrets.AssertNone([rig.TargetFolder, rig.SecondaryData, rig.SecondaryLog], Names, Secrets.FormsOf(key), Secrets.FormsOf("gast-102"));
        Assert.Contains(FilesOf(rig.SecondaryData), path => path.Contains("proxmox"));

        // The settings are there again after a restart, but not the key: it comes with the next message of the Primary.
        var host = rig.NewReceiverHost();
        await host.StartAsync(default);
        try
        {
            await UntilAsync(() => host.State.IsRunning, () => host.State.Error);
            var error = await Assert.ThrowsAsync<RepositoryKeyException>(() => host.OpenSessionAsync(access, new SessionRequest { Purpose = SessionPurpose.Manage }, default));
            Assert.Contains("wartet auf den Schlüssel", error.Message);
        }
        finally { await host.StopAsync(default); }
        Assert.Equal("Completed", job.State);
    }

    private static async Task UntilAsync(Func<bool> condition, Func<string> state)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); !condition(); await Task.Delay(50))
            if (DateTime.UtcNow > end) throw new TimeoutException(state());
    }

    // ---- The key ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Nothing_is_written_before_somebody_has_kept_the_key(long targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: 1, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        Encrypt(rig.Store, isConfirmed: false);
        var job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains("aufbewahren und das bestätigen", job.Error);
        Assert.Empty(FilesOf(rig.TargetFolder));
        Assert.Contains("aufbewahren", RepositoryLogic.KeyHint(As(rig), 2));

        var (text, id) = RepositoryLogic.ReadKey(As(rig, UserRole.Operator), 2);
        Assert.Throws<BizException>(() => RepositoryLogic.ConfirmKey(As(rig, UserRole.Operator), 2, id, isKept: false));
        Assert.Throws<BizException>(() => RepositoryLogic.ConfirmKey(As(rig, UserRole.Operator), 2, RepositoryKey.Create().Id, isKept: true));
        Assert.Throws<ForbiddenException>(() => RepositoryLogic.ConfirmKey(As(rig, UserRole.User), 2, id, isKept: true));
        RepositoryLogic.ConfirmKey(As(rig, UserRole.Operator), 2, id, isKept: true);
        Assert.Null(RepositoryLogic.KeyHint(As(rig), 2));
        // From now on it is for administrators only.
        Assert.Throws<ForbiddenException>(() => RepositoryLogic.ReadKey(As(rig, UserRole.Operator), 2));
        Assert.Equal((text, id), RepositoryLogic.ReadKey(As(rig), 2));
        await rig.RunSuccessfullyAsync();
    }

    /// <summary>A new server, or the key was entered wrong: MatBu asks for it, and until it is right nothing happens at the target.</summary>
    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(1, 2, false)]
    [InlineData(2, 2, false)]
    [InlineData(1, 2, true)]
    [InlineData(2, 2, true)]
    public async Task Without_the_right_key_MatBu_asks_for_it_and_goes_on_with_it(long sourceInstance, long targetInstance, bool hasAnother)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        var key = Encrypt(rig.Store);
        var version = await rig.RunSuccessfullyAsync();
        var before = Secrets.StateOf(rig.TargetFolder);

        Secrets.ForgetKeys(rig.PrimaryData);
        if (hasAnother) Encrypt(rig.Store);
        var job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains(hasAnother ? "passt nicht zum Repository" : "ist verschlüsselt", job.Error);
        Assert.Equal(before, Secrets.StateOf(rig.TargetFolder));
        Assert.Equal(RepositoryKeyState.Wanted, RepositoryLogic.Get(As(rig), 2)!.Key);

        async Task<string> RefusalOfAsync(string? text) => (await Assert.ThrowsAsync<BizException>(() => RepositoryLogic.EnterKeyAsync(As(rig), 2, text, default))).Message;
        Assert.Contains("Bitte den Wiederherstellungsschlüssel", await RefusalOfAsync(""));
        Assert.Contains("Tippfehler", await RefusalOfAsync(key.ToRecoveryText()[..^1] + (key.ToRecoveryText()[^1] == '0' ? '1' : '0')));
        Assert.Contains("gehört nicht zu dem Repository", await RefusalOfAsync(RepositoryKey.Create().ToRecoveryText()));
        Assert.Equal(before, Secrets.StateOf(rig.TargetFolder));

        await RepositoryLogic.EnterKeyAsync(As(rig), 2, key.ToRecoveryText().ToLowerInvariant().Replace("-", " "), default);
        Assert.Equal(RepositoryKeyState.Ready, RepositoryLogic.Get(As(rig), 2)!.Key);
        Assert.Contains(await rig.OnPrimary<RepositoryRestoreService>().BrowseAsync(version, Folder, default), entry => entry.Name == Name);
        await rig.RunSuccessfullyAsync();
    }

    /// <summary>Nobody has asked yet, for instance because the target was just set up on a new server: then the repository itself is asked whether the key fits.</summary>
    [Fact]
    public async Task A_key_that_nobody_has_asked_for_yet_is_compared_at_the_target()
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: 1, targetInstance: 2);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        var key = Encrypt(rig.Store);
        await rig.RunSuccessfullyAsync();
        Secrets.ForgetKeys(rig.PrimaryData);
        var error = await Assert.ThrowsAsync<BizException>(() => RepositoryLogic.EnterKeyAsync(As(rig), 2, RepositoryKey.Create().ToRecoveryText(), default));
        Assert.Contains("gehört nicht", error.Message);
        Secrets.ForgetKeys(rig.PrimaryData);
        await RepositoryLogic.EnterKeyAsync(As(rig), 2, key.ToRecoveryText(), default);
        await rig.RunSuccessfullyAsync();
    }

    /// <summary>The target was deleted and its folder entered again, without a word about encryption: the first run goes on with the key MatBu has kept, encrypted everywhere.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task A_run_takes_the_key_MatBu_has_kept_and_goes_on(long sourceInstance, long targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        var key = Encrypt(rig.Store);
        await rig.RunSuccessfullyAsync();
        rig.Store.Update(data => { data.TargetKeys.Clear(); data.Repositories.Clear(); });
        Assert.Equal((0, key.Id), rig.Store.Query(data => (data.TargetKeys.Single().ObjectId, data.TargetKeys.Single().KeyId)));
        Assert.Equal(RepositoryKeyState.None, RepositoryLogic.Get(As(rig), 2)!.Key);

        Write(rig.Source, $"{Folder}/neu {Name}", Encoding.UTF8.GetBytes(Content + " fristlos"));
        // As if the last run was long ago: what the computer with the source keeps is written anew.
        foreach (var data in new[] { rig.PrimaryData, rig.SecondaryData })
            if (Directory.Exists(Path.Combine(data, "source-state"))) Directory.Delete(Path.Combine(data, "source-state"), recursive: true);
        await rig.RunSuccessfullyAsync();
        Assert.Equal((2, key.Id), rig.Store.Query(data => (data.TargetKeys.Single().ObjectId, data.TargetKeys.Single().KeyId)));
        Assert.Equal(RepositoryKeyState.Ready, RepositoryLogic.Get(As(rig), 2)!.Key);
        var state = Path.Combine(sourceInstance == 1 ? rig.PrimaryData : rig.SecondaryData, "source-state");
        Assert.NotEmpty(FilesOf(state));
        Secrets.AssertNone([rig.TargetFolder, state], Names, Secrets.FormsOf(key));
    }

    /// <summary>A restore may be the first one to meet the repository again. What the computer keeps meanwhile is encrypted as well.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_restore_takes_the_key_MatBu_has_kept_and_goes_on(long restoreInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: 2, targetInstance: 1);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        Encrypt(rig.Store);
        var version = await rig.RunSuccessfullyAsync();
        rig.Store.Update(data => { data.TargetKeys.Clear(); data.Repositories.Clear(); });
        foreach (var data in new[] { rig.PrimaryData, rig.SecondaryData })
            if (Directory.Exists(Path.Combine(data, "source-state"))) Directory.Delete(Path.Combine(data, "source-state"), recursive: true);

        var folder = Directory.CreateDirectory(rig.TargetFolder + "-zurück").FullName;
        var job = await EndOfAsync(rig.Store, rig.OnPrimary<RepositoryRestoreService>().Start(version, new BackupObject { Id = 50, InstanceId = restoreInstance, Name = "Rücksicherung", Kind = ObjectKind.LocalFolder, Location = folder }, [], "alles", 0));
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        BackupRig.AssertSame(BackupRig.ReadFolder(rig.Source), BackupRig.ReadFolder(Path.Combine(folder, "alles")));
        var state = Path.Combine(restoreInstance == 1 ? rig.PrimaryData : rig.SecondaryData, "source-state");
        Assert.NotEmpty(FilesOf(state));
        Secrets.AssertNone([state], Names);
    }

    /// <summary>The key is missing and the old repository is gone, or only the share is not mounted. Everybody takes this target for an encrypted one, so nothing readable begins there.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    public async Task While_the_key_is_missing_nothing_is_written_there_even_if_the_repository_is_gone(long sourceInstance, long targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(rig.TargetFolder), "Früher", DateTimeOffset.UtcNow, default, RepositoryKey.Create());
        Assert.Contains("ist verschlüsselt", (await rig.RunAsync()).Error);
        rig.Store.Update(data => data.ProxmoxAccesses.Add(new ProxmoxAccess { Id = 1, ObjectId = 2, Name = "pve", TokenId = "matbu@pbs!pve", SecretHash = ReceiverAccess.Hash("geheim"), Enabled = true }));
        void RequireNoReceiver() => Assert.Empty(rig.OnPrimary<ProxmoxAccessWorker>().SettingsFor(targetInstance).Accesses);
        RequireNoReceiver();

        foreach (var entry in Directory.GetFileSystemEntries(rig.TargetFolder)) if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true); else File.Delete(entry);
        var job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains("Wiederherstellungsschlüssel eingeben oder dort neu anfangen", job.Error);
        RequireNoReceiver();
        Assert.Empty(FilesOf(rig.TargetFolder));
        Assert.True(BackupObjectLogic.Get(As(rig), 2)!.Object.IsEncrypted);

        await RepositoryLogic.ForgetAsync(As(rig), 2, default);
        Assert.Contains("aufbewahren und das bestätigen", (await rig.RunAsync()).Error);
        Assert.Empty(FilesOf(rig.TargetFolder));
        RepositoryLogic.ConfirmKey(As(rig), 2, RepositoryLogic.ReadKey(As(rig), 2).Id, isKept: true);
        Assert.Single(rig.OnPrimary<ProxmoxAccessWorker>().SettingsFor(targetInstance).Accesses);
        await rig.RunSuccessfullyAsync();
        Secrets.AssertNone([rig.TargetFolder], Names);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    public async Task Nothing_readable_goes_to_a_target_that_should_be_encrypted(long sourceInstance, long targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        await rig.RunSuccessfullyAsync();
        var before = Secrets.StateOf(rig.TargetFolder);
        Encrypt(rig.Store);
        var job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains("ohne Verschlüsselung", job.Error);
        Assert.Equal(before, Secrets.StateOf(rig.TargetFolder));
    }

    // ---- Everything that would write readable data --------------------------------------------------------------------------------

    public static TheoryData<BackupMethod> OtherMethods() => [.. Enum.GetValues<BackupMethod>().Where(method => method != BackupMethod.Deduplicated)];

    [Theory, MemberData(nameof(OtherMethods))]
    public async Task Every_other_method_is_refused_when_it_runs(BackupMethod method)
    {
        using var rig = new BackupRig(method);
        Directory.CreateDirectory(rig.Target.Location);
        Fill(rig.Source);
        Encrypt(rig.Store);
        var job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains("verschlüsselt", job.Error);
        Assert.Empty(FilesOf(rig.Target.Location));

        // The same while the key of the repository there is missing: it is an encrypted target all the same.
        rig.Store.Update(data =>
        {
            data.TargetKeys.Clear();
            data.TargetKeys.Add(new TargetKey { Id = 1, ObjectId = 2, FoundKeyId = RepositoryKey.Create().Id });
        });
        job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains("verschlüsselt", job.Error);
        Assert.Empty(FilesOf(rig.Target.Location));
    }

    /// <summary>Two objects for the same folder; the one that made the repository and had its key is deleted.</summary>
    [Fact]
    public async Task The_job_of_another_object_goes_on_when_the_one_with_the_key_is_deleted()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        Fill(rig.Source);
        var key = Encrypt(rig.Store);
        await rig.RunSuccessfullyAsync();
        var admin = new Biz(rig.Store, new AppUser { Id = 1, UserName = "wer", Role = UserRole.Admin }, rig.Get<IServiceProvider>());
        var other = BackupObjectLogic.Save(admin, null, new BackupObjectInput("Dasselbe", ObjectKind.LocalFolder, ObjectDirection.Target, rig.Target.Location, "", 1, null, null));
        rig.Store.Update(data => data.Tasks.Single().TargetId = other);
        rig.Task.TargetId = other;
        BackupObjectLogic.Delete(admin, 2);

        await rig.RunSuccessfullyAsync();
        Assert.Equal(key.Id, rig.Store.Query(data => data.TargetKeys.Single()).KeyId);
        Secrets.AssertNone([rig.Target.Location], Names);
        rig.Task.Method = BackupMethod.Full;
        rig.Store.Update(data => data.Tasks.Single().Method = BackupMethod.Full);
        var job = await rig.RunAsync();
        Assert.Contains("verschlüsselt", job.Error);
        Secrets.AssertNone([rig.Target.Location], Names);
    }

    [Fact]
    public async Task Nor_is_anything_restored_into_an_encrypted_target()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        Fill(rig.Source);
        Encrypt(rig.Store);
        var version = await rig.RunSuccessfullyAsync();
        var before = Secrets.StateOf(rig.Target.Location);
        var target = rig.Store.Query(data => data.Objects.First(item => item.Id == 2));
        Assert.Contains("verschlüsselt", Assert.ThrowsAny<Exception>(() => rig.Get<RepositoryRestoreService>().Start(version, target, [], "zurück", 0)).Message);
        rig.Store.Update(data =>
        {
            data.TargetKeys.Clear();
            data.TargetKeys.Add(new TargetKey { Id = 1, ObjectId = 2, FoundKeyId = RepositoryKey.Create().Id });
        });
        Assert.Contains("verschlüsselt", Assert.ThrowsAny<Exception>(() => rig.Get<RepositoryRestoreService>().Start(version, target, [], "zurück", 0)).Message);
        Assert.Equal(before, Secrets.StateOf(rig.Target.Location));
    }
}
