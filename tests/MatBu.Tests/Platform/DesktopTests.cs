using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Desktop;
using MatBu.Services.Repository;
using MatBu.Tests.Engine;
using MatBu.Tests.Repository;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Platform;

/// <summary>
/// Computers of two people against the whole app: connected in the browser, backing up through <c>/api/desktop/v1</c> with the code that runs on the computer, over a
/// line that breaks, and each of them kept out of what belongs to the other.
/// </summary>
public sealed class DesktopTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private const long Anna = 21, Bert = 22, Target = 91;
    private readonly MatBuFactory _site = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-desktop-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _open = [];

    public DesktopTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "archiv"));
        Store.Update(data =>
        {
            data.Users.Add(new AppUser { Id = Anna, UserName = "anna", Role = UserRole.User });
            data.Users.Add(new AppUser { Id = Bert, UserName = "bert", Role = UserRole.User });
            data.Objects.Add(new BackupObject { Id = Target, Name = "Archiv", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Both, Location = Path.Combine(_root, "archiv"), InstanceId = 1 });
        });
        Allow(DesktopRules.PresetUserId);
    }

    private PersistentStore Store => _site.Services.GetRequiredService<PersistentStore>();
    private Biz Admin => As(1);
    private Biz As(long userId) => new(Store, Store.Query(data => data.Users.Single(user => user.Id == userId)), _site.Services);
    private void Allow(long userId, long limitGiB = 0, bool isEnabled = true) => DesktopLogic.SaveProfile(Admin, userId, new DesktopProfileInput(isEnabled, Target, limitGiB, "30 Tage", 3, 0, ""));

    public void Dispose()
    {
        foreach (var item in Enumerable.Reverse(_open)) item.Dispose();
        _site.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- Connecting ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_computer_is_connected_by_its_code_and_gets_its_token_once()
    {
        var client = _site.CreateClient();
        var start = await Json(await client.PostAsJsonAsync("/api/desktop/v1/device/start", new { deviceName = "PC-ANNA", platform = "windows", systemVersion = "Windows 11" }));
        var code = start.GetProperty("userCode").GetString()!;
        var poll = new { deviceCode = start.GetProperty("deviceCode").GetString() };
        Assert.EndsWith("/Connect?code=" + code, start.GetProperty("verificationUrl").GetString());
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.PostAsJsonAsync("/api/desktop/v1/device/poll", poll)).StatusCode);

        Assert.Equal("PC-ANNA", DesktopLogic.FindWaiting(As(Anna), code.ToLowerInvariant().Replace("-", " "))!.Name);
        DesktopLogic.Connect(As(Anna), code);
        Assert.Throws<BizException>(() => DesktopLogic.Connect(As(Bert), code));

        var answer = await Json(await client.PostAsJsonAsync("/api/desktop/v1/device/poll", poll));
        Assert.Equal("anna", answer.GetProperty("accountName").GetString());
        var token = answer.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.Gone, (await client.PostAsJsonAsync("/api/desktop/v1/device/poll", poll)).StatusCode);

        // The server keeps only what proves the token, not the token.
        var device = Store.Query(data => data.DesktopDevices.Single());
        Assert.Equal((Anna, DesktopRules.HashOf(token)), (device.UserId, device.TokenHash));
        foreach (var file in Directory.GetFiles(_site.DataPath, "*.db*"))
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), System.Text.Encoding.Latin1);
            Assert.DoesNotContain(token, await reader.ReadToEndAsync());
        }
        Assert.Single(DesktopLogic.Mine(As(Anna)).Computers);
        Assert.Empty(DesktopLogic.Mine(As(Bert)).Computers);
        // It is no job and no object that somebody plans here.
        Assert.Empty(BackupTaskLogic.All(Admin));
        // In the lists it leads to its own page.
        Assert.True(Assert.Single(BackupObjectLogic.List(Admin), row => row.Object.Kind == ObjectKind.DesktopClient).ComputerId > 0);
    }

    [Fact]
    public async Task The_code_of_a_computer_survives_signing_in()
    {
        var start = await Json(await _site.CreateClient().PostAsJsonAsync("/api/desktop/v1/device/start", new { deviceName = "PC-ANNA", platform = "windows", systemVersion = "Windows 11" }));
        var code = start.GetProperty("userCode").GetString()!;
        SetPassword(Anna, "anna");
        var browser = _site.CreateClient(new() { AllowAutoRedirect = false });
        Assert.StartsWith("/Login", SignIn.Path(await browser.GetAsync("/Connect?code=" + code)));

        await SignInAsync(browser, "anna");
        Assert.Equal("/Connect?code=" + code, SignIn.Path(await browser.GetAsync("/")));
        var page = await browser.GetStringAsync("/Connect?code=" + code);
        Assert.Contains("PC-ANNA", page);
        // Opening the page connects nothing, and afterwards the start page is the start page again.
        Assert.Empty(DesktopLogic.Mine(As(Anna)).Computers);
        Assert.Equal("/Computers", SignIn.Path(await browser.GetAsync("/")));

        var form = new Dictionary<string, string> { ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page), ["Code"] = code };
        Assert.Equal("/Computers", SignIn.Path(await browser.PostAsync("/Connect", new FormUrlEncodedContent(form))));
        Assert.Equal("PC-ANNA", Assert.Single(DesktopLogic.Mine(As(Anna)).Computers).Device.Name);
    }

    [Fact]
    public async Task People_see_only_pages_that_are_theirs()
    {
        await ConnectAsync(Anna, "PC-ANNA");
        await ConnectAsync(Bert, "PC-BERT");
        SetPassword(Anna, "anna");
        var browser = _site.CreateClient(new() { AllowAutoRedirect = false });
        await SignInAsync(browser, "anna");

        var mine = await browser.GetStringAsync("/Computers");
        Assert.Contains("PC-ANNA", mine);
        Assert.DoesNotContain("PC-BERT", mine);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/Computers/Details?id={DeviceOf(Anna)}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/Computers/Details?id={DeviceOf(Bert)}")).StatusCode);
        foreach (var link in new[] { "/Tasks", "/Objects", "/Protocol", "/Users" })
        {
            Assert.DoesNotContain($"href=\"{link}\"", await browser.GetStringAsync("/Jobs"));
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync(link)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/Users/Computers")).StatusCode);

        var admin = await _site.AdminAsync();
        var all = await admin.GetStringAsync("/Computers");
        Assert.Contains("PC-ANNA", all);
        Assert.Contains("PC-BERT", all);
    }

    [Fact]
    public async Task A_refused_code_and_a_person_without_space_get_no_token()
    {
        var client = _site.CreateClient();
        var start = await Json(await client.PostAsJsonAsync("/api/desktop/v1/device/start", new { deviceName = "Fremd", platform = "macos" }));
        DesktopLogic.Refuse(As(Anna), start.GetProperty("userCode").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/desktop/v1/device/poll", new { deviceCode = start.GetProperty("deviceCode").GetString() })).StatusCode);

        Allow(Bert, isEnabled: false);
        start = await Json(await client.PostAsJsonAsync("/api/desktop/v1/device/start", new { deviceName = "PC-BERT", platform = "windows" }));
        Assert.Throws<BizException>(() => DesktopLogic.Connect(As(Bert), start.GetProperty("userCode").GetString()));
        Assert.Empty(Store.Query(data => data.DesktopDevices));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/desktop/v1/computers")).StatusCode);
    }

    // ---- Backing up -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_run_goes_on_after_a_broken_line_and_a_restart_and_everything_comes_back_the_same()
    {
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        Write("anna/film.bin", 40 * MiB);
        Write("anna/bilder/ä ö ü.jpg", 3 * MiB);
        Write("anna/leer.txt", 0);
        var runId = Guid.NewGuid().ToString("N");

        // The line dies for good while blocks are on their way.
        pc.Line.BreakAfter("put", 3);
        await Assert.ThrowsAnyAsync<Exception>(() => pc.BackupAsync("anna", runId));
        var job = Store.Query(data => data.TransferJobs.Single());
        Assert.Equal((TransferJobLogic.Running, Anna, "PC-ANNA"), (job.State, job.OwnerUserId, job.SourceObjectName));
        var arrived = pc.Line.Delivered("put");
        Assert.True(arrived > 0);

        // Nobody hears from it: the run waits and is no failure.
        _site.Services.GetRequiredService<DesktopRuns>().EndSilentRuns(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(6));
        Assert.Equal((TransferJobLogic.Waiting, "Wartet auf PC-ANNA"), (Store.FindJob(job.Id)!.State, Store.FindJob(job.Id)!.Phase));

        // The computer was switched off and on again.
        pc.Line.Repair();
        pc.Restart();
        var result = await pc.BackupAsync("anna", runId);
        Assert.False(result.WasCompletedBefore);
        await pc.FinishAsync(runId, result);
        job = Store.Query(data => data.TransferJobs.Single());
        Assert.Equal((TransferJobLogic.Completed, 2, 3L), (job.State, job.Attempt, Store.Query(data => data.BackupSnapshots.Single()).FileCount));
        Assert.Equal(43L * MiB, job.TotalBytes);
        Assert.True(DesktopLogic.Mine(As(Anna)).UsedBytes > 40 * MiB);

        await pc.RestoreAsync(job.Id, "zurück");
        AssertSame("anna", "zurück");

        // A second run finds nothing new. (It may read again what was written a moment before the first one.)
        var second = Guid.NewGuid().ToString("N");
        result = await pc.BackupAsync("anna", second);
        await pc.FinishAsync(second, result);
        Assert.Equal((0, 0), (result.Snapshot.Stats.NewBytes, result.Snapshot.Stats.StoredBytes));
        Assert.Equal(2, DesktopLogic.Mine(As(Anna)).Computers.Single().VersionCount);
    }

    /// <summary>The computers of people send readable blocks to MatBu, and MatBu encrypts them. Whoever takes the archive away learns not even the names.</summary>
    [Fact]
    public async Task Backups_through_the_server_into_an_encrypted_target_are_encrypted_there_and_come_back()
    {
        var key = RepositoryKey.Create();
        Store.Update(data => Store.SetTargetKey(data, Target, key, isConfirmed: false, 0));
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        Write("anna/Personalakten/Kündigung Müller.bin", 3 * MiB);
        File.WriteAllText(Path.Combine(_root, "anna", "Personalakten", "Brief Müller.txt"), "Hiermit kündigen wir das Arbeitsverhältnis");
        var runId = Guid.NewGuid().ToString("N");

        // Nobody has kept the key yet: nothing is written, and the computer is told that somebody has to see to the server.
        var refused = await pc.Client.PostAsJsonAsync("/api/desktop/v1/runs", new { runId });
        Assert.False(refused.IsSuccessStatusCode, await refused.Content.ReadAsStringAsync());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "archiv"), "*", SearchOption.AllDirectories));
        RepositoryLogic.ConfirmKey(Admin, Target, key.Id, isKept: true);

        var version = await pc.SaveAsync("anna");
        File.AppendAllText(Path.Combine(_root, "anna", "Personalakten", "Brief Müller.txt"), " fristlos");
        var second = await pc.SaveAsync("anna");
        await pc.RestoreAsync(second, "zurück");
        AssertSame("anna", "zurück");
        // On the website as well.
        var explorer = await RestoreLogic.OpenAsync(As(Anna), version, null, "Personalakten", null, null, CancellationToken.None);
        Assert.Contains(explorer!.Entries, entry => entry.Name == "Brief Müller.txt");

        var names = Secrets.FormsOf("Personalakten", "Müller", "Hiermit", "Kündigung");
        var kept = new[] { "source-state", "repositories" }.Select(name => Path.Combine(_site.DataPath, name)).Where(Directory.Exists).ToList();
        Assert.NotEmpty(kept);
        Secrets.AssertNone([Path.Combine(_root, "archiv"), .. kept], names, Secrets.FormsOf(key));
    }

    [Fact]
    public async Task A_finished_run_is_not_believed_without_its_version()
    {
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        var runId = Guid.NewGuid().ToString("N");
        await Json(await pc.Client.PostAsJsonAsync("/api/desktop/v1/runs", new { runId }));
        var answer = await pc.Client.PostAsJsonAsync($"/api/desktop/v1/runs/{runId}/finish", new { outcome = "completed" });
        Assert.Equal((HttpStatusCode.Conflict, "incomplete"), (answer.StatusCode, (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()));
        Assert.Empty(Store.Query(data => data.BackupSnapshots));

        var failed = await pc.Client.PostAsJsonAsync($"/api/desktop/v1/runs/{runId}/finish", new { outcome = "failed", reason = "source", detail = "Kein Zugriff auf Tagebuch.docx" });
        Assert.Equal(HttpStatusCode.NoContent, failed.StatusCode);
        var job = Store.Query(data => data.TransferJobs.Single());
        Assert.Equal(TransferJobLogic.Failed, job.State);
        Assert.DoesNotContain("Tagebuch", job.Error);
        Assert.Contains(TransferJobLogic.Get(As(Anna), job.Id)!.Steps, step => step.Message.Contains("Tagebuch"));
        Assert.DoesNotContain(TransferJobLogic.Get(Admin, job.Id)!.Steps, step => step.Message.Contains("Tagebuch"));
    }

    [Fact]
    public async Task Nobody_gets_at_the_files_of_somebody_else()
    {
        var (anna, bert) = (await ConnectAsync(Anna, "PC-ANNA"), await ConnectAsync(Bert, "PC-BERT"));
        Write("anna/geheim.bin", 2 * MiB);
        var version = await anna.SaveAsync("anna");

        Assert.Equal(HttpStatusCode.NotFound, (await bert.Client.PostAsync($"/api/desktop/v1/versions/{version}/session", null)).StatusCode);
        var computers = await Json(await bert.Client.GetAsync("/api/desktop/v1/computers"));
        Assert.Equal("PC-BERT", Assert.Single(computers.EnumerateArray()).GetProperty("name").GetString());

        // Not even with the session of Anna, and not with her run.
        var opened = await Json(await anna.Client.PostAsync($"/api/desktop/v1/versions/{version}/session", null));
        Assert.Equal(HttpStatusCode.Forbidden, (await bert.Client.GetAsync($"/api/desktop/v1/sessions/{opened.GetProperty("sessionId").GetString()}")).StatusCode);
        var runId = Store.FindJob(version)!.TransferId;
        Assert.Equal(HttpStatusCode.Conflict, (await bert.Client.PostAsJsonAsync("/api/desktop/v1/runs", new { runId })).StatusCode);

        // The same file at Bert's computer costs him the space and tells him nothing.
        Directory.CreateDirectory(Path.Combine(_root, "bert"));
        File.Copy(Path.Combine(_root, "anna", "geheim.bin"), Path.Combine(_root, "bert", "kopie.bin"));
        var own = await bert.BackupAsync("bert", Guid.NewGuid().ToString("N"));
        Assert.True(own.Snapshot.Stats.NewBytes >= 2 * MiB);

        // The website: neither Bert nor the administrator, and Anna.
        await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenAsync(As(Bert), version, null, null, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenAsync(Admin, version, null, null, null, null, CancellationToken.None));
        var explorer = await RestoreLogic.OpenAsync(As(Anna), version, null, null, null, null, CancellationToken.None);
        Assert.Contains(explorer!.Entries, entry => entry.Name == "geheim.bin");
    }

    [Fact]
    public async Task A_disconnected_computer_is_out_at_once_and_goes_on_when_it_is_connected_again()
    {
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        Write("anna/a.bin", MiB);
        var version = await pc.SaveAsync("anna");
        var opened = await Json(await pc.Client.PostAsync($"/api/desktop/v1/versions/{version}/session", null));
        var id = DesktopLogic.Mine(As(Anna)).Computers.Single().Device.Id;
        await Assert.ThrowsAsync<BizException>(() => DesktopLogic.DisconnectAsync(As(Bert), id));

        await DesktopLogic.DisconnectAsync(As(Anna), id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await pc.Client.GetAsync("/api/desktop/v1/computers")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await pc.Client.GetAsync($"/api/desktop/v1/sessions/{opened.GetProperty("sessionId").GetString()}")).StatusCode);
        Assert.Null(_site.Services.GetRequiredService<RepositorySessionRegistry>().Find(opened.GetProperty("sessionId").GetString()!));

        var again = await ConnectAsync(Anna, "PC-ANNA");
        Assert.Equal(id, DesktopLogic.Mine(As(Anna)).Computers.Single().Device.Id);
        await again.RestoreAsync(version, "zurück");
        AssertSame("anna", "zurück");
    }

    [Fact]
    public async Task Full_space_takes_nothing_new_and_keeps_what_is_there()
    {
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        Write("anna/a.bin", 2 * MiB);
        var version = await pc.SaveAsync("anna");
        Store.Update(data => data.DesktopProfiles.Single(item => item.UserId == Anna).LimitBytes = 4 * MiB);

        Write("anna/b.bin", 8 * MiB);
        var runId = Guid.NewGuid().ToString("N");
        await Assert.ThrowsAnyAsync<RepositoryLimitException>(() => pc.BackupAsync("anna", runId));
        await pc.Client.PostAsJsonAsync($"/api/desktop/v1/runs/{runId}/finish", new { outcome = "failed", reason = "limit" });
        Assert.Contains("Speicherplatz", Store.FindJobByTransferId(runId)!.Error);
        await pc.RestoreAsync(version, "zurück");
        Assert.True(File.Exists(Path.Combine(_root, "zurück", "a.bin")));
    }

    [Fact]
    public async Task Only_an_administrator_deletes_a_computer_with_its_versions()
    {
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        Write("anna/a.bin", MiB);
        var version = await pc.SaveAsync("anna");
        var id = DesktopLogic.Mine(As(Anna)).Computers.Single().Device.Id;
        await Assert.ThrowsAsync<ForbiddenException>(() => DesktopLogic.DeleteAsync(As(Anna), id, CancellationToken.None));
        Assert.Throws<BizException>(() => UserLogic.Delete(Admin, Anna));
        Assert.Throws<BizException>(() => BackupObjectLogic.Delete(Admin, Target));

        await DesktopLogic.DeleteAsync(Admin, id, CancellationToken.None);
        Assert.True(Store.FindJob(version)!.RetentionExpired);
        Assert.Empty(DesktopLogic.All(Admin));
        Assert.Empty(Store.Query(data => data.Tasks));
        UserLogic.Delete(Admin, Anna);
        Assert.DoesNotContain(Store.Query(data => data.DesktopProfiles), item => item.UserId == Anna);
    }

    [Fact]
    public async Task A_cancelled_run_stops_at_its_next_word()
    {
        var pc = await ConnectAsync(Anna, "PC-ANNA");
        var runId = Guid.NewGuid().ToString("N");
        await Json(await pc.Client.PostAsJsonAsync("/api/desktop/v1/runs", new { runId }));
        var progress = new { phase = "reading", bytesRead = 5, bytesDone = 5, bytesStored = 3, totalBytes = 10 };
        Assert.False((await Json(await pc.Client.PostAsJsonAsync($"/api/desktop/v1/runs/{runId}/progress", progress))).GetProperty("cancel").GetBoolean());
        var job = Store.FindJobByTransferId(runId)!;
        Assert.Equal((5L, 10L), (job.BytesTransferred, job.TotalBytes));
        Assert.Throws<ForbiddenException>(() => TransferJobLogic.Cancel(As(Bert), job.Id));
        Assert.Equal(CancelOutcome.Requested, TransferJobLogic.Cancel(As(Anna), job.Id));
        Assert.True((await Json(await pc.Client.PostAsJsonAsync($"/api/desktop/v1/runs/{runId}/progress", progress))).GetProperty("cancel").GetBoolean());
        Assert.Equal("cancelled", (await Json(await pc.Client.PostAsJsonAsync("/api/desktop/v1/runs", new { runId }))).GetProperty("state").GetString());
        Assert.Equal(TransferJobLogic.Cancelled, Store.FindJob(job.Id)!.State);
    }

    // ---- The computer ---------------------------------------------------------------------------------------------------------------

    private void Write(string path, int length)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(length));
    }

    private void AssertSame(string expected, string actual)
    {
        Dictionary<string, string> Hashes(string folder) => Directory.GetFiles(Path.Combine(_root, folder), "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(Path.Combine(_root, folder), file), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
        Assert.Equal(Hashes(expected).OrderBy(item => item.Key), Hashes(actual).OrderBy(item => item.Key));
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private long DeviceOf(long userId) => Store.Query(data => data.DesktopDevices.Single(device => device.UserId == userId).Id);

    private void SetPassword(long userId, string name) => UserLogic.Save(Admin, userId, name, UserRole.User, HeadlessFactory.Password);

    private static async Task SignInAsync(HttpClient browser, string name)
    {
        var page = await browser.GetStringAsync("/Login?local=1");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Login?local=1", page, name, HeadlessFactory.Password)).StatusCode);
    }

    private async Task<Computer> ConnectAsync(long userId, string name)
    {
        var client = _site.CreateClient();
        var start = await Json(await client.PostAsJsonAsync("/api/desktop/v1/device/start", new { deviceName = name, platform = "windows", systemVersion = "Windows 11" }));
        DesktopLogic.Connect(As(userId), start.GetProperty("userCode").GetString());
        var answer = await Json(await client.PostAsJsonAsync("/api/desktop/v1/device/poll", new { deviceCode = start.GetProperty("deviceCode").GetString() }));
        var computer = new Computer(this, answer.GetProperty("token").GetString()!, name);
        _open.Add(computer);
        return computer;
    }

    /// <summary>What will run in the client: its own data folder, the shared code for reading a source, and nothing but HTTP to MatBu.</summary>
    private sealed class Computer : IDisposable
    {
        private static readonly RepositoryConnectionOptions Fast = new() { FirstRetryDelay = TimeSpan.FromMilliseconds(10), LongestRetryDelay = TimeSpan.FromMilliseconds(50), Patience = TimeSpan.FromSeconds(2) };
        private readonly DesktopTests _test;
        private readonly string _token;
        private readonly string _data;
        private ServiceProvider _services;

        public Computer(DesktopTests test, string token, string name)
        {
            (_test, _token, _data) = (test, token, Path.Combine(test._root, "programm", name));
            Line = new Line(test._site.Server.CreateHandler());
            Client = new HttpClient(Line, disposeHandler: false) { BaseAddress = new Uri("http://localhost") };
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            _services = MatBuHost.Create(_data);
        }

        public Line Line { get; }
        public HttpClient Client { get; }

        public void Restart()
        {
            _services.Dispose();
            _services = MatBuHost.Create(_data);
        }

        public async Task<SnapshotRunResult> BackupAsync(string folder, string runId)
        {
            var start = await Json(await Client.PostAsJsonAsync("/api/desktop/v1/runs", new { runId }));
            Assert.Equal("running", start.GetProperty("state").GetString());
            await using var session = await OpenAsync(start.GetProperty("sessionId").GetString()!);
            return await _services.GetRequiredService<SnapshotRunner>().RunAsync(new SnapshotOrder
            {
                Source = new GatewaySourceRequest(runId, ObjectKind.LocalFolder, Path.Combine(_test._root, folder), null, null),
                SourceName = folder,
                Group = start.GetProperty("group").GetString()!,
                RunId = runId
            }, session, null, CancellationToken.None);
        }

        public async Task FinishAsync(string runId, SnapshotRunResult result)
        {
            var answer = await Client.PostAsJsonAsync($"/api/desktop/v1/runs/{runId}/finish", new { outcome = "completed", warnings = result.Warnings, warningCount = result.WarningCount, goneFiles = result.GoneFiles });
            Assert.True(answer.StatusCode == HttpStatusCode.NoContent, await answer.Content.ReadAsStringAsync());
        }

        /// <returns>The run, whose files can be opened.</returns>
        public async Task<long> SaveAsync(string folder)
        {
            var runId = Guid.NewGuid().ToString("N");
            await FinishAsync(runId, await BackupAsync(folder, runId));
            return _test.Store.FindJobByTransferId(runId)!.Id;
        }

        public async Task RestoreAsync(long version, string folder)
        {
            var opened = await Json(await Client.PostAsync($"/api/desktop/v1/versions/{version}/session", null));
            await using var session = await OpenAsync(opened.GetProperty("sessionId").GetString()!);
            var snapshot = await session.GetSnapshotAsync(opened.GetProperty("versionId").GetString()!, CancellationToken.None);
            var root = Path.Combine(_test._root, folder);
            Directory.CreateDirectory(root);
            await using var target = new LocalRestoreTarget(root);
            await _services.GetRequiredService<VersionRestorer>().RunAsync(snapshot!, _services.GetRequiredService<RestoreRunner>().CreateReader(session), [], target, null, CancellationToken.None);
        }

        private Task<IRepositorySession> OpenAsync(string sessionId) =>
            PrimaryRepositoryTransport.OpenAsync(new HttpClient(Line, disposeHandler: false), "http://localhost", _token, sessionId, NullLogger.Instance, CancellationToken.None, Fast, isComputer: true);

        public void Dispose()
        {
            _services.Dispose();
            Client.Dispose();
        }
    }

    /// <summary>The way to MatBu, which can break in the middle of a run.</summary>
    private sealed class Line(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _delivered = [];
        private (string Operation, int Count)? _limit;
        private bool _broken;

        public void BreakAfter(string operation, int count) => _limit = (operation, count);
        public void Repair() => (_limit, _broken) = (null, false);
        public int Delivered(string operation) { lock (_gate) return _delivered.GetValueOrDefault(operation); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var operation = request.RequestUri!.Segments[^1];
            if (_broken) throw new HttpRequestException("Kein Netz.");
            var response = await base.SendAsync(request, cancellationToken);
            lock (_gate)
            {
                _delivered[operation] = _delivered.GetValueOrDefault(operation) + 1;
                if (_limit is { } limit && _delivered.GetValueOrDefault(limit.Operation) >= limit.Count) _broken = true;
            }
            return response;
        }
    }
}
