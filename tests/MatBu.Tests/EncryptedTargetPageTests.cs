using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Tests.Platform;
using MatBu.Tests.Repository;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests;

/// <summary>"Sicherungen verschlüsseln" as a person meets it: when it can be chosen, what it refuses, and how the recovery key is handed out.</summary>
public sealed class EncryptedTargetPageTests(EncryptedTargetPageTests.Site site) : IClassFixture<EncryptedTargetPageTests.Site>, IDisposable
{
    /// <summary>Signs in once: MatBu slows down whoever does it too often.</summary>
    public sealed class Site : MatBuFactory
    {
        private Task<HttpClient>? _admin;
        public Task<HttpClient> Admin => _admin ??= AdminAsync();
    }

    private readonly string _root = Directory.CreateTempSubdirectory("matbu-crypt-page-").FullName;
    private PersistentStore Store => site.Services.GetRequiredService<PersistentStore>();
    private Biz As(UserRole role) => new(Store, new AppUser { Id = 1, UserName = "wer", Role = role }, site.Services);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private BackupObjectInput Folder(string name, bool? isEncrypted, ObjectDirection direction = ObjectDirection.Target, long instance = 1, ObjectKind kind = ObjectKind.LocalFolder) =>
        new(name, kind, direction, kind == ObjectKind.LocalFolder ? Path.Combine(_root, name) : "volume", "", instance, null, null, isEncrypted);

    private long Save(BackupObjectInput input, long? id = null) => BackupObjectLogic.Save(As(UserRole.Operator), id, input);
    private BizException Refusal(BackupObjectInput input, long? id = null) => Assert.Throws<BizException>(() => Save(input, id));
    private TargetKey? KeyOf(long id) => Store.Query(data => data.TargetKeys.FirstOrDefault(item => item.ObjectId == id));
    private BackupObject Object(long id) => Store.Query(data => data.Objects.First(item => item.Id == id));
    private RepositoryKeyState StateOf(long id) => RepositoryLogic.Get(As(UserRole.Operator), id)!.Key;
    private void HasRepository(long id) => site.Update(data => data.Repositories.Add(new RepositoryRecord { Id = Store.NextId(data.Repositories.Select(item => item.Id)), ObjectId = id, RepositoryId = "abc" }));

    private long SaveJob(long target, BackupMethod method)
    {
        var source = Save(Folder($"Quelle für {target} {method}", null, ObjectDirection.Source));
        return BackupTaskLogic.Save(As(UserRole.Operator), null, new BackupTask { Name = $"Job {target} {method}", SourceId = source, TargetId = target, Method = method, Schedule = "Daily 03:30", Retention = "30 Tage", KeepAtLeast = 3, Enabled = true }).Id;
    }

    /// <summary>A run to this target, as its list shows it: with <paramref name="state"/> "Completed" there is a readable version.</summary>
    private void HasRun(long target, string state, BackupMethod method = BackupMethod.Full) => site.Update(data =>
    {
        var place = data.Objects.First(item => item.Id == target);
        data.TransferJobs.Add(new TransferJob { Id = Store.NextId(data.TransferJobs.Select(item => item.Id)), TaskId = 5000 + target, TargetObjectId = target, TargetInstanceId = place.InstanceId, TargetLocation = place.Location, TargetObjectKind = place.Kind.ToString(), Method = method, State = state, ResolvedDestination = "x" });
    });

    [Fact]
    public void The_option_can_change_until_something_lies_there()
    {
        var id = Save(Folder("a", isEncrypted: true));
        var first = KeyOf(id)!;
        Assert.True(first is { HasKey: true, ConfirmedDate: null });
        Assert.DoesNotContain(Store.UnprotectTargetKey(first)!.ToRecoveryText(), first.ProtectedKey);
        // Saved again, by the page or by somebody who does not know the option: the key stays.
        Save(Folder("a", isEncrypted: true), id);
        Save(Folder("a", isEncrypted: null), id);
        Assert.Equal(first.KeyId, KeyOf(id)!.KeyId);
        Assert.True(BackupObjectLogic.Get(As(UserRole.Operator), id) is { CanChangeEncryption: true, Object.IsEncrypted: true });
        Save(Folder("a", isEncrypted: false), id);
        Assert.Null(KeyOf(id));
        Save(Folder("a", isEncrypted: true), id);
        Assert.NotEqual(first.KeyId, KeyOf(id)!.KeyId);

        site.Update(data => data.Repositories.Add(new RepositoryRecord { Id = Store.NextId(data.Repositories.Select(item => item.Id)), ObjectId = id, RepositoryId = "abc" }));
        Assert.Contains("das bleibt so", Refusal(Folder("a", isEncrypted: false), id).Message);
        Assert.Equal("Input.IsEncrypted", Refusal(Folder("a", isEncrypted: true, ObjectDirection.Source), id).Field);
        Assert.False(BackupObjectLogic.Get(As(UserRole.Operator), id)!.CanChangeEncryption);
        // A second object for the same folder is no way around it: it goes on with the same key, whatever was ticked there.
        foreach (var wish in new bool?[] { true, false, null })
        {
            var second = Save(Folder("a", wish) with { Name = $"b {wish}" });
            Assert.Null(KeyOf(second));
            Assert.Equal(KeyOf(id)!.KeyId, RepositoryRules.FindKey(Store.Read(), Object(second))!.KeyId);
            Assert.True(BackupObjectLogic.Get(As(UserRole.Operator), second) is { CanChangeEncryption: false, Object.IsEncrypted: true });
            BackupObjectLogic.Delete(As(UserRole.Operator), second);
        }

        site.Update(data => data.Repositories.RemoveAll(item => item.ObjectId == id));
        BackupObjectLogic.Delete(As(UserRole.Operator), id);
        Assert.Null(KeyOf(id));
    }

