using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;
using Microsoft.Extensions.Logging.Abstractions;
using Receiver = MatBu.Services.ProxmoxReceiver.ProxmoxReceiver;

namespace MatBu.Tests.ProxmoxReceiver;

/// <summary>The calls beside a backup, as the storage plugin of Proxmox VE (Perl: forms, "=" in the header) and proxmox-backup-client (Rust: JSON, a space) make them.</summary>
public sealed class ProxmoxApiTests
{
    private const string Store = "admin/datastore/store1/";

    private static async Task<JsonElement> DataAsync(HttpResponseMessage answer)
    {
        var text = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.OK, text);
        Assert.Equal("application/json", answer.Content.Headers.ContentType!.MediaType);
        return JsonSerializer.Deserialize<JsonElement>(text).GetProperty("data");
    }

    private static async Task<JsonElement> GetAsync(HttpClient api, string path) => await DataAsync(await api.GetAsync(path));
    private static FormUrlEncodedContent Form(params (string, string)[] values) => new(values.Select(value => KeyValuePair.Create(value.Item1, value.Item2)));
    private static string Version(long time, string id = "100") => $"backup-type=vm&backup-id={id}&backup-time={time}";

    [Fact]
    public async Task The_storage_plugin_finds_what_it_needs()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        using var api = fixture.Api();
        using var other = fixture.Api(ReceiverFixture.OtherToken.Replace("!", "%21"), ' ');
        Assert.StartsWith("4.", (await GetAsync(api, "version")).GetProperty("version").GetString());
        var stores = await GetAsync(api, "admin/datastore");
        Assert.Equal(["store1", "store2"], stores.EnumerateArray().Select(item => item.GetProperty("store").GetString()));
        Assert.Equal("Büro", stores[0].GetProperty("comment").GetString());
        Assert.Equal(1, (await GetAsync(other, $"https://127.0.0.1:{fixture.Receiver.Port}//api2//json/admin/datastore")).GetArrayLength());

        var status = await GetAsync(api, Store + "status");
        var (total, used, free) = (status.GetProperty("total").GetInt64(), status.GetProperty("used").GetInt64(), status.GetProperty("avail").GetInt64());
        Assert.True(total > 0 && used + free == total);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("admin/datastore/store2/status")).StatusCode);

        using var anonymous = fixture.Api(null);
        Assert.True((await GetAsync(anonymous, "ping")).GetProperty("pong").GetBoolean());
        foreach (var path in new[] { "version", Store + "status", Store + "snapshots" }) Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        var ticket = await anonymous.PostAsync("access/ticket", Form(("username", "root@pam"), ("password", "geheim")));
        Assert.Equal(HttpStatusCode.Unauthorized, ticket.StatusCode);
        Assert.Contains("nur API-Token", await ticket.Content.ReadAsStringAsync());
        Assert.StartsWith("MatBu nimmt nur API-Token an.", ticket.ReasonPhrase);
        foreach (var path in new[] { "nodes/localhost/tasks", Store + "gc", Store, "admin/datastore/store1/snapshots/x" }) Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"https://127.0.0.1:{fixture.Receiver.Port}/")).StatusCode);
    }

    [Fact]
    public async Task Versions_are_listed_with_the_fields_the_clients_read()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = RepositoryFixture.Random(5000, 1);
        var (time1, _) = await fixture.SaveDiskAsync(disk);
        var (time2, _) = await fixture.SaveDiskAsync(disk);
        await fixture.SaveDiskAsync(disk, "101");
        using var api = fixture.Api();

        var all = await GetAsync(api, Store + "snapshots");
        Assert.Equal(3, all.GetArrayLength());
        var one = (await GetAsync(api, Store + "snapshots?backup-type=vm&backup-id=100")).EnumerateArray().Single(item => item.GetProperty("backup-time").GetInt64() == time1);
        Assert.Equal(("vm", "100", ReceiverFixture.TokenId), (one.GetProperty("backup-type").GetString(), one.GetProperty("backup-id").GetString(), one.GetProperty("owner").GetString()));
        Assert.False(one.GetProperty("protected").GetBoolean());
        Assert.False(one.TryGetProperty("comment", out _));
        Assert.Equal("ok", one.GetProperty("verification").GetProperty("state").GetString());
        // Node, process, start, number, time, kind, name, user – the clients refuse the whole list if this one text is not readable.
        Assert.Matches("^UPID:[a-z]+:[0-9A-F]{8}:[0-9A-F]{8,9}:[0-9A-F]{8,16}:[0-9A-F]{8}:verify:[^:]*:[^:]+:$", one.GetProperty("verification").GetProperty("upid").GetString());
        var files = one.GetProperty("files").EnumerateArray().ToDictionary(file => file.GetProperty("filename").GetString()!, file => file.GetProperty("size").GetInt64());
        Assert.Equal(["drive-scsi0.img.fidx", "index.json.blob", "qemu-server.conf.blob"], files.Keys);
        Assert.Equal(5000, files["drive-scsi0.img.fidx"]);
        Assert.Equal(files.Values.Sum(), one.GetProperty("size").GetInt64());
        Assert.All(one.GetProperty("files").EnumerateArray(), file => Assert.Equal("none", file.GetProperty("crypt-mode").GetString()));
        Assert.Equal(3, (await GetAsync(api, Store + "files?" + Version(time2))).GetArrayLength());

        var groups = (await GetAsync(api, Store + "groups")).EnumerateArray().ToDictionary(item => item.GetProperty("backup-id").GetString()!);
        Assert.Equal((time2, 2, 3), (groups["100"].GetProperty("last-backup").GetInt64(), groups["100"].GetProperty("backup-count").GetInt32(), groups["100"].GetProperty("files").GetArrayLength()));
        Assert.Equal(2, groups.Count);
        Assert.Equal(0, (await GetAsync(api, "admin/datastore/store2/snapshots")).GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await api.GetAsync(Store + "snapshots?ns=x")).StatusCode);
    }

    [Fact]
    public async Task Notes_and_protection_come_from_the_proxmox_host_and_deleting_does_not()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var (time, _) = await fixture.SaveDiskAsync(RepositoryFixture.Random(5000, 1));
        using var api = fixture.Api();
        Assert.Equal("", (await GetAsync(api, $"{Store}notes?{Version(time)}")).GetString());
        // As Perl does it …
        await DataAsync(await api.PutAsync(Store + "notes", Form(("backup-type", "vm"), ("backup-id", "100"), ("backup-time", time.ToString()), ("notes", "Größe & Preis\nzweite Zeile"))));
        Assert.Equal("Größe & Preis\nzweite Zeile", (await GetAsync(api, $"{Store}notes?{Version(time)}")).GetString());
        Assert.Equal("Größe & Preis", (await GetAsync(api, Store + "snapshots"))[0].GetProperty("comment").GetString());
        await DataAsync(await api.PutAsync(Store + "protected", Form(("backup-type", "vm"), ("backup-id", "100"), ("backup-time", time.ToString()), ("protected", "1"))));
        Assert.True((await GetAsync(api, $"{Store}protected?{Version(time)}")).GetBoolean());
        // … and as Rust does it.
        await DataAsync(await api.PutAsJsonAsync(Store + "protected", new Dictionary<string, object> { ["backup-type"] = "vm", ["backup-id"] = "100", ["backup-time"] = time, ["protected"] = false }));
        Assert.False((await fixture.Repository.VersionsAsync())[0].Protected);
        // The Perl client takes 404 for "this server cannot do that" and goes on as if nothing had happened.
        Assert.Equal(HttpStatusCode.BadRequest, (await api.GetAsync($"{Store}protected?{Version(time + 1)}")).StatusCode);

        foreach (var what in new[] { "snapshots", "groups" })
        {
            var refused = await api.DeleteAsync($"{Store}{what}?{Version(time)}");
            Assert.Equal((HttpStatusCode.Forbidden, "Versionen werden in MatBu geloescht."), (refused.StatusCode, refused.ReasonPhrase));
            Assert.Equal("Versionen werden in MatBu gelöscht.", await refused.Content.ReadAsStringAsync());
        }
        var kept = await DataAsync(await api.PostAsync(Store + "prune", Form(("backup-type", "vm"), ("backup-id", "100"), ("keep-last", "0"), ("dry-run", "0"))));
        Assert.True(Assert.Single(kept.EnumerateArray()).GetProperty("keep").GetBoolean());
        Assert.Single(await fixture.Repository.VersionsAsync());
    }

    [Fact]
    public async Task The_log_of_the_job_is_handed_on()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var (time, _) = await fixture.SaveDiskAsync(RepositoryFixture.Random(5000, 1));
        using var api = fixture.Api();
        var id = (await fixture.Repository.VersionsAsync())[0].Id;
        async Task SendAsync(string text) => await DataAsync(await api.PostAsync($"{Store}upload-backup-log?{Version(time)}", new ByteArrayContent(ProxmoxTestClient.Blob(Encoding.UTF8.GetBytes(text)))));
        await SendAsync("INFO: starting\r\nINFO: Backup finished – gut\n");
        Assert.Equal("INFO: starting\nINFO: Backup finished – gut\n", fixture.Logs[id]);
        await SendAsync(new string('x', 3_000_000) + "Ende");
        Assert.InRange(fixture.Logs[id].Length, 1_000_000, 1024 * 1024);
        Assert.EndsWith("Ende", fixture.Logs[id]);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync($"{Store}upload-backup-log?{Version(time)}", new ByteArrayContent(Encoding.UTF8.GetBytes("kein Blob, nur Text")))).StatusCode);
    }

    private sealed class SleepingSession(IRepositorySession inner, Task awake) : ForwardingSession(inner)
    {
        public override async Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            await awake.WaitAsync(cancellationToken);
            return await base.GetStatusAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task A_target_that_sleeps_does_not_hold_up_the_lists()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var awake = new TaskCompletionSource();
        fixture.Wrap = (session, request) => request.Purpose == SessionPurpose.Manage ? new SleepingSession(session, awake.Task) : session;
        await fixture.SaveDiskAsync(RepositoryFixture.Random(5000, 1));
        using var api = fixture.Api();
        var status = api.GetAsync(Store + "status");
        Assert.Equal(1, (await GetAsync(api, Store + "snapshots").WaitAsync(TimeSpan.FromSeconds(3))).GetArrayLength());
        Assert.False(status.IsCompleted);
        awake.SetResult();
        await DataAsync(await status);
        await GetAsync(api, Store + "status");
        // All this with one session that stays open.
        Assert.Equal(1, fixture.Opened.Count(request => request.Purpose == SessionPurpose.Manage));
    }

    private sealed class LosableSession(IRepositorySession inner, Func<bool> isLost) : ForwardingSession(inner)
    {
        public override Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) =>
            isLost() ? throw new RepositorySessionLostException("weg") : base.ListSnapshotsAsync(group, cancellationToken);
    }

    [Fact]
    public async Task A_session_that_was_lost_is_opened_again_unnoticed()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await fixture.SaveDiskAsync(RepositoryFixture.Random(5000, 1));
        var generation = 0;
        fixture.Wrap = (session, _) =>
        {
            var own = generation;
            return new LosableSession(session, () => own != generation);
        };
        // The one that is open already is not wrapped yet; a new receiver has none.
        await fixture.Receiver.StopAsync();
        await fixture.Receiver.StartAsync();
        using var api = fixture.Api();
        await GetAsync(api, Store + "snapshots");
        var before = fixture.Opened.Count;
        generation = 1;
        Assert.Equal(1, (await GetAsync(api, Store + "snapshots")).GetArrayLength());
        Assert.Equal(before + 1, fixture.Opened.Count);
    }

    [Fact]
    public async Task A_damaged_version_is_shown_as_failed()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await fixture.SaveDiskAsync(RepositoryFixture.Random(3 * 1024 * 1024, 1));
        await using (var file = File.OpenWrite(fixture.Repository.PackFiles().MaxBy(path => new FileInfo(path).Length)!))
        {
            file.Position = 1024 * 1024;
            file.WriteByte(1);
            file.WriteByte(2);
        }
        await fixture.Repository.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        using var api = fixture.Api();
        Assert.Equal("failed", (await GetAsync(api, Store + "snapshots"))[0].GetProperty("verification").GetProperty("state").GetString());
    }

    // ---- Start and stop -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_port_in_use_is_an_error_and_not_the_end_of_the_program()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        using var certificate = ProxmoxCertificate.Create(DateTimeOffset.UtcNow);
        var folder = Path.Combine(fixture.TempFolder, "b");
        await using var receiver = new Receiver(fixture, new ProxmoxReceiverOptions { Port = port, Address = IPAddress.Loopback, Certificate = certificate, TempFolder = folder }, NullLoggerFactory.Instance);
        var failed = await Assert.ThrowsAsync<IOException>(() => receiver.StartAsync());
        Assert.Equal($"Der Empfang von Proxmox-Sicherungen auf Port {port} konnte nicht gestartet werden: Der Port ist bereits belegt.", failed.Message);
        Assert.False(receiver.IsRunning);
        Assert.Empty(Directory.GetFiles(folder));
        // Once the port is free, the same receiver starts.
        occupied.Stop();
        await receiver.StartAsync();
        Assert.Equal(port, receiver.Port);
        await receiver.StopAsync();
        await receiver.StopAsync();

        await using var tooLong = new Receiver(fixture, new ProxmoxReceiverOptions { Port = 0, Address = IPAddress.Loopback, Certificate = certificate, TempFolder = Path.Combine(folder, new string('x', 90)) }, NullLoggerFactory.Instance);
        Assert.Contains("kürzerem Namen", (await Assert.ThrowsAsync<IOException>(() => tooLong.StartAsync())).Message);
    }

    [Fact]
    public async Task The_socket_of_a_killed_program_does_not_stop_the_next_start()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var own = Assert.Single(Directory.GetFiles(fixture.TempFolder));
        await fixture.Receiver.StopAsync();
        Assert.Empty(Directory.GetFiles(fixture.TempFolder));
        await File.WriteAllTextAsync(own, "");
        var foreign = Path.Combine(fixture.TempFolder, "andere.txt");
        await File.WriteAllTextAsync(foreign, "");
        await fixture.Receiver.StartAsync();
        Assert.False(File.Exists(own));
        Assert.True(File.Exists(foreign));
        await fixture.SaveDiskAsync(RepositoryFixture.Random(5000, 1));
    }

    [Fact]
    public async Task Stopping_ends_running_backups_and_reports_them()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using var client = await fixture.BackupAsync();
        await client.SendFileAsync("a.conf.blob", "x"u8.ToArray());
        Assert.Equal(1, fixture.Receiver.SessionCount);
        await fixture.Receiver.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Reports.TryDequeue(out var report));
        Assert.Equal("MatBu wurde während der Sicherung beendet.", report.Error);
        Assert.Equal((false, 0, 0), (fixture.Receiver.IsRunning, fixture.Receiver.SessionCount, fixture.Receiver.Port));
        await Assert.ThrowsAnyAsync<Exception>(() => client.FinishAsync());
        Assert.Empty(await fixture.Repository.VersionsAsync());
    }

    [Fact]
    public async Task Nobody_gets_to_the_inner_endpoint_without_a_key()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Assert.Single(Directory.GetFiles(fixture.TempFolder))));
        await socket.SendAsync(Encoding.ASCII.GetBytes(new string('0', 64) + "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"));
        var received = 0;
        try { received = await socket.ReceiveAsync(new byte[100]).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (SocketException) { }
        Assert.Equal(0, received);
    }
}
