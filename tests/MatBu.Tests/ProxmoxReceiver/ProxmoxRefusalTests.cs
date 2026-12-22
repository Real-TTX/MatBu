using System.Net;
using System.Text;
using System.Text.Json;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;

namespace MatBu.Tests.ProxmoxReceiver;

/// <summary>What must not become a version, and what happens when something breaks off.</summary>
public sealed class ProxmoxRefusalTests
{
    private const int MiB = 1024 * 1024;
    private const int Block = ProxmoxTestClient.BlockLength;
    private static readonly byte[] Small = "Inhalt"u8.ToArray();

    private static async Task<RefusedException> RefusedAsync(Func<Task> action, string text, HttpStatusCode? status = null)
    {
        var refused = await Assert.ThrowsAsync<RefusedException>(action);
        Assert.Contains(text, refused.Text);
        if (status is not null) Assert.Equal(status, refused.Status);
        return refused;
    }

    // ---- Before the start ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_wrong_token_opens_nothing_and_has_to_wait()
    {
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { WrongTokenDelay = TimeSpan.FromMilliseconds(300) });
        var started = DateTime.UtcNow;
        await RefusedAsync(() => fixture.BackupAsync(token: ReceiverFixture.TokenId + ":falsch"), "Anmeldung abgelehnt", HttpStatusCode.Unauthorized);
        Assert.True(DateTime.UtcNow - started > TimeSpan.FromMilliseconds(280));
        await RefusedAsync(() => fixture.BackupAsync(token: ReceiverFixture.OtherToken, store: "store2"), "store2", HttpStatusCode.Forbidden);
        Assert.Empty(fixture.Opened);
    }

    [Fact]
    public async Task Who_guesses_with_many_connections_is_turned_away_at_once()
    {
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { WrongTokenDelay = TimeSpan.FromSeconds(1) });
        using var guessing = fixture.Api("x@pbs!y:z");
        var answers = await Task.WhenAll(Enumerable.Range(0, 60).Select(async _ => (await guessing.GetAsync("version")).StatusCode));
        Assert.Contains(HttpStatusCode.TooManyRequests, answers);
        Assert.InRange(answers.Count(status => status == HttpStatusCode.Unauthorized), 1, 60 - 1);
        // Meanwhile the right token is not affected.
        using var right = fixture.Api();
        Assert.Equal(HttpStatusCode.OK, (await right.GetAsync("version")).StatusCode);
    }

    [Fact]
    public async Task The_time_of_a_backup_must_fit()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await RefusedAsync(() => fixture.BackupAsync(time: fixture.Now + 3700), "Uhr des Proxmox-Hosts stimmt nicht");
        await RefusedAsync(() => fixture.BackupAsync(time: 0), "Uhr des Proxmox-Hosts stimmt nicht");
        var (time, _) = await fixture.SaveDiskAsync(RepositoryFixture.Random(1000, 1));
        await RefusedAsync(() => fixture.BackupAsync(time: time), "gibt es schon eine Sicherung vom");
        await RefusedAsync(() => fixture.BackupAsync(time: time - 1), "gibt es schon eine Sicherung vom");
        // Another guest has its own times; a clock that is a few minutes ahead is normal.
        await (await fixture.BackupAsync("101", time: time - 1)).DisposeAsync();
        await (await fixture.BackupAsync(time: fixture.Now + 300)).DisposeAsync();
        await fixture.WaitForEndAsync();
        // Somebody has to hear of it: Proxmox may have been started by its own schedule.
        Assert.Equal(4, fixture.Reports.Count(report => report.Error?.Contains("trägt die Zeit") == true));
    }

    [Fact]
    public async Task A_guest_belongs_to_the_token_that_saved_it_first()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await fixture.SaveDiskAsync(RepositoryFixture.Random(1000, 1));
        fixture.Repository.Clock.Advance(TimeSpan.FromHours(1));
        await RefusedAsync(() => fixture.BackupAsync(token: ReceiverFixture.OtherToken), "gehören zum Token 'matbu@pbs!pve1'", HttpStatusCode.Forbidden);
        await (await fixture.BackupAsync("101", token: ReceiverFixture.OtherToken)).DisposeAsync();
    }

    [Fact]
    public async Task One_backup_of_a_guest_at_a_time()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using (var first = await fixture.BackupAsync())
        {
            await RefusedAsync(() => fixture.BackupAsync(time: fixture.Now + 1), "läuft bereits eine Sicherung");
            await using var other = await fixture.BackupAsync("101");
            await first.SendFileAsync("qemu-server.conf.blob", Small);
            await first.FinishAsync();
            // The next one may begin as soon as this one is complete, even while its connection is still open.
            fixture.Repository.Clock.Advance(TimeSpan.FromMinutes(1));
            await using var next = await fixture.BackupAsync();
            Assert.NotNull(await next.PreviousTimeAsync());
        }
    }

    [Fact]
    public async Task A_repository_that_does_not_open_holds_up_the_guest_only_for_a_moment()
    {
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { StartTimeout = TimeSpan.FromMilliseconds(300) });
        var awake = new TaskCompletionSource();
        fixture.Asleep = awake.Task;
        await RefusedAsync(() => fixture.BackupAsync().WaitAsync(TimeSpan.FromSeconds(5)), "antwortet gerade nicht", HttpStatusCode.ServiceUnavailable);
        Assert.Contains("antwortet gerade nicht", (await fixture.NextReportAsync()).Error);
        // The session that comes too late is closed again and does not block the guest.
        awake.SetResult();
        for (var attempt = 0; ; attempt++)
            try { await fixture.SaveDiskAsync(RepositoryFixture.Random(1000, 1)); break; }
            catch (RefusedException) when (attempt < 20) { await Task.Delay(20); }
    }

    [Fact]
    public async Task A_token_that_is_renewed_while_the_repository_opens_begins_nothing()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var awake = new TaskCompletionSource();
        fixture.Asleep = awake.Task;
        var starting = fixture.BackupAsync();
        while (fixture.Opened.IsEmpty) await Task.Delay(10);
        fixture.IsRevoked = true;
        awake.SetResult();
        await RefusedAsync(() => starting, "geändert oder gelöscht", HttpStatusCode.Unauthorized);
        Assert.Contains("geändert oder gelöscht", (await fixture.NextReportAsync()).Error);
    }

    [Fact]
    public async Task Strange_names_and_namespaces_are_refused()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await RefusedAsync(() => fixture.BackupAsync("..%2F..%2Fetc"), "keine gültige Kennung");
        await RefusedAsync(() => fixture.BackupAsync(type: "disk"), "keine bekannte Art");
        await RefusedAsync(() => fixture.BackupAsync(more: "&ns=cluster1"), "Namespaces");
        await RefusedAsync(() => fixture.BackupAsync(more: "&crypt-mode=encrypt"), "Verschlüsselte Proxmox-Sicherungen");
        await using var client = await fixture.BackupAsync();
        await RefusedAsync(() => client.CreateFixedAsync("..%2Fx.fidx", 1000), "kein gültiger Name");
        await RefusedAsync(() => client.CreateFixedAsync("disk.didx", 1000), "muss auf .fidx enden");
        await RefusedAsync(() => client.CreateFixedAsync("disk.fidx", 0), "unzulässige Größe");
        await RefusedAsync(() => client.CreateFixedAsync("disk.fidx", 1L << 60), "unzulässige Größe");
        await client.CreateFixedAsync("disk.fidx", 1000);
        await RefusedAsync(() => client.CreateFixedAsync("disk.fidx", 1000), "gibt es in dieser Sicherung schon");
    }

    [Fact]
    public async Task A_client_that_does_not_upgrade_gets_an_answer()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        using var api = fixture.Api();
        var answer = await api.GetAsync($"backup?store=store1&backup-type=vm&backup-id=1&backup-time={fixture.Now}");
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Contains("proxmox-backup-protocol-v1", await answer.Content.ReadAsStringAsync());
        Assert.Empty(fixture.Opened);
    }

    // ---- During the backup --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_encrypted_block_ends_the_backup_with_the_reason()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using (var client = await fixture.BackupAsync())
        {
            var writer = await client.CreateFixedAsync("disk.fidx", 1000);
            var block = RepositoryFixture.Random(1000, 1);
            await RefusedAsync(() => client.SendBlockAsync("fixed", writer, block, ProxmoxTestClient.Blob(block, false, Convert.FromHexString("7b6785be222d4cf0"))), "Bitte im Storage den Schlüssel entfernen");
        }
        Assert.Contains("Verschlüsselte Proxmox-Sicherungen", (await fixture.NextReportAsync()).Error);

        // Not a block but only the list says so.
        fixture.Repository.Clock.Advance(TimeSpan.FromMinutes(1));
        await using (var client = await fixture.BackupAsync())
        {
            client.AddFile("disk.fidx", 1000, new string('a', 64), "encrypt");
            await RefusedAsync(() => client.SendManifestAsync(), "Verschlüsselte Proxmox-Sicherungen");
            await RefusedAsync(() => client.CommitAsync(), "index.json");
        }
        Assert.Contains("Verschlüsselte Proxmox-Sicherungen", (await fixture.NextReportAsync()).Error);
        Assert.Empty(await fixture.Repository.VersionsAsync());
    }

    [Fact]
    public async Task Blocks_that_are_not_what_they_claim_are_refused()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using var client = await fixture.BackupAsync();
        var writer = await client.CreateFixedAsync("disk.fidx", Block);
        var block = RepositoryFixture.Random(Block, 1);
        var blob = ProxmoxTestClient.Blob(block);
        // More than the first four, so that both ways of storing are used.
        for (var round = 0; round < 3; round++)
        {
            await RefusedAsync(() => client.SendBlockAsync("fixed", writer, block, digest: new string('0', 63) + "1"), "");
            await RefusedAsync(() => client.SendBlockAsync("fixed", writer, block, size: Block - 1), "");
            await RefusedAsync(() => client.SendBlockAsync("fixed", writer, block, [.. blob[..^1], (byte)(blob[^1] ^ 1)]), "");
        }
        await RefusedAsync(() => client.SendBlockAsync("fixed", writer, new byte[5 * MiB], size: 5 * MiB), "unzulässige Größe");
        await RefusedAsync(() => client.SendBlockAsync("fixed", 99, block), "Nummer 99");
        await RefusedAsync(() => client.SendBlockAsync("dynamic", writer, block), "Nummer");
        await RefusedAsync(() => client.AppendAsync("fixed", writer, (ProxmoxTestClient.Hex(block), 0)), "weder übertragen noch aus der vorigen");
        await client.SendBlockAsync("fixed", writer, block, blob);
        await RefusedAsync(() => client.AppendAsync("fixed", writer, (ProxmoxTestClient.Hex(block), Block)), "liegt nicht in");
        await RefusedAsync(() => client.AppendAsync("fixed", writer, (ProxmoxTestClient.Hex(block), 5)), "liegt nicht in");
    }

    [Fact]
    public async Task Knowing_the_digest_of_a_block_of_another_guest_does_not_help()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = RepositoryFixture.Random(Block, 1);
        await fixture.SaveDiskAsync(disk);
        await using var client = await fixture.BackupAsync("666");
        var writer = await client.CreateFixedAsync("disk.fidx", Block);
        await RefusedAsync(() => client.AppendAsync("fixed", writer, (ProxmoxTestClient.Hex(disk), 0)), "weder übertragen noch aus der vorigen");
    }

    [Fact]
    public async Task An_index_is_only_closed_when_number_size_and_checksum_are_right()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using var client = await fixture.BackupAsync();
        var (one, two) = (RepositoryFixture.Random(Block, 1), RepositoryFixture.Random(100, 2));
        var writer = await client.CreateFixedAsync("disk.fidx", Block + 100);
        await client.SendBlockAsync("fixed", writer, one);
        await client.SendBlockAsync("fixed", writer, two);
        var (first, second) = (ProxmoxTestClient.Hex(one), ProxmoxTestClient.Hex(two));
        var checksum = ProxmoxTestClient.Hex(Convert.FromHexString(first + second));
        await client.AppendAsync("fixed", writer, (first, 0));
        await RefusedAsync(() => client.CloseAsync("fixed", writer, 1, Block + 100, checksum), "fehlt");
        // The short block may only be the last one.
        await client.AppendAsync("fixed", writer, (first, Block));
        await RefusedAsync(() => client.CloseAsync("fixed", writer, 2, Block + 100, checksum), "falsche Länge");
        await client.AppendAsync("fixed", writer, (second, Block));
        await RefusedAsync(() => client.CloseAsync("fixed", writer, 2, Block + 100, checksum), "nennt 2");
        await RefusedAsync(() => client.CloseAsync("fixed", writer, 3, Block, checksum), "nennt am Ende");
        await RefusedAsync(() => client.CloseAsync("fixed", writer, 3, Block + 100, new string('0', 64)), "Prüfsumme");
        await client.SendManifestAsync();
        await RefusedAsync(() => client.CommitAsync(), "wurde nicht abgeschlossen");
        await client.CloseAsync("fixed", writer, 3, Block + 100, checksum);
        await RefusedAsync(() => client.CloseAsync("fixed", writer, 3, Block + 100, checksum), "gibt es nicht");

        writer = await client.CreateDynamicAsync("root.didx");
        await client.SendBlockAsync("dynamic", writer, two);
        await client.AppendAsync("dynamic", writer, (second, 0));
        await RefusedAsync(() => client.AppendAsync("dynamic", writer, (second, 50)), "folgt der Block bei 50 nicht");
        await RefusedAsync(() => client.CloseAsync("dynamic", writer, 1, 99, checksum), "nennt 99");
        await RefusedAsync(() => client.CloseAsync("dynamic", writer, 1, 100, checksum), "Prüfsumme");
    }

    [Fact]
    public async Task Only_a_backup_with_everything_its_list_names_is_completed()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using (var client = await fixture.BackupAsync())
        {
            await RefusedAsync(() => client.CommitAsync(), "index.json");
            await client.SendManifestAsync();
            await RefusedAsync(() => client.CommitAsync(), "kein Archiv");
        }
        fixture.Repository.Clock.Advance(TimeSpan.FromMinutes(1));
        await using (var client = await fixture.BackupAsync())
        {
            await client.SendFileAsync("a.conf.blob", Small);
            await RefusedAsync(() => client.SendManifestAsync(JsonSerializer.SerializeToUtf8Bytes(new { files = Array.Empty<object>() })), "ungültig");
            await RefusedAsync(() => client.SendManifestAsync(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(client.Manifest()).Replace("\"100\"", "\"200\""))), "anderen Sicherung");
            client.AddFile("disk.fidx", 1000, new string('a', 64));
            await client.SendManifestAsync();
            await RefusedAsync(() => client.CommitAsync(), "nennt 'disk.fidx'");
        }
        Assert.NotNull((await fixture.NextReportAsync()).Error);
        Assert.NotNull((await fixture.NextReportAsync()).Error);
        Assert.Empty(await fixture.Repository.VersionsAsync());
    }

    [Fact]
    public async Task A_disk_only_builds_on_the_index_it_names()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = RepositoryFixture.Random(2 * Block, 1);
        await using (var first = await fixture.BackupAsync()) await RefusedAsync(() => first.CreateFixedAsync("drive-scsi0.img.fidx", disk.Length, new string('a', 64)), "keine unbeschädigte vorige Sicherung");
        await fixture.WaitForEndAsync();
        await fixture.SaveDiskAsync(disk);
        fixture.Repository.Clock.Advance(TimeSpan.FromMinutes(1));
        await using var client = await fixture.BackupAsync();
        var checksum = Convert.ToHexStringLower((await client.PreviousAsync("drive-scsi0.img.fidx")).AsSpan(32, 32));
        await RefusedAsync(() => client.CreateFixedAsync("drive-scsi0.img.fidx", disk.Length, new string('a', 64)), "nicht die, auf der");
        await RefusedAsync(() => client.CreateFixedAsync("drive-scsi0.img.fidx", disk.Length + 1, checksum), "andere Größe");
        // Without having asked for it, it is read from the repository.
        await client.CreateFixedAsync("drive-scsi0.img.fidx", disk.Length, checksum);
    }

    // ---- When something ends early ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cut_connection_leaves_no_version_and_the_guest_free()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = RepositoryFixture.Random(3 * Block, 1);
        await using (var client = await fixture.BackupAsync())
        {
            await client.SendFileAsync("qemu-server.conf.blob", Small);
            await client.SendDiskAsync("drive-scsi0.img.fidx", disk);
            await client.SendManifestAsync();
        }
        var report = await fixture.NextReportAsync();
        Assert.Null(report.Snapshot);
        Assert.Contains("bevor die Sicherung fertig war", report.Error);
        Assert.Empty(await fixture.Repository.VersionsAsync());
        await fixture.WaitForEndAsync();
        Assert.Empty(Directory.GetFiles(fixture.TempFolder, "*.tmp"));
        // The same guest again, at once.
        await fixture.SaveDiskAsync(disk);
        Assert.Single(await fixture.Repository.VersionsAsync());
    }

    [Fact]
    public async Task A_connection_cut_in_the_middle_of_a_block_ends_the_session()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var client = await fixture.BackupAsync();
        var writer = await client.CreateFixedAsync("disk.fidx", 100 * Block);
        var sending = Enumerable.Range(0, 20).Select(index => client.SendBlockAsync("fixed", writer, RepositoryFixture.Random(Block, index))).ToArray();
        await Task.WhenAny(sending);
        await client.DisposeAsync();
        await Task.WhenAll(sending.Select(task => task.ContinueWith(_ => { })));
        Assert.Equal("Der Proxmox-Host hat die Verbindung beendet, bevor die Sicherung fertig war.", (await fixture.NextReportAsync()).Error);
        await fixture.WaitForEndAsync();
        await (await fixture.BackupAsync()).DisposeAsync();
    }

    /// <summary>A NAS that is gone: nothing that is stored comes back, and it does not even listen to being cancelled.</summary>
    private sealed class HangingSession(IRepositorySession inner, Func<bool> hangs) : ForwardingSession(inner)
    {
        public override async Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken)
        {
            if (hangs()) await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return await base.PutAsync(chunks, cancellationToken);
        }
    }

    [Fact]
    public async Task A_target_that_hangs_ends_the_session_instead_of_freezing_the_guest()
    {
        var hangs = false;
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { StallTimeout = TimeSpan.FromMilliseconds(600), MemoryLimit = 32 * MiB });
        fixture.Wrap = (session, _) => new HangingSession(session, () => hangs);
        await using var client = await fixture.BackupAsync();
        var writer = await client.CreateFixedAsync("disk.fidx", 100 * Block);
        hangs = true;
        var started = DateTime.UtcNow;
        // The first four are answered although the target hangs: until then the file system of the guest stands still.
        for (var index = 0; index < 4; index++) await client.SendBlockAsync("fixed", writer, RepositoryFixture.Random(Block, index)).WaitAsync(TimeSpan.FromSeconds(5));
        await client.SendFileAsync("qemu-server.conf.blob", Small).WaitAsync(TimeSpan.FromSeconds(5));
        var refused = await Task.WhenAll(Enumerable.Range(10, 12).Select(async index => await Record.ExceptionAsync(() => client.SendBlockAsync("fixed", writer, RepositoryFixture.Random(Block, index)))));
        Assert.All(refused, Assert.NotNull);
        Assert.Contains(refused, exception => exception is RefusedException answer && answer.Text.Contains("nichts mehr angenommen"));
        var report = await fixture.NextReportAsync();
        Assert.Contains("nichts mehr angenommen", report.Error);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
        // Its memory is free again as soon as nobody holds it, and the same guest may try again.
        await fixture.WaitForEndAsync();
        hangs = false;
        await fixture.SaveDiskAsync(RepositoryFixture.Random(Block, 1), id: "101");
    }

    [Fact]
    public async Task A_client_that_dies_in_the_middle_of_its_blocks_does_not_take_the_others_with_it()
    {
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { StallTimeout = TimeSpan.FromMilliseconds(300), ReceiveTimeout = TimeSpan.FromMilliseconds(1500), MemoryLimit = 32 * MiB });
        await using var dead = await fixture.BackupAsync("666");
        var writer = await dead.CreateFixedAsync("disk.fidx", 100 * Block);
        // Everything it can get: the four blocks at the start, those with memory, and some that wait for it.
        var never = new TaskCompletionSource();
        var sending = Enumerable.Range(0, 12).Select(index => Record.ExceptionAsync(() => dead.SendSlowlyAsync(writer, RepositoryFixture.Random(Block, index), never.Task))).ToArray();
        await Task.Delay(100);
        await fixture.SaveDiskAsync(RepositoryFixture.Random(10 * Block, 50));
        var reports = new[] { await fixture.NextReportAsync(), await fixture.NextReportAsync() }.ToDictionary(report => report.Guest);
        Assert.NotNull(reports["vm/100"].Snapshot);
        // Its own fault and not that of the target.
        Assert.Equal("Der Proxmox-Host hat mitten in einem Block aufgehört zu senden.", reports["vm/666"].Error);
        never.SetResult();
        await Task.WhenAll(sending);
    }

    [Fact]
    public async Task A_slow_line_is_no_target_that_hangs()
    {
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { StallTimeout = TimeSpan.FromMilliseconds(200), MemoryLimit = 16 * MiB });
        await using var client = await fixture.BackupAsync();
        var writer = await client.CreateFixedAsync("disk.fidx", 100 * Block);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(index => client.SendSlowlyAsync(writer, RepositoryFixture.Random(Block, index), Task.Delay(700))));
    }

    [Fact]
    public async Task A_guest_that_writes_nothing_is_no_target_that_hangs()
    {
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { StallTimeout = TimeSpan.FromMilliseconds(100) });
        await using var client = await fixture.BackupAsync();
        await client.SendFileAsync("a.conf.blob", Small);
        // Longer than the web server needs to look after its connections (once a second): with a wrong limit it would close one on which nothing happens.
        await Task.Delay(2500);
        await client.FinishAsync();
        Assert.Single(await fixture.Repository.VersionsAsync());
    }

    private sealed class FailingSession(IRepositorySession inner, int good) : ForwardingSession(inner)
    {
        private int _count;
        public override Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _count) > good ? throw new RepositoryException("Das Ziel ist voll.") : base.PutAsync(chunks, cancellationToken);
    }

    [Theory]
    [InlineData(0), InlineData(5)]
    public async Task An_error_of_the_target_reaches_the_proxmox_host_even_when_the_block_was_already_answered(int good)
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        fixture.Wrap = (session, _) => new FailingSession(session, good);
        await using (var client = await fixture.BackupAsync())
        {
            var failed = await Record.ExceptionAsync(async () =>
            {
                await client.SendDiskAsync("disk.fidx", RepositoryFixture.Random(8 * Block, 1));
                await client.FinishAsync();
            });
            Assert.NotNull(failed);
        }
        var report = await fixture.NextReportAsync();
        Assert.Null(report.Snapshot);
        Assert.Equal("Das Ziel ist voll.", report.Error);
        Assert.Empty(await fixture.Repository.VersionsAsync());
    }

    private sealed class SlowCommitSession(IRepositorySession inner, TaskCompletionSource started, Task release) : ForwardingSession(inner)
    {
        public override async Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken)
        {
            started.SetResult();
            await release;
            return await base.CommitAsync(snapshot, cancellationToken);
        }
    }

    [Fact]
    public async Task A_connection_that_breaks_during_the_commit_still_gives_the_version()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        TaskCompletionSource started = new(), release = new();
        fixture.Wrap = (session, _) => new SlowCommitSession(session, started, release.Task);
        var client = await fixture.BackupAsync();
        await client.SendFileAsync("a.conf.blob", Small);
        var finish = client.FinishAsync();
        await started.Task;
        await client.DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => finish);
        await Task.Delay(100);
        release.SetResult();
        // It is complete and lies there; to call it failed would be wrong, and to forget it as well.
        Assert.NotNull((await fixture.NextReportAsync()).Snapshot);
        Assert.Single(await fixture.Repository.VersionsAsync());
    }

    private sealed class LostSession(IRepositorySession inner) : ForwardingSession(inner)
    {
        public override Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken) => throw new RepositorySessionLostException("Die Sitzung ist abgelaufen.");
    }

    [Fact]
    public async Task A_failed_commit_is_an_error_at_the_proxmox_host()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        fixture.Wrap = (session, _) => new LostSession(session);
        await using var client = await fixture.BackupAsync();
        await client.SendFileAsync("a.conf.blob", Small);
        await RefusedAsync(() => client.FinishAsync(), "Die Sitzung ist abgelaufen.", HttpStatusCode.InternalServerError);
        await RefusedAsync(() => client.CommitAsync(), "bereits abgeschlossen");
        await client.DisposeAsync();
        Assert.Equal("Die Sitzung ist abgelaufen.", (await fixture.NextReportAsync()).Error);
    }
}
