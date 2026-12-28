using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Tests.Platform;
using Microsoft.Extensions.DependencyInjection;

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
    private TargetKey? KeyOf(long id) => Store.FindTargetKey(id);

    [Fact]
    public void The_option_can_change_until_something_lies_there()
    {
        var id = Save(Folder("a", isEncrypted: true));
        var first = KeyOf(id)!;
        Assert.True(first is { IsEncrypted: true, ConfirmedDate: null });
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
        // A second object for the same folder is no way around it.
        Assert.Contains("Hier liegen schon Sicherungen", Refusal(Folder("a", isEncrypted: true) with { Name = "b" }).Message);

        site.Update(data => data.Repositories.RemoveAll(item => item.ObjectId == id));
        BackupObjectLogic.Delete(As(UserRole.Operator), id);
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
        Assert.Equal((true, "NAS Keller"), (KeyOf(id)!.IsEncrypted, Store.Read().Objects.First(item => item.Id == id).Name));
    }

    [Fact]
    public async Task The_page_asks_for_a_key_MatBu_does_not_have()
    {
        var id = Save(Folder("fremd", isEncrypted: null));
        var key = RepositoryKey.Create();
        site.Update(data => data.TargetKeys.Add(new TargetKey { Id = Store.NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = id, WantedKeyId = key.Id }));
        var browser = await site.Admin;
        var page = await ReadAsync(browser, $"/Objects/Repository?id={id}");
        Assert.Contains("dieses MatBu hat seinen Schlüssel nicht", page);
        Assert.DoesNotContain("Noch leer", page);
        var wrong = await PostAsync(browser, $"/Objects/Repository?id={id}&handler=EnterKey", page, ("RecoveryKey", key.ToRecoveryText()[1..]));
        page = WebUtility.HtmlDecode(await wrong.Content.ReadAsStringAsync());
        Assert.Contains("eingegeben sind 55", page);
        await PostAsync(browser, $"/Objects/Repository?id={id}&handler=EnterKey", page, ("RecoveryKey", key.ToRecoveryText()));
        Assert.Equal(key, Store.UnprotectTargetKey(KeyOf(id)!));
        Assert.True(KeyOf(id) is { WantedKeyId: "", ConfirmedDate: not null });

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