    /// <summary>The key belongs to the place. It must not go with the object that happens to hold it while another one still backs up there.</summary>
    [Theory]
    [InlineData("gelöscht")]
    [InlineData("verschoben")]
    [InlineData("Quelle")]
    public void The_key_stays_while_another_target_names_the_same_folder(string how)
    {
        var folder = Folder("geteilt " + how, isEncrypted: true);
        var one = Save(folder);
        var key = KeyOf(one)!;
        RepositoryLogic.ConfirmKey(As(UserRole.Operator), one, key.KeyId, isKept: true);
        var two = Save(folder with { Name = "zweites " + how, IsEncrypted = null });
        SaveJob(two, BackupMethod.Deduplicated);
        HasRepository(one);
        Assert.Equal(RepositoryKeyState.Ready, StateOf(two));

        if (how == "gelöscht") BackupObjectLogic.Delete(As(UserRole.Operator), one);
        else Save((how == "Quelle" ? folder with { Direction = ObjectDirection.Source } : Folder("woanders", null) with { Name = folder.Name }) with { IsEncrypted = null }, one);

        Assert.Equal((RepositoryKeyState.Ready, key.KeyId), (StateOf(two), RepositoryRules.FindKey(Store.Read(), Object(two))!.KeyId));
        Assert.Equal((RepositoryLogic.ReadKey(As(UserRole.Admin), two).Id, true), (key.KeyId, BackupObjectLogic.List(As(UserRole.Operator)).First(row => row.Object.Id == two).Object.IsEncrypted));
        // That something lies there stays known as well.
        Assert.False(BackupObjectLogic.Get(As(UserRole.Operator), two)!.CanChangeEncryption);
        Assert.Contains("das bleibt so", Refusal(folder with { Name = "zweites " + how, IsEncrypted = false }, two).Message);
        Assert.Contains("nur die Methode", Assert.Throws<BizException>(() => SaveJob(two, BackupMethod.Full)).Message);
        // The one that has moved keeps its key; one that is a source now has none.
        Assert.Equal(how == "verschoben" ? key.KeyId : null, KeyOf(one)?.KeyId);
    }

    [Fact]
    public void An_encrypted_target_does_not_move_to_where_readable_data_lies_or_goes()
    {
        var moving = Save(Folder("umzug", isEncrypted: true));
        BizException MoveTo(long target) => Refusal(Folder(Object(target).Name, null) with { Name = "umzug" }, moving);

        // Readable versions, made with an object that is still there or with one that is gone.
        var used = Save(Folder("lesbar", null));
        HasRun(used, "Completed");
        Assert.Contains("Hier liegen schon Sicherungen", MoveTo(used).Message);
        BackupObjectLogic.Delete(As(UserRole.Operator), used);
        Assert.Contains("Hier liegen schon Sicherungen", Refusal(Folder("lesbar", null) with { Name = "umzug" }, moving).Message);
        // A readable repository.
        var repository = Save(Folder("lesbares Repository", null));
        HasRepository(repository);
        Assert.Contains("Hier liegen schon Sicherungen", MoveTo(repository).Message);
        // A job that will write readable archives.
        var full = Save(Folder("lesbarer Job", null));
        SaveJob(full, BackupMethod.Full);
        Assert.Contains("nur die Methode", MoveTo(full).Message);
        // Macs.
        var macs = Save(Folder("Macs", null));
        site.Update(data => data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 910, ObjectId = macs, Name = "mac-umzug" }));
        Assert.Contains("Time Machine", MoveTo(macs).Message);
        site.Update(data => data.TimeMachineAccesses.RemoveAll(item => item.Id == 910));
        // Another encrypted one.
        var other = Save(Folder("anderer Schlüssel", isEncrypted: true));
        var error = MoveTo(other);
        Assert.Equal(("Input.Location", true), (error.Field, error.Message.Contains("anderen Schlüssel")));

        // Nothing of it has changed the object or its key, and an empty folder is fine.
        Assert.Equal(Path.Combine(_root, "umzug"), Object(moving).Location);
        var key = KeyOf(moving)!.KeyId;
        Save(Folder("leer", null) with { Name = "umzug" }, moving);
        Assert.Equal(key, KeyOf(moving)!.KeyId);
    }

    [Fact]
    public void A_target_with_readable_backups_does_not_move_to_an_encrypted_one()
    {
        var encrypted = Save(Folder("verschlüsselt", isEncrypted: true));
        var plain = Save(Folder("noch lesbar", null));
        var job = SaveJob(plain, BackupMethod.Full);
        var there = Folder("verschlüsselt", null) with { Name = "noch lesbar" };
        Assert.Contains("nur die Methode", Refusal(there, plain).Message);
        site.Update(data => data.Tasks.RemoveAll(item => item.Id == job));
        site.Update(data => data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 911, ObjectId = plain, Name = "mac-lesbar" }));
        Assert.Contains("Time Machine", Refusal(there, plain).Message);
        site.Update(data => data.TimeMachineAccesses.RemoveAll(item => item.Id == 911));
        Save(there, plain);
        Assert.Equal((null, KeyOf(encrypted)!.KeyId), (KeyOf(plain), RepositoryRules.FindKey(Store.Read(), Object(plain))!.KeyId));
    }

    /// <summary>What a run began with has to be true until it ends: what it has written so far belongs to nobody yet.</summary>
    [Fact]
    public void Nobody_chooses_while_a_backup_goes_there()
    {
        var plain = Save(Folder("läuft lesbar", null));
        HasRun(plain, "Running", BackupMethod.Deduplicated);
        Assert.False(BackupObjectLogic.Get(As(UserRole.Operator), plain)!.CanChangeEncryption);
        Assert.Contains("läuft gerade", Refusal(Folder("läuft lesbar", isEncrypted: true), plain).Message);
        // Nor through another object for the same folder.
        Assert.Contains("läuft gerade", Refusal(Folder("läuft lesbar", isEncrypted: true) with { Name = "daneben" }).Message);

        var encrypted = Save(Folder("läuft verschlüsselt", isEncrypted: true));
        var key = KeyOf(encrypted)!.KeyId;
        // Before the key is confirmed nothing is written, so a run that waits for that is no obstacle.
        HasRun(encrypted, "Running", BackupMethod.Deduplicated);
        Assert.True(BackupObjectLogic.Get(As(UserRole.Operator), encrypted)!.CanChangeEncryption);
        RepositoryLogic.ConfirmKey(As(UserRole.Operator), encrypted, key, isKept: true);
        Assert.Contains("läuft gerade", Refusal(Folder("läuft verschlüsselt", isEncrypted: false), encrypted).Message);
        Assert.Equal(key, KeyOf(encrypted)!.KeyId);

        site.Update(data => data.TransferJobs.RemoveAll(item => item.TargetObjectId == plain || item.TargetObjectId == encrypted));
        Save(Folder("läuft lesbar", isEncrypted: true), plain);
        Save(Folder("läuft verschlüsselt", isEncrypted: false), encrypted);
        Assert.Equal((true, null), (KeyOf(plain) is not null, KeyOf(encrypted)));
    }

    /// <summary>MatBu was set up again and asks for the key: the folder is an encrypted one all the same.</summary>
    [Fact]
    public void Nothing_readable_goes_to_a_target_whose_key_is_still_missing()
    {
        var target = Save(Folder("Schlüssel fehlt", null));
        site.Update(data => data.TargetKeys.Add(new TargetKey { Id = Store.NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = target, FoundKeyId = RepositoryKey.Create().Id }));
        Assert.True(RepositoryRules.IsEncrypted(Store.Read(), Object(target)));
        Assert.True(BackupObjectLogic.Get(As(UserRole.Operator), target) is { CanChangeEncryption: false, Object.IsEncrypted: true });
        Assert.Contains("nur die Methode", Assert.Throws<BizException>(() => SaveJob(target, BackupMethod.Full)).Message);
        Assert.Contains("Time Machine", Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(As(UserRole.Operator), target, null, new TimeMachineAccessInput("mac", true, 0))).Message);
        SaveJob(target, BackupMethod.Deduplicated);
        site.Update(data => data.TargetKeys.RemoveAll(item => item.ObjectId == target));
    }

    /// <summary>A new server: the person ticks the box again for the folder that already holds an encrypted repository.</summary>
    [Fact]
    public async Task Ticking_the_box_for_a_folder_with_a_repository_asks_for_its_key_and_shows_no_new_one()
    {
        var key = RepositoryKey.Create();
        var folder = Directory.CreateDirectory(Path.Combine(_root, "von früher")).FullName;
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(folder), "Früher", DateTimeOffset.UtcNow, default, key);
        var browser = await site.Admin;
        async Task<HttpResponseMessage> SaveAsync(string name, string location) => await PostAsync(browser, "/Objects/Edit", await ReadAsync(browser, "/Objects/Edit"),
            ("Input.Name", name), ("Input.Kind", "LocalFolder"), ("Input.Direction", "Target"), ("Input.Location", location), ("Input.InstanceId", "1"), ("Input.IsEncrypted", "true"));
        await SaveAsync("Von früher", folder);
        var id = Store.Read().Objects.First(item => item.Name == "Von früher").Id;
        Assert.Equal((RepositoryKeyState.Wanted, key.Id), (StateOf(id), KeyOf(id)!.FoundKeyId));
        var page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.Contains("dieses MatBu hat seinen Schlüssel nicht", page);
        Assert.DoesNotContain("Ich habe den Schlüssel aufbewahrt", page);
        await RepositoryLogic.EnterKeyAsync(As(UserRole.Operator), id, key.ToRecoveryText(), default);
        Assert.Equal(RepositoryKeyState.Ready, StateOf(id));

        // A readable one is found just as well.
        var plain = Directory.CreateDirectory(Path.Combine(_root, "lesbar von früher")).FullName;
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(plain), "Früher", DateTimeOffset.UtcNow, default);
        var saved = await SaveAsync("Lesbar von früher", plain);
        id = Store.Read().Objects.First(item => item.Name == "Lesbar von früher").Id;
        Assert.Contains($"/Objects/Edit?id={id}", saved.Headers.Location!.OriginalString);
        Assert.Contains("ohne Verschlüsselung", await ReadAsync(browser, $"/Objects/Edit?id={id}"));
        Save(Folder("lesbar von früher", isEncrypted: false) with { Name = "Lesbar von früher" }, id);
        Assert.Null(KeyOf(id));
    }

    /// <summary>Whoever does not look at the page takes the repository over straight away: the new key that nobody has kept yet is no obstacle, the old one is asked for.</summary>
    [Fact]
    public async Task Taking_over_an_encrypted_repository_asks_for_its_key_even_when_a_new_one_was_made()
    {
        var key = RepositoryKey.Create();
        var id = Save(Folder("übernehmen", isEncrypted: true));
        Directory.CreateDirectory(Object(id).Location);
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(Object(id).Location), "Früher", DateTimeOffset.UtcNow, default, key);
        var access = site.Services.GetRequiredService<RepositoryAccess>();
        Assert.Equal(key.Id, (await Assert.ThrowsAsync<RepositoryKeyException>(() => access.TakeOverAsync(Object(id), default))).KeyId);
        Assert.Equal((RepositoryKeyState.Wanted, key.Id), (StateOf(id), KeyOf(id)!.FoundKeyId));
        await RepositoryLogic.EnterKeyAsync(As(UserRole.Operator), id, key.ToRecoveryText(), default);
        await access.TakeOverAsync(Object(id), default);
        Assert.Equal(RepositoryKeyState.Ready, StateOf(id));
    }

    // ---- MatBu forgets no confirmed key ---------------------------------------------------------------------------------------------

    private RepositoryAccess Access => site.Services.GetRequiredService<RepositoryAccess>();
    private TargetKey[] Kept(RepositoryKey key) => Store.Query(data => data.TargetKeys.Where(item => item.ObjectId == 0 && item.KeyId == key.Id).ToArray());

    /// <summary>A repository MatBu knows nothing of.</summary>
    private async Task<string> MakeRepositoryAsync(string name, RepositoryKey? key)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(folder), "Früher", DateTimeOffset.UtcNow, default, key);
        return folder;
    }

    /// <summary>With a version in it, and as a new server finds it: it still belongs to the old one.</summary>
    private async Task MakeRepositoryOfAnotherMatBuAsync(string name, RepositoryKey key)
    {
        var target = new RepositoryTarget { Kind = ObjectKind.LocalFolder, Location = Directory.CreateDirectory(Path.Combine(_root, name)).FullName, Name = "Früher", Encrypted = true, Key = key.ToRecoveryText() };
        await using var host = new RepositoryHost(Path.Combine(_root, "alter Server " + name), "Alt", place => new LocalRepositoryStorage(place.Location), NullLoggerFactory.Instance);
        await using var session = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "r1" }, default);
        await RepositoryFixture.SaveAsync(session, new Dictionary<string, byte[]> { ["a.txt"] = "Hallo"u8.ToArray() }, "task/a", "r1");
    }

    private async Task LookAsync(long id)
    {
        await using var session = await Access.OpenAsync(Object(id), new SessionRequest { Purpose = SessionPurpose.Manage }, default);
    }

    private (long Id, RepositoryKey Key) SaveConfirmed(string name)
    {
        var id = Save(Folder(name, isEncrypted: true));
        var key = Store.UnprotectTargetKey(KeyOf(id)!)!;
        RepositoryLogic.ConfirmKey(As(UserRole.Operator), id, key.Id, isKept: true);
        return (id, key);
    }

    /// <summary>Whatever happens to the target, its folder can be entered again, with or without the tick, and nobody is asked for the key.</summary>
    [Theory]
    [InlineData("gelöscht", true)]
    [InlineData("gelöscht", null)]
    [InlineData("abgewählt", null)]
    [InlineData("Quelle", null)]
    [InlineData("anderer Schlüssel", true)]
    [InlineData("anderer Schlüssel", null)]
    public async Task A_confirmed_key_stays_whatever_becomes_of_its_target_and_is_taken_again(string how, bool? wish)
    {
        var name = $"behalten {how} {(wish is null ? "ohne" : "mit")} Haken";
        var (id, key) = SaveConfirmed(name);
        await MakeRepositoryAsync(name, key);
        switch (how)
        {
            case "gelöscht": BackupObjectLogic.Delete(As(UserRole.Operator), id); break;
            case "abgewählt": Save(Folder(name, isEncrypted: false), id); break;
            case "Quelle": Save(Folder(name, null, ObjectDirection.Source), id); break;
            default:
                // The object moves to a folder that holds the repository of another server.
                var other = RepositoryKey.Create();
                Save(Folder("fremd " + name, null), id);
                await MakeRepositoryAsync("fremd " + name, other);
                Assert.Equal(other.Id, (await Assert.ThrowsAsync<RepositoryKeyException>(() => LookAsync(id))).KeyId);
                await RepositoryLogic.EnterKeyAsync(As(UserRole.Operator), id, other.ToRecoveryText(), default);
                Assert.Equal((RepositoryKeyState.Ready, other.Id), (StateOf(id), KeyOf(id)!.KeyId));
                break;
        }
        Assert.Equal(key, Store.UnprotectTargetKey(Assert.Single(Kept(key)))!);
        Assert.DoesNotContain(RepositoryLogic.KeyHints(As(UserRole.Operator)), item => item.Id == 0);

        var (again, problem) = await BackupObjectLogic.SaveAsync(As(UserRole.Operator), null, Folder(name, wish) with { Name = "wieder " + name }, default);
        Assert.Null(problem);
        if (wish == true) Assert.Null(RepositoryLogic.KeyHint(As(UserRole.Operator), again));
        await LookAsync(again);
        Assert.Equal((RepositoryKeyState.Ready, key.Id, true), (StateOf(again), KeyOf(again)!.KeyId, KeyOf(again)!.ConfirmedDate is not null));
        Assert.Empty(Kept(key));
    }

    [Fact]
    public async Task Whoever_types_in_a_wrong_key_does_not_replace_the_right_one_MatBu_has()
    {
        var (id, key) = SaveConfirmed("vertippt");
        await MakeRepositoryAsync("vertippt", key);
        BackupObjectLogic.Delete(As(UserRole.Operator), id);
        id = Save(Folder("vertippt", null));
        await RepositoryLogic.EnterKeyAsync(As(UserRole.Operator), id, RepositoryKey.Create().ToRecoveryText(), default);
        Assert.Equal((RepositoryKeyState.Ready, key.Id), (StateOf(id), KeyOf(id)!.KeyId));
    }

    /// <summary>The same repository at two places, one of them a copy: the key is asked for only once.</summary>
    [Fact]
    public async Task A_key_that_was_entered_serves_every_target_that_waits_for_it()
    {
        var key = RepositoryKey.Create();
        var ids = new List<long>();
        foreach (var name in new[] { "Original", "Kopie" })
        {
            await MakeRepositoryAsync(name, key);
            ids.Add(Save(Folder(name, null)));
            await Assert.ThrowsAsync<RepositoryKeyException>(() => LookAsync(ids[^1]));
            Assert.Equal(RepositoryKeyState.Wanted, StateOf(ids[^1]));
        }
        await RepositoryLogic.EnterKeyAsync(As(UserRole.Operator), ids[0], key.ToRecoveryText(), default);
        Assert.Equal((RepositoryKeyState.Ready, RepositoryKeyState.Ready), (StateOf(ids[0]), StateOf(ids[1])));
        // One of them still has it when the other one goes; only with the second one it is kept for itself.
        BackupObjectLogic.Delete(As(UserRole.Operator), ids[0]);
        Assert.Empty(Kept(key));
        BackupObjectLogic.Delete(As(UserRole.Operator), ids[1]);
        Assert.Single(Kept(key));
    }

    /// <summary>A database from before the confirmation: one target has the key and waits for the tick, a copy of its repository asks for the key.</summary>
    [Fact]
    public async Task A_key_that_is_confirmed_serves_every_target_that_waits_for_it_too()
    {
        var id = Save(Folder("noch nicht bestätigt", isEncrypted: true));
        var key = Store.UnprotectTargetKey(KeyOf(id)!)!;
        await MakeRepositoryAsync("Kopie davon", key);
        var copy = Save(Folder("Kopie davon", null));
        await Assert.ThrowsAsync<RepositoryKeyException>(() => LookAsync(copy));
        RepositoryLogic.ConfirmKey(As(UserRole.Operator), id, key.Id, isKept: true);
        Assert.Equal((RepositoryKeyState.Ready, RepositoryKeyState.Ready), (StateOf(id), StateOf(copy)));
    }

    /// <summary>The page was opened while the first run was on its way there, so the browser does not send the box. The run ends without having written anything, and then the person saves.</summary>
    [Theory]
    [InlineData("Umzug")]
    [InlineData("")]
    public async Task A_box_that_was_locked_when_the_page_was_opened_says_nothing(string newName)
    {
        var (id, key) = SaveConfirmed("gesperrtes Kästchen" + newName);
        var other = Path.Combine(_root, "neuer Ordner" + newName);
        site.Update(data => data.TransferJobs.Add(new TransferJob { Id = 9000 + id, TargetObjectId = id, TargetInstanceId = 1, Method = BackupMethod.Deduplicated, State = "Running", UpdateDate = DateTimeOffset.UtcNow }));
        var browser = await site.Admin;
        var page = await ReadAsync(browser, $"/Objects/Edit?id={id}");
        Assert.Contains("name=\"IsEncryptionLocked\"", page);
        // A box, even a disabled one, could be ticked: MatUi switches the inputs of what it shows on again.
        Assert.DoesNotContain("name=\"Input.IsEncrypted\"", page);
        Assert.Matches("mat-pill--ok\">\\s*Verschlüsselt", page);
        site.Update(data => data.TransferJobs.RemoveAll(item => item.Id == 9000 + id));
        Assert.DoesNotContain("name=\"IsEncryptionLocked\"", await ReadAsync(browser, $"/Objects/Edit?id={id}"));

        var answer = await PostAsync(browser, $"/Objects/Edit?id={id}", page, ("Input.Name", newName), ("Input.Kind", "LocalFolder"), ("Input.Direction", "Target"),
            ("Input.Location", other), ("Input.InstanceId", "1"), ("Input.IsEncrypted", "false"), ("IsEncryptionLocked", "true"));
        Assert.Equal((RepositoryKeyState.Ready, key.Id), (StateOf(id), KeyOf(id)!.KeyId));
        if (newName.Length > 0) Assert.Equal(other, Object(id).Location);
        // Without a name it is not saved. The page that comes back is not locked any more, so its box has to show how things are.
        else Assert.Matches("checked=\"checked\"[^>]*name=\"Input.IsEncrypted\"|name=\"Input.IsEncrypted\"[^>]*checked=\"checked\"", WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync()));
    }

    /// <summary>The target was deleted in MatBu, its folder emptied and entered again: MatBu misses the repository that lay there, and the person says that this is right.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_target_that_was_deleted_emptied_and_entered_again_can_start_over(bool isEncrypted)
    {
        var name = "geleert" + isEncrypted;
        long Enter()
        {
            var id = Save(Folder(name, isEncrypted));
            if (isEncrypted) RepositoryLogic.ConfirmKey(As(UserRole.Operator), id, KeyOf(id)!.KeyId, isKept: true);
            return id;
        }
        var id = Enter();
        var folder = Directory.CreateDirectory(Object(id).Location).FullName;
        await (await Access.OpenOrCreateAsync(Object(id), default)).DisposeAsync();
        var place = Access.Describe(Object(id), isForWriting: true);
        BackupObjectLogic.Delete(As(UserRole.Operator), id);
        Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        // As after a restart: other credentials close what is still open.
        await Assert.ThrowsAsync<RepositoryNotFoundException>(() => site.Services.GetRequiredService<RepositoryHost>().OpenAsync(place with { Username = "anders" }, RepositoryOpenMode.Existing, default));

        id = Enter();
        var browser = await site.Admin;
        Assert.DoesNotContain("absichtlich gelöscht?", await ReadAsync(browser, $"/Objects/Repository?id={id}"));
        Assert.Contains("neu anfangen", (await Assert.ThrowsAsync<RepositoryNotFoundException>(() => Access.OpenOrCreateAsync(Object(id), default))).Message);
        site.Update(data => data.TransferJobs.Add(new TransferJob { Id = 9000 + id, TargetObjectId = id, TargetInstanceId = 1, Method = BackupMethod.Deduplicated, State = TransferJobLogic.Failed, UpdateDate = DateTimeOffset.UtcNow }));
        var page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.Contains("absichtlich gelöscht?", page);
        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=Forget", page);
        await (await Access.OpenOrCreateAsync(Object(id), default)).DisposeAsync();
        Assert.Equal(isEncrypted ? RepositoryKeyState.Ready : RepositoryKeyState.None, StateOf(id));
        Assert.DoesNotContain("absichtlich gelöscht?", await ReadAsync(browser, $"/Objects/Repository?id={id}"));
    }

    /// <summary>A server that was set up again: years of backups lie there, although no run of this MatBu has written anything yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task After_a_key_was_entered_the_target_stays_encrypted(bool wasAskedFor)
    {
        var key = RepositoryKey.Create();
        var name = $"eingegeben {wasAskedFor}";
        await MakeRepositoryOfAnotherMatBuAsync(name, key);
        var id = Save(Folder(name, null));
        if (wasAskedFor) await Assert.ThrowsAsync<RepositoryKeyException>(() => LookAsync(id));
        await RepositoryLogic.EnterKeyAsync(As(UserRole.Operator), id, key.ToRecoveryText(), default);
        RequireSettled(id);
    }

    /// <summary>A database of last week has the key, but knows of no backup yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_first_contact_shows_that_a_repository_lies_there(bool isOfAnotherMatBu)
    {
        var name = $"ältere Datenbank {isOfAnotherMatBu}";
        var (id, key) = SaveConfirmed(name);
        if (isOfAnotherMatBu) await MakeRepositoryOfAnotherMatBuAsync(name, key);
        else await MakeRepositoryAsync(name, key);
        Assert.True(BackupObjectLogic.Get(As(UserRole.Operator), id)!.CanChangeEncryption);
        if (isOfAnotherMatBu) await Assert.ThrowsAsync<RepositoryOwnershipException>(() => LookAsync(id));
        else await LookAsync(id);
        RequireSettled(id);
    }

    /// <summary>The keys of two targets do not get in each other's way, and one that nobody has kept was never used.</summary>
    [Fact]
    public void Every_confirmed_key_is_kept_once_and_no_other_one()
    {
        var (one, first) = SaveConfirmed("Schlüsselbund 1");
        var (two, second) = SaveConfirmed("Schlüsselbund 2");
        var three = Save(Folder("Schlüsselbund 3", isEncrypted: true));
        var unconfirmed = Store.UnprotectTargetKey(KeyOf(three)!)!;
        // Moved while another target stays: both have the same key.
        var beside = Save(Folder("Schlüsselbund 1", null) with { Name = "daneben" });
        Save(Folder("Schlüsselbund 1 neu", null), one);
        Assert.Equal((first.Id, first.Id), (KeyOf(one)?.KeyId, KeyOf(beside)?.KeyId));
        foreach (var id in new[] { one, two, three }) BackupObjectLogic.Delete(As(UserRole.Operator), id);
        Assert.Equal((0, 1, 0), (Kept(first).Length, Kept(second).Length, Kept(unconfirmed).Length));
        site.Update(data => data.TargetKeys.Clear());
        Assert.Equal((1, 1, 0), (Kept(first).Length, Kept(second).Length, Kept(unconfirmed).Length));
    }

    private void RequireSettled(long id)
    {
        Assert.False(BackupObjectLogic.Get(As(UserRole.Operator), id)!.CanChangeEncryption);
        var input = new BackupObjectInput(Object(id).Name, ObjectKind.LocalFolder, ObjectDirection.Target, Object(id).Location, "", 1, null, null, IsEncrypted: false);
        Assert.Contains("das bleibt so", Refusal(input, id).Message);
        Assert.Contains("nur die Methode", Assert.Throws<BizException>(() => SaveJob(id, BackupMethod.Full)).Message);
        Assert.Equal(RepositoryKeyState.Ready, StateOf(id));
    }

    /// <summary>The key is lost, so the person has deleted the old backups and wants to begin again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Without_the_key_a_person_can_start_over_and_the_target_gets_a_new_one(bool? wish)
    {
        var name = $"neu anfangen {(wish is null ? "ohne" : "mit")} Haken";
        var folder = await MakeRepositoryAsync(name, RepositoryKey.Create());
        var (id, _) = await BackupObjectLogic.SaveAsync(As(UserRole.Operator), null, Folder(name, wish), default);
        if (wish is null) await Assert.ThrowsAsync<RepositoryKeyException>(() => LookAsync(id));
        Assert.Equal(RepositoryKeyState.Wanted, StateOf(id));
        var browser = await site.Admin;
        var page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.Contains("Der Ordner wurde absichtlich gelöscht?", page);
        // It is still there: nothing begins beside it.
        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=Forget", page);
        Assert.Equal(RepositoryKeyState.Wanted, StateOf(id));

        Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=Forget", page);
        page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.Contains("Ich habe den Schlüssel aufbewahrt", page);
        Assert.Contains("aufbewahren und das bestätigen", page);
        Assert.DoesNotContain("Der Ordner wurde absichtlich gelöscht?", page);
        Assert.Contains("aufbewahren", Assert.Throws<RepositoryException>(() => Access.Describe(Object(id), isForWriting: true)).Message);
        Assert.True(KeyOf(id) is { HasKey: true, ConfirmedDate: null, IsKeyMissing: false });
        Save(Folder(name, isEncrypted: false), id);
        Assert.Null(KeyOf(id));
    }

    /// <summary>The database was moved without the keys it was written with, and the recovery key is lost as well.</summary>
    [Fact]
    public async Task A_target_whose_key_nobody_can_read_any_more_can_start_over_too()
    {
        var (id, key) = SaveConfirmed("unlesbar");
        Directory.CreateDirectory(Object(id).Location);
        site.Update(data => data.TargetKeys.First(item => item.ObjectId == id).ProtectedKey = "unlesbar");
        Assert.Contains("neu anfangen", Assert.Throws<RepositoryKeyException>(() => Access.Describe(Object(id), isForWriting: true)).Message);
        await RepositoryLogic.ForgetAsync(As(UserRole.Operator), id, default);
        Assert.Equal((RepositoryKeyState.Unconfirmed, false), (StateOf(id), KeyOf(id)!.KeyId == key.Id));
        Assert.Single(Kept(key));
    }

    /// <summary>A source shows an empty box, because it holds no repository. That says nothing about the target beside it.</summary>
    [Fact]
    public void A_source_that_becomes_a_target_leaves_the_encryption_of_another_one_alone()
    {
        var source = Save(Folder("beides", null, ObjectDirection.Source) with { Name = "war Quelle" });
        var (target, key) = SaveConfirmed("beides");
        var detail = BackupObjectLogic.Get(As(UserRole.Operator), source)!;
        Assert.False(detail.Object.IsEncrypted);
        Save(Folder("beides", detail.Object.IsEncrypted, ObjectDirection.Both) with { Name = "war Quelle" }, source);
        Assert.Equal((key.Id, key.Id), (KeyOf(target)?.KeyId, RepositoryRules.FindKey(Store.Read(), Object(source))?.KeyId));
        Assert.Contains("nur die Methode", Assert.Throws<BizException>(() => SaveJob(target, BackupMethod.Full)).Message);

        // Nor does it take the key along when it becomes a target somewhere else.
        var elsewhere = Save(Folder("beides", null, ObjectDirection.Source) with { Name = "zweite Quelle" });
        Save(Folder("ganz woanders", null), elsewhere);
        Assert.Null(KeyOf(elsewhere));
    }

    /// <summary>Between "Speichern" and the first block nothing shows that a repository is being made there.</summary>
    [Fact]
    public async Task From_the_moment_a_repository_is_opened_for_writing_nobody_chooses_any_more()
    {
        var id = Save(Folder("erste Sicherung", null));
        Directory.CreateDirectory(Object(id).Location);
        await using (await site.Services.GetRequiredService<RepositoryAccess>().OpenOrCreateAsync(Object(id), default))
            Assert.Contains("Hier liegen schon Sicherungen", Refusal(Folder("erste Sicherung", isEncrypted: true), id).Message);
        Assert.Null(KeyOf(id));
    }

    [Fact]
    public void Only_a_target_that_can_hold_a_repository_gets_a_key()
    {
        Assert.Null(KeyOf(Save(Folder("quelle", isEncrypted: true, ObjectDirection.Source))));
        Assert.Null(KeyOf(Save(Folder("volume", isEncrypted: true, kind: ObjectKind.DockerVolume))));
        Assert.Null(KeyOf(Save(Folder("ohne", isEncrypted: null))));
    }

    [Fact]
    public void What_writes_readable_data_there_and_encryption_exclude_each_other()
    {
        var source = Save(Folder("s", null, ObjectDirection.Source));
        var target = Save(Folder("t", isEncrypted: true));
        BackupTask Job(BackupMethod method) => new() { Name = "Job " + method, SourceId = source, TargetId = target, Method = method, Schedule = "Daily 03:30", Retention = "30 Tage", KeepAtLeast = 3, Enabled = true };
        foreach (var method in Enum.GetValues<BackupMethod>().Where(method => method != BackupMethod.Deduplicated))
            Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(UserRole.Operator), null, Job(method)));
        Assert.Contains("nur die Methode", Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(UserRole.Operator), null, Job(BackupMethod.Full))).Message);
        var job = BackupTaskLogic.Save(As(UserRole.Operator), null, Job(BackupMethod.Deduplicated));
        Assert.Contains("Time Machine", Assert.Throws<BizException>(() => TimeMachineLogic.SaveAccess(As(UserRole.Operator), target, null, new TimeMachineAccessInput("mac", true, 0))).Message);

        // And the other way round.
        site.Update(data => data.TargetKeys.RemoveAll(item => item.ObjectId == target));
        site.Update(data => data.Tasks.First(item => item.Id == job.Id).Method = BackupMethod.Full);
        Assert.Contains($"„{job.Name}“", Refusal(Folder("t", isEncrypted: true), target).Message);
        site.Update(data => data.Tasks.RemoveAll(item => item.Id == job.Id));
        site.Update(data => data.TimeMachineAccesses.Add(new TimeMachineAccess { Id = 900, ObjectId = target, Name = "mac" }));
        Assert.Contains("Time Machine", Refusal(Folder("t", isEncrypted: true), target).Message);
        site.Update(data => data.TimeMachineAccesses.RemoveAll(item => item.Id == 900));
        Save(Folder("t", isEncrypted: true), target);
        // Nothing can be restored into it either.
        Assert.True(RepositoryRules.IsEncrypted(Store.Read(), Store.Read().Objects.First(item => item.Id == target)));
    }

    [Fact]
    public void A_Secondary_that_cannot_encrypt_yet_is_named()
    {
        site.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 70, Name = "Alt", Role = InstanceRole.Secondary, Enabled = true, LastSeenDate = DateTimeOffset.UtcNow, Capabilities = "repository/1 proxmox-receiver/1 time-machine/1 repository-owners/1" });
            data.Instances.Add(new MatBuInstance { Id = 71, Name = "Neu", Role = InstanceRole.Secondary, Enabled = true });
        });
        var error = Refusal(Folder("fern", isEncrypted: true, instance: 70));
        Assert.Equal("Die Secondary „Alt“ ist zu alt für verschlüsselte Ziele. Bitte dort MatBu aktualisieren.", error.Message);
        // One that has never called may turn out to be new enough.
        Assert.NotNull(KeyOf(Save(Folder("fern", isEncrypted: true, instance: 71))));
    }

    /// <summary>The same place under another name: the job to it encrypts as well instead of starting a readable repository there.</summary>
    [Fact]
    public void A_second_object_for_the_same_folder_uses_the_same_key()
    {
        var one = Save(Folder("doppelt", isEncrypted: true));
        var two = Save(Folder("doppelt", isEncrypted: null) with { Name = "anders" });
        var access = site.Services.GetRequiredService<RepositoryAccess>();
        var target = Store.Read().Objects.First(item => item.Id == two);
        Assert.Contains("„doppelt“", Assert.Throws<RepositoryException>(() => access.Describe(target, isForWriting: true)).Message);
        var described = access.Describe(target, isForWriting: false);
        Assert.True(described.Encrypted);
        Assert.Equal(KeyOf(one)!.KeyId, RepositoryKey.Parse(described.Key).Id);
    }

    [Fact]
    public async Task The_key_is_shown_handed_out_as_a_file_confirmed_and_later_shown_to_administrators_again()
    {
        var browser = await site.Admin;
        var page = await ReadAsync(browser, "/Objects/Edit");
        Assert.Contains("Sicherungen verschlüsseln", page);
        var folder = Path.Combine(_root, "seite");
        var saved = await PostAsync(browser, "/Objects/Edit", page, ("Input.Name", "NAS Garage"), ("Input.Kind", "LocalFolder"), ("Input.Direction", "Target"), ("Input.Location", folder), ("Input.InstanceId", "1"), ("Input.IsEncrypted", "true"));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var id = Store.Read().Objects.First(item => item.Name == "NAS Garage").Id;
        Assert.Contains($"/Objects/Repository?id={id}", saved.Headers.Location!.OriginalString);
        var key = Store.UnprotectTargetKey(KeyOf(id)!)!;

        var response = await browser.GetAsync($"/Objects/Repository?id={id}");
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(key.ToRecoveryText(), page);
        Assert.Contains("Ich habe den Schlüssel aufbewahrt", page);
        // The place where the browser says that the tick is missing.
        Assert.Matches("name=\"isKept\"[^§]*?</label>\\s*<span class=\"mat-error\"></span>", page);
        Assert.Contains($"/Objects/Repository?id={id}", await ReadAsync(browser, "/"));
        Assert.Contains("aufbewahren und das bestätigen", await ReadAsync(browser, $"/Objects/Edit?id={id}"));

        var file = await PostAsync(browser, $"/Objects/Repository?id={id}&handler=KeyFile", page);
        Assert.Equal("text/plain", file.Content.Headers.ContentType!.MediaType);
        Assert.Contains("no-store", file.Headers.CacheControl!.ToString());
        Assert.Equal(key, RepositoryKey.Parse(await file.Content.ReadAsStringAsync()));

        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=ConfirmKey", page, ("keyId", key.Id));
        Assert.Null(KeyOf(id)!.ConfirmedDate);
        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=ConfirmKey", page, ("keyId", key.Id), ("isKept", "true"));
        Assert.NotNull(KeyOf(id)!.ConfirmedDate);
        page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.DoesNotContain(key.ToRecoveryText(), page);
        var shown = await PostAsync(browser, $"/Objects/Repository?id={id}&handler=ShowKey", page);
        Assert.Contains("no-store", shown.Headers.CacheControl!.ToString());
        Assert.Contains(key.ToRecoveryText(), WebUtility.HtmlDecode(await shown.Content.ReadAsStringAsync()));
        Assert.DoesNotContain($"/Objects/Repository?id={id}", await ReadAsync(browser, "/"));
        Assert.Contains("Verschlüsselt", await ReadAsync(browser, "/Objects"));

        // Once something lies there the box is only a statement; saving the page does not take it away.
        site.Update(data => data.Repositories.Add(new RepositoryRecord { Id = Store.NextId(data.Repositories.Select(item => item.Id)), ObjectId = id, RepositoryId = "abc" }));
        page = await ReadAsync(browser, $"/Objects/Edit?id={id}");
        Assert.Contains("deshalb lässt sich das nicht mehr ändern", page);
        saved = await PostAsync(browser, $"/Objects/Edit?id={id}", page, ("Input.Name", "NAS Keller"), ("Input.Kind", "LocalFolder"), ("Input.Direction", "Target"), ("Input.Location", folder), ("Input.InstanceId", "1"));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal((true, "NAS Keller"), (KeyOf(id)!.HasKey, Store.Read().Objects.First(item => item.Id == id).Name));
    }

    [Fact]
    public async Task The_page_asks_for_a_key_MatBu_does_not_have()
    {
        var id = Save(Folder("fremd", isEncrypted: null));
        var key = RepositoryKey.Create();
        site.Update(data => data.TargetKeys.Add(new TargetKey { Id = Store.NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = id, FoundKeyId = key.Id }));
        var browser = await site.Admin;
        var page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.Contains("dieses MatBu hat seinen Schlüssel nicht", page);
        Assert.DoesNotContain("Noch leer", page);
        var wrong = await PostAsync(browser, $"/Objects/Repository?id={id}&handler=EnterKey", page, ("RecoveryKey", key.ToRecoveryText()[1..]));
        page = WebUtility.HtmlDecode(await wrong.Content.ReadAsStringAsync());
        Assert.Contains("eingegeben sind 55", page);
        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=EnterKey", page, ("RecoveryKey", key.ToRecoveryText()));
        Assert.Equal(key, Store.UnprotectTargetKey(KeyOf(id)!));
        Assert.True(KeyOf(id) is { IsKeyMissing: false, ConfirmedDate: not null });

        // A database that was moved without the keys it was written with: nobody can read the key any more, and MatBu says so.
        site.Update(data => data.TargetKeys.First(item => item.ObjectId == id).ProtectedKey = "unlesbar");
        Assert.Contains("Schlüssel fehlt", await ReadAsync(browser, $"/Objects/Repository?id={id}"));
        Assert.Contains("fehlt der Schlüssel", await ReadAsync(browser, "/"));
        site.Update(data => data.TargetKeys.RemoveAll(item => item.ObjectId == id));
    }

    [Fact]
    public async Task The_API_says_and_sets_whether_a_target_is_encrypted_but_never_hands_out_the_key()
    {
        var api = await site.Admin;
        var folder = Path.Combine(_root, "api");
        var made = await api.PostAsJsonAsync("/api/objects", new { name = "API", kind = "LocalFolder", direction = "Target", location = folder, detail = "", isEncrypted = true });
        var text = await made.Content.ReadAsStringAsync();
        Assert.True(made.StatusCode == HttpStatusCode.Created, $"{made.StatusCode}: {text}");
        var item = JsonDocument.Parse(text).RootElement;
        Assert.True(item.GetProperty("isEncrypted").GetBoolean());
        var id = item.GetProperty("id").GetInt64();
        var key = Store.UnprotectTargetKey(KeyOf(id)!)!;
        foreach (var url in new[] { $"/api/objects/{id}", "/api/objects" })
        {
            text = await api.GetStringAsync(url);
            Assert.DoesNotContain(key.ToRecoveryText(), text);
            Assert.DoesNotContain(KeyOf(id)!.ProtectedKey, text);
        }
        // A client that does not know the option leaves it as it is.
        await api.PutAsJsonAsync($"/api/objects/{id}", new { name = "API 2", kind = "LocalFolder", direction = "Target", location = folder, detail = "" });
        Assert.Equal(key.Id, KeyOf(id)!.KeyId);
    }

    private static async Task<string> ReadAsync(HttpClient browser, string url)
    {
        var response = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient browser, string url, string page, params (string Name, string Value)[] values) =>
        browser.PostAsync(url, new FormUrlEncodedContent([new("__RequestVerificationToken", SignIn.AntiforgeryToken(page)), .. values.Select(item => new KeyValuePair<string, string>(item.Name, item.Value))]));
}
