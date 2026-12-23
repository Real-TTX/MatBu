using System.Net;
using System.Net.Sockets;
using System.Text;
using MatBu.Api;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services.Repository;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>
/// A Primary on a real port and Secondaries that only make outgoing requests to it: repositories at the Primary, behind a Secondary, and both at once, over lines
/// that break, lose answers, are slow or dead.
/// </summary>
public sealed class RepositoryRelayTests : IAsyncLifetime
{
    private const int MiB = 1024 * 1024;
    private const long SiteA = 2, SiteB = 3;
    private const string TokenA = "token-of-site-a-4711", TokenB = "token-of-site-b-0815";

    /// <summary>The times of the running program, shortened.</summary>
    private static readonly RepositoryConnectionOptions Fast = new()
    {
        AnswerWithin = TimeSpan.FromMilliseconds(200),
        PollWait = TimeSpan.FromMilliseconds(250),
        StallTimeout = TimeSpan.FromSeconds(3),
        Patience = TimeSpan.FromSeconds(20),
        FirstRetryDelay = TimeSpan.FromMilliseconds(10),
        LongestRetryDelay = TimeSpan.FromMilliseconds(100),
        AliveInterval = TimeSpan.FromMilliseconds(100),
        CallSilence = TimeSpan.FromSeconds(1),
        ReplacedAfter = TimeSpan.FromMilliseconds(700),
        OpenPatience = TimeSpan.FromSeconds(5),
        CloseWithin = TimeSpan.FromSeconds(2),
        UnsupportedPause = TimeSpan.FromMilliseconds(100)
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-relay-" + Guid.NewGuid().ToString("N"));
    private readonly CapturingLogger _log = new();
    private readonly List<ServiceProvider> _clients = [];
    private RepositoryFixture _fixture = null!;
    private Primary _primary = null!;

    public async Task InitializeAsync()
    {
        _fixture = await RepositoryFixture.CreateAsync();
        _primary = await Primary.StartAsync(_root, Fast, _log);
    }

    public async Task DisposeAsync()
    {
        await _primary.DisposeAsync();
        await _fixture.DisposeAsync();
        foreach (var client in _clients) await client.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static Dictionary<string, byte[]> Files(int seed = 1) => new()
    {
        ["groß.bin"] = RepositoryFixture.Random(9 * MiB, seed),
        ["leer.txt"] = [],
        ["ordner/klein.txt"] = "Hallo"u8.ToArray(),
        ["ordner/nullen.bin"] = new byte[6 * MiB]
    };

    private static void AssertSame(IReadOnlyDictionary<string, byte[]> expected, IReadOnlyDictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, content) in expected) Assert.True(content.AsSpan().SequenceEqual(actual[path]), path);
    }

    // ---- A repository at the Primary -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Secondary_backs_up_into_a_repository_at_the_Primary_and_restores_from_it()
    {
        var first = await BackUpAsync("run-1", Files(1));
        var second = await BackUpAsync("run-2", Files(2));
        AssertSame(Files(1), await _fixture.ReadAsync(first.Id));

        await using var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Read));
        AssertSame(Files(2), await RestoreAsync(session, second.Id));
        Assert.Equal(2, (await session.ListSnapshotsAsync("task/a", default)).Count);
        await session.DisposeAsync();
        Assert.Equal(0, _primary.Registry.Count);
        Assert.Equal(0, _fixture.Engine.SessionCount);

        // The next run learns what the last one left behind.
        await using var next = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, run: "run-3"));
        Assert.Equal((second.Id, true, _fixture.Engine.RepositoryId), (next.Info.Parent?.Id, next.Info.ParentIntact, next.Info.RepositoryId));
    }

    [Fact]
    public async Task A_request_that_arrives_twice_is_carried_out_once()
    {
        var hook = new HookTransport { Before = (operation, _) => Task.Delay(operation == "put" ? 100 : 0) };
        var session = await RegisterAsync(SessionPurpose.Backup, hook: hook);
        using var client = RawClient(TokenA);
        var chunk = ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(2 * MiB, 3));
        var id = Guid.NewGuid();
        var both = await Task.WhenAll(SendAsync(client, session, "put", id, RepositoryWire.EncodeRecords([chunk])), SendAsync(client, session, "put", id, RepositoryWire.EncodeRecords([chunk])));
        Assert.All(both, answer => Assert.Equal((HttpStatusCode.OK, "ok"), (answer.Code, answer.State)));
        // Half an answer later, only with the id: the same answer (2 MiB were new), and the block did not have to travel again.
        var repeated = await SendAsync(client, session, "put", id, [], isRepeat: true);
        Assert.Equal((HttpStatusCode.OK, (long)chunk.Data.Length), (repeated.Code, RepositoryWire.DecodePutAnswer(repeated.Body)));
        Assert.Equal(1, hook.Count("put"));

        // One that never arrived: the Secondary has to send all of it.
        Assert.Equal((HttpStatusCode.Conflict, "unknown"), await StateAsync(client, session, "put", Guid.NewGuid(), [], isRepeat: true));
        // Blocks are remembered only until they were delivered.
        var read = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, session, "read", read, RepositoryWire.EncodeIds([chunk.Id], 0, 1))).Code);
        await WaitAsync(async () => (await SendAsync(client, session, "read", read, [], isRepeat: true)).Code == HttpStatusCode.Conflict);
        // The same id for something else, and a request without one.
        Assert.IsType<InvalidDataException>(RepositoryWire.DecodeError((await SendAsync(client, session, "flush", id, [])).Body));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync($"sessions/{session}/flush", null)).StatusCode);
    }

    [Fact]
    public async Task A_line_that_dies_within_a_block_ends_the_request_without_an_error_of_the_web_server()
    {
        await RestartAsync(Fast with { StallTimeout = TimeSpan.FromMilliseconds(300) });
        var session = await RegisterAsync(SessionPurpose.Backup);
        using var line = new TcpClient();
        await line.ConnectAsync(IPAddress.Loopback, _primary.Port);
        var stream = line.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /api/secondary/repository/v1/sessions/{session}/put HTTP/1.1\r\nHost: primary\r\n{RepositoryHeaders.Token}: {TokenA}\r\n{RepositoryHeaders.Request}: {Guid.NewGuid()}\r\nContent-Length: 1000\r\n\r\nabc"));

        // Closed, because nothing can follow the rest of the block on this connection.
        var answer = new byte[4096];
        try { while (await stream.ReadAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(20)) > 0) { } }
        catch (IOException) { }
        Assert.DoesNotContain(_log.Lines, text => text.StartsWith("Error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_answer_that_gets_lost_repeats_neither_the_work_nor_the_transfer()
    {
        var hook = new HookTransport();
        var line = new Line();
        var lost = new HashSet<string>();
        line.Fault = path => lost.Add(path) && (path.EndsWith("/put", StringComparison.Ordinal) || path.EndsWith("/commit", StringComparison.Ordinal)) ? Fault.LoseAnswer : Fault.None;
        var files = new Dictionary<string, byte[]> { ["eins.bin"] = RepositoryFixture.Random(900_000, 1) };
        await using var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, hook: hook), line);
        var version = await RepositoryFixture.SaveAsync(session, files, "task/a", "run-1");
        AssertSame(files, await _fixture.ReadAsync(version.Id));
        Assert.Equal(2, line.Faults);
        Assert.Equal(1, hook.Count("commit"));
        Assert.Equal(line.Requests.Count(request => request.EndsWith("/put", StringComparison.Ordinal)) - 1, hook.Count("put"));
        // The block travelled once, although its answer was lost.
        Assert.InRange(line.SentBytes, 900_000, 1_200_000);
        Assert.Single(_fixture.SnapshotFiles());
    }

    [Fact]
    public async Task A_line_that_breaks_all_the_time_costs_only_time()
    {
        var line = new Line();
        line.FailEvery(4);
        var hook = new HookTransport();
        await using (var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, hook: hook), line))
        {
            var version = await SaveInParallelAsync(session, Files(), "task/a", "run-1");
            AssertSame(Files(), await RestoreAsync(session, version.Id));
            AssertSame(Files(), await _fixture.ReadAsync(version.Id));
        }
        Assert.True(line.Faults > 3, $"{line.Faults} faults");
        Assert.Equal(1, hook.Count("commit"));
    }

    [Fact]
    public async Task An_operation_that_takes_long_is_answered_in_between_and_runs_once()
    {
        var hook = new HookTransport { Before = (operation, token) => operation is "commit" or "read" ? Task.Delay(700, token) : Task.CompletedTask };
        var line = new Line();
        await using var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, hook: hook), line);
        var version = await RepositoryFixture.SaveAsync(session, new Dictionary<string, byte[]> { ["a.txt"] = "Hallo"u8.ToArray() }, "task/a", "run-1");
        Assert.Equal(version.Id, Assert.Single(await _fixture.VersionsAsync()).Id);
        Assert.Equal(1, hook.Count("commit"));
        Assert.InRange(line.Requests.Count(request => request.EndsWith("/commit", StringComparison.Ordinal)), 3, 6);
        Assert.InRange(line.Codes.Count(code => code == HttpStatusCode.Accepted), 2, 5);
        var document = await session.GetSnapshotAsync(version.Id, default);
        Assert.Single(await session.ReadAsync([document!.Manifest[0].Id], default));
        Assert.Equal(1, hook.Count("read"));
    }

    [Fact]
    public async Task Only_the_Secondary_a_session_was_opened_for_may_use_it_and_only_for_what_it_was_opened()
    {
        var id = await RegisterAsync(SessionPurpose.Backup);
        var foreign = await Assert.ThrowsAsync<RepositoryException>(() => ConnectAsync(id, token: TokenB));
        Assert.Contains("anderen Secondary", foreign.Message);
        using (var other = RawClient(TokenB)) Assert.Equal((HttpStatusCode.Forbidden, "error"), await StateAsync(other, id, "flush", Guid.NewGuid(), []));
        using (var nobody = RawClient("falsch")) Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(nobody, id, "flush", Guid.NewGuid(), [])).Code);
        await Assert.ThrowsAsync<RepositoryException>(() => ConnectAsync(id, token: "falsch"));
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => ConnectAsync(Guid.NewGuid().ToString("N")));

        // Whoever writes backups cannot delete old ones, however they ask for it.
        var kept = await _fixture.SaveAsync(Files(), "task/kept");
        await using var session = await ConnectAsync(id);
        await Assert.ThrowsAsync<RepositoryException>(() => session.DeleteSnapshotsAsync([kept.Id], default));
        await Assert.ThrowsAsync<RepositoryException>(() => session.MarkSnapshotAsync(kept.Id, null, false, default));
        await Assert.ThrowsAsync<RepositoryException>(() => session.MaintainAsync(new MaintenanceRequest { FreeNow = true, Cleanup = true }, default));
        using var client = RawClient(TokenA);
        Assert.IsType<RepositoryException>(RepositoryWire.DecodeError((await SendAsync(client, id, "open", Guid.NewGuid(), "{}"u8.ToArray())).Body));
        Assert.Single(await _fixture.VersionsAsync());
        await using var reader = await ConnectAsync(await RegisterAsync(SessionPurpose.Read));
        await Assert.ThrowsAsync<RepositoryException>(() => reader.PutAsync([ChunkCodec.Encode(ChunkKind.Data, new byte[10])], default));
        await using var manager = await ConnectAsync(await RegisterAsync(SessionPurpose.Manage));
        Assert.Equal(1, await manager.DeleteSnapshotsAsync([kept.Id], default));
    }

    [Fact]
    public async Task A_body_of_32_MiB_is_accepted_and_a_longer_one_is_not()
    {
        var id = await RegisterAsync(SessionPurpose.Backup);
        using var client = RawClient(TokenA);
        var chunks = Enumerable.Range(0, 2).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(16 * MiB - 48, number))).ToList();
        var body = RepositoryWire.EncodeRecords(chunks);
        Assert.Equal(32 * MiB, body.Length);
        Assert.Equal((HttpStatusCode.OK, "ok"), await StateAsync(client, id, "put", Guid.NewGuid(), body));
        await using var session = await ConnectAsync(id);
        Assert.DoesNotContain(true, await session.MissingAsync([.. chunks.Select(chunk => chunk.Id)], default));

        // Refused for what its head says; whether the answer still arrives while the body is being sent is up to the line.
        try { Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(client, id, "put", Guid.NewGuid(), new byte[32 * MiB + 1])).Code); }
        catch (HttpRequestException) { }
        try { Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(client, id, "put", Guid.NewGuid(), new byte[34 * MiB])).Code); }
        catch (HttpRequestException) { }
        await session.KeepAliveAsync(default);
    }

    [Fact]
    public async Task A_slow_line_takes_its_time_and_the_pieces_become_smaller()
    {
        // So slow that a block takes twice as long as the limit for a line on which nothing moves (2 Mbit/s and four large requests at once: 134 and 120 seconds),
        // and as the limit of Kestrel (see Primary).
        await RestartAsync(Fast with { StallTimeout = TimeSpan.FromMilliseconds(600), PutTime = TimeSpan.FromMilliseconds(75) });
        var line = new Line { BytesPerSecond = 3 * MiB / 2 };
        var options = Fast with { StallTimeout = TimeSpan.FromMilliseconds(600), PutTime = TimeSpan.FromMilliseconds(75) };
        await using var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup), line, options: options);
        var transport = Assert.IsType<PrimaryRepositoryTransport>(((RemoteRepositorySession)session).Transport);
        var chunks = Enumerable.Range(0, 3).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(4 * MiB, number))).ToList();
        var started = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(chunks.Select(chunk => session.PutAsync([chunk], default)));
        Assert.True(started.Elapsed > TimeSpan.FromMilliseconds(1200), $"{started.Elapsed}");
        Assert.Equal(0, line.Faults);
        Assert.Equal(3, line.Requests.Count(request => request.EndsWith("/put", StringComparison.Ordinal)));
        Assert.True(transport.PreferredPutLength < MiB, $"{transport.PreferredPutLength}");
        // Now many small blocks fit into one request, and it stays short.
        var before = line.Requests.Count;
        await session.PutAsync([.. Enumerable.Range(0, 40).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(64 * 1024, 100 + number)))], default);
        Assert.InRange(line.Requests.Count - before, 2, 40);
        line.AnswerBytesPerSecond = 3 * MiB;
        var read = await session.ReadAsync([.. chunks.Select(chunk => chunk.Id)], default);
        Assert.Equal(chunks[0].Data.ToArray(), read[0].Data.ToArray());
        Assert.Equal(chunks[1].Data.ToArray(), read[1].Data.ToArray());
        Assert.Equal(0, line.Faults);
        Assert.Single(line.Requests, request => request.EndsWith("/read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_redirect_does_not_take_the_token_somewhere_else()
    {
        var line = new Line { Fault = _ => Fault.Redirect };
        var error = await Assert.ThrowsAsync<RepositoryException>(() => ConnectAsync("x", line));
        Assert.Contains("leitet", error.Message);
        // The same with the handler that would follow it.
        var client = Client(new Line());
        await using var primary = await Primary.StartAsync(_root + "-redirect", Fast, _log, redirectTo: _primary.Address);
        try
        {
            var transport = new PrimaryRepositoryTransport(client, primary.Address, TokenA, await RegisterAsync(SessionPurpose.Backup), _log, Fast);
            Assert.Contains("leitet", (await Assert.ThrowsAsync<RepositoryException>(() => transport.InvokeAsync("keepalive", default, default))).Message);
        }
        finally
        {
            await primary.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(_root + "-redirect", recursive: true);
        }
    }

    [Fact]
    public async Task A_line_on_which_nothing_moves_ends_with_an_error_and_not_with_waiting()
    {
        // Accepts connections and is silent, like a server whose cable was pulled.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var options = Fast with { StallTimeout = TimeSpan.FromMilliseconds(200), Patience = TimeSpan.FromMilliseconds(500) };
        var address = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";
        var transport = new PrimaryRepositoryTransport(Client(new Line()), address, TokenA, Guid.NewGuid().ToString("N"), _log, options);
        var error = await Assert.ThrowsAsync<RepositoryException>(() => transport.InvokeAsync("put", new byte[3 * MiB], default).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("unterbrochen", error.Message);
        Assert.True(transport.PreferredPutLength < MiB);

        // Closing does not wait for it either.
        var session = new RemoteRepositorySession(transport, new SessionInfo(), options with { CloseWithin = TimeSpan.FromMilliseconds(100) });
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        using var cancelled = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.InvokeAsync("flush", default, cancelled.Token).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task An_answer_of_something_in_between_is_not_taken_for_one_of_MatBu()
    {
        var line = new Line();
        var count = 0;
        line.Fault = path => path.EndsWith("/flush", StringComparison.Ordinal) && ++count <= 3 ? (Fault)((int)Fault.LoginPage + count - 1) : Fault.None;
        var hook = new HookTransport();
        await using var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, hook: hook), line);
        await session.FlushAsync(default);
        Assert.Equal(3, line.Faults);
        Assert.Equal(1, hook.Count("flush"));
    }

    [Fact]
    public async Task After_a_restart_of_the_Primary_the_session_is_lost_and_a_new_one_continues()
    {
        var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, run: "run-1"));
        var data = Files()["groß.bin"];
        var chunks = RepositoryFixture.Cut(data).Select(part => ChunkCodec.Encode(ChunkKind.Data, part)).ToList();
        await session.PutAsync(chunks, default);
        await session.FlushAsync(default);

        var restart = RestartAsync(Fast);
        await Assert.ThrowsAsync<RepositorySessionLostException>(async () =>
        {
            while (true) await session.KeepAliveAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        });
        await restart;
        await session.DisposeAsync();
        await _fixture.ReopenAsync();

        await using var next = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, run: "run-1"));
        Assert.DoesNotContain(true, await next.MissingAsync([.. chunks.Select(chunk => chunk.Id)], default));
        AssertSame(Files(), await _fixture.ReadAsync((await RepositoryFixture.SaveAsync(next, Files(), "task/a", "run-1")).Id));
    }

    [Fact]
    public async Task A_session_nobody_uses_is_closed_and_one_that_is_kept_alive_is_not()
    {
        var options = Fast with { SessionIdle = TimeSpan.FromMilliseconds(600) };
        await RestartAsync(options);
        var hook = new HookTransport { Before = (operation, token) => operation == "status" ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask };
        var forgotten = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, "task/forgotten", hook: hook));
        // Nobody waits for the answer to this any more; it does not keep the session open for ever.
        using (var given = new CancellationTokenSource(50)) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => forgotten.GetStatusAsync(given.Token));
        await using var used = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, "task/used"));
        await WaitAsync(async () =>
        {
            await used.KeepAliveAsync(default);
            return _fixture.Engine.SessionCount == 1;
        });
        Assert.Equal(1, _primary.Registry.Count);
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => forgotten.KeepAliveAsync(default));
        await used.KeepAliveAsync(default);
    }

    // ---- A repository behind a Secondary -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Primary_backs_up_into_a_repository_behind_a_Secondary_and_restores_from_it()
    {
        await using var site = StartSite();
        string id;
        await using (var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1"))
        {
            Assert.Equal(_fixture.Engine.RepositoryId, session.Info.RepositoryId);
            id = (await SaveInParallelAsync(session, Files(), "task/a", "run-1")).Id;
        }
        await WaitAsync(() => Task.FromResult(_fixture.Engine.SessionCount == 0 && site.Host.SessionCount == 0));
        AssertSame(Files(), await _fixture.ReadAsync(id));
        await using var reader = await OpenRelayedAsync(SessionPurpose.Manage);
        AssertSame(Files(), await RestoreAsync(reader, id));
        Assert.Equal(1, (await reader.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, default)).CheckedPacks > 0 ? 1 : 0);
        Assert.True(_primary.Relay.IsConnected(SiteB));
        Assert.False(_primary.Relay.IsConnected(SiteA));
        Assert.Equal(0, _primary.Relay.BufferedBytes);

        // What the repository says is wrong arrives as what it is.
        var damaged = await Assert.ThrowsAsync<RepositoryDamagedException>(() => reader.ReadAsync([ChunkId.Of("nicht da"u8)], default));
        Assert.Equal([ChunkId.Of("nicht da"u8)], damaged.Chunks);
        site.OpenError = new RepositoryNotFoundException("Das Repository ist nicht da. Ist die Freigabe eingehängt?");
        Assert.Contains("eingehängt", (await Assert.ThrowsAsync<RepositoryNotFoundException>(() => OpenRelayedAsync(SessionPurpose.Read))).Message);
    }

    [Fact]
    public async Task A_Secondary_that_disappears_in_the_middle_and_comes_back_continues()
    {
        var hook = new HookTransport();
        await using var site = StartSite(hook: hook);
        await using var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        var files = Files();
        var saving = SaveInParallelAsync(session, files, "task/a", "run-1");
        await WaitAsync(() => Task.FromResult(hook.Count("put") > 0));
        site.Line.IsDown = true;
        // Longer than a call may be silent.
        await Task.Delay(1500);
        Assert.False(saving.IsCompleted);
        site.Line.IsDown = false;
        AssertSame(files, await _fixture.ReadAsync((await saving.WaitAsync(TimeSpan.FromSeconds(30))).Id));
        Assert.Equal(1, hook.Count("commit"));
    }

    [Fact]
    public async Task Answers_and_calls_that_get_lost_between_Primary_and_Secondary_are_repeated()
    {
        await using var site = StartSite();
        site.Line.FailEvery(9);
        await using (var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1"))
        {
            var version = await SaveInParallelAsync(session, Files(), "task/a", "run-1").WaitAsync(TimeSpan.FromSeconds(60));
            AssertSame(Files(), await RestoreAsync(session, version.Id).WaitAsync(TimeSpan.FromSeconds(60)));
        }
        Assert.True(site.Line.Faults > 2, $"{site.Line.Faults} faults");
        Assert.Single(_fixture.SnapshotFiles());
        Assert.Equal(0, _primary.Relay.BufferedBytes);
    }

    [Fact]
    public async Task A_session_whose_opening_was_not_acknowledged_stays_open()
    {
        await using var site = StartSite();
        var answers = 0;
        site.Line.Fault = path => path.Contains("/calls/", StringComparison.Ordinal) && ++answers == 1 ? Fault.LoseAnswer : Fault.None;
        await using var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        await WaitAsync(() => Task.FromResult(answers > 1));
        await Task.Delay(100);
        await session.KeepAliveAsync(default);
        Assert.Equal((1, 1, 1), (site.Line.Faults, site.Host.SessionCount, _fixture.Engine.SessionCount));
    }

    [Fact]
    public async Task Blocks_that_arrive_slowly_at_the_Secondary_are_sent_once()
    {
        var hook = new HookTransport();
        await using var site = StartSite(hook: hook);
        await using var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        // A proxy takes the call off the Primary at once and passes it on for longer than a call may be silent.
        site.Line.IsProxied = true;
        site.Line.AnswerBytesPerSecond = 3 * MiB / 2;
        await session.PutAsync([ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(3 * MiB, 1))], default);
        Assert.Equal(1, hook.Count("put"));
        Assert.DoesNotContain(_log.Lines, line => line.Contains("handed out again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stopping_the_Primary_waits_for_no_Secondary()
    {
        await RestartAsync(Fast with { CloseWithin = TimeSpan.FromSeconds(60), StallTimeout = TimeSpan.FromSeconds(60) });
        var hook = new HookTransport { Before = (operation, token) => operation == "maintain" ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask };
        await using var site = StartSite(hook: hook);
        var session = await OpenRelayedAsync(SessionPurpose.Manage);
        _primary.Registry.Register(session, SiteA, SessionPurpose.Manage);
        var waiting = session.MaintainAsync(new MaintenanceRequest(), default);
        await WaitAsync(() => Task.FromResult(hook.Count("maintain") == 1));
        site.Line.IsDown = true;
        await _primary.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => waiting);
    }

    [Fact]
    public async Task A_long_operation_behind_a_Secondary_is_neither_given_up_nor_repeated()
    {
        var hook = new HookTransport { Before = (operation, token) => operation == "maintain" ? Task.Delay(1800, token) : Task.CompletedTask };
        await using var site = StartSite(hook: hook);
        await using var session = await OpenRelayedAsync(SessionPurpose.Manage);
        var maintaining = session.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, default);
        // More of them than the Secondary has polls: they must not keep the others waiting.
        var more = Enumerable.Range(0, 7).Select(_ => session.MaintainAsync(new MaintenanceRequest(), default)).ToList();
        await Task.Delay(300);
        await session.KeepAliveAsync(default).WaitAsync(TimeSpan.FromMilliseconds(1000));
        await maintaining;
        await Task.WhenAll(more);
        Assert.Equal(8, hook.Count("maintain"));
        Assert.DoesNotContain(_log.Lines, line => line.Contains("handed out again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_the_caller_cancels_ends_at_the_Secondary_too()
    {
        var ended = new TaskCompletionSource();
        var hook = new HookTransport
        {
            Before = async (operation, token) =>
            {
                if (operation != "maintain") return;
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { ended.SetResult(); }
            }
        };
        await using var site = StartSite(hook: hook);
        await using var session = await OpenRelayedAsync(SessionPurpose.Manage);
        using var cancel = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.MaintainAsync(new MaintenanceRequest(), cancel.Token));
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.KeepAliveAsync(default);
    }

    [Fact]
    public async Task A_Secondary_that_was_started_anew_has_lost_its_sessions()
    {
        await using var site = StartSite();
        var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        await site.Host.StopAsync();
        Assert.Equal(0, _fixture.Engine.SessionCount);
        await using var again = StartSite();
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => session.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(20)));
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => session.KeepAliveAsync(default).WaitAsync(TimeSpan.FromSeconds(1)));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await using var next = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        AssertSame(Files(), await _fixture.ReadAsync((await RepositoryFixture.SaveAsync(next, Files(), "task/a", "run-1")).Id));
    }

    [Fact]
    public async Task A_call_nobody_answers_is_handed_out_four_times_and_then_the_session_is_lost()
    {
        await RestartAsync(Fast with { CallSilence = TimeSpan.FromMilliseconds(150) });
        using var client = RawClient(TokenB);
        var opening = _primary.Relay.OpenAsync(SiteB, new SessionRequest { Purpose = SessionPurpose.Read }, "{}", default);
        var calls = new List<string>();
        while (!opening.IsCompleted && calls.Count < 10)
        {
            using var response = await client.PostAsync("next", null);
            if (response.StatusCode == HttpStatusCode.OK) calls.Add(response.Headers.GetValues("X-MatBu-Call").Single() + response.Headers.GetValues("X-MatBu-Operation").Single());
        }
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => opening);
        Assert.Equal(4, calls.Count);
        Assert.Single(calls.Distinct());
        // Too late: nobody waits for this answer.
        Assert.Equal(HttpStatusCode.Gone, (await client.PostAsync("calls/" + calls[0][..32], new ByteArrayContent([]))).StatusCode);
    }

    [Fact]
    public async Task Without_a_connected_Secondary_opening_ends_with_an_explanation()
    {
        await RestartAsync(Fast with { OpenPatience = TimeSpan.FromMilliseconds(300) });
        var error = await Assert.ThrowsAsync<RepositorySessionLostException>(() => OpenRelayedAsync(SessionPurpose.Read).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("nicht verbunden", error.Message);
        using var cancel = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _primary.Relay.OpenAsync(SiteB, new SessionRequest { Purpose = SessionPurpose.Read }, "{}", cancel.Token));
    }

    [Fact]
    public async Task Another_Secondary_can_neither_fetch_nor_answer_a_call()
    {
        var opening = _primary.Relay.OpenAsync(SiteB, new SessionRequest { Purpose = SessionPurpose.Read }, "{\"password\":\"geheim\"}", default);
        using var foreign = RawClient(TokenA);
        Assert.Equal(HttpStatusCode.NoContent, (await foreign.PostAsync("next", null)).StatusCode);
        using var own = RawClient(TokenB);
        using var response = await own.PostAsync("next", null);
        var call = response.Headers.GetValues("X-MatBu-Call").Single();
        Assert.Contains("geheim", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsync("calls/" + call, new ByteArrayContent("{}"u8.ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsync($"calls/{call}/alive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await own.PostAsync($"calls/{call}/alive", null)).StatusCode);
        Assert.False(opening.IsCompleted);
        Assert.Equal(HttpStatusCode.OK, (await own.PostAsync("calls/" + call, new ByteArrayContent("{\"repositoryId\":\"r1\"}"u8.ToArray()))).StatusCode);
        Assert.Equal("r1", (await opening).Info.RepositoryId);
        Assert.DoesNotContain(_log.Lines, line => line.Contains("geheim", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Requests_wait_in_memory_only_up_to_the_limit()
    {
        await using var site = StartSite();
        await using var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        site.Line.IsDown = true;
        var chunks = Enumerable.Range(0, 2).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(4 * MiB, number))).ToList();
        var transport = ((RemoteRepositorySession)session).Transport;
        var body = RepositoryWire.EncodeRecords(chunks);
        var puts = Enumerable.Range(0, 12).Select(_ => transport.InvokeAsync("put", body, default)).ToList();
        await Task.Delay(300);
        Assert.InRange(_primary.Relay.BufferedBytes, 24 * MiB, 48 * MiB);
        Assert.Equal(9, _primary.Relay.Requests.Waiting);
        // Whoever asks from outside is held back before its content is read.
        var id = _primary.Registry.Register(session, SiteA);
        using var client = RawClient(TokenA);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "busy"), await StateAsync(client, id, "put", Guid.NewGuid(), body));
        Assert.InRange(_primary.Relay.BufferedBytes, 24 * MiB, 48 * MiB);
        Assert.DoesNotContain(puts, put => put.IsCompleted);

        site.Line.IsDown = false;
        await Task.WhenAll(puts).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, _primary.Relay.BufferedBytes);
        Assert.DoesNotContain(true, await session.MissingAsync([.. chunks.Select(chunk => chunk.Id)], default));
    }

    [Fact]
    public async Task A_request_there_is_no_memory_for_is_sent_again_later()
    {
        await using var site = StartSite();
        await using var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        var registered = _primary.Registry.Find(_primary.Registry.Register(session, SiteA))!;
        var (state, operation, _) = await registered.InvokeAsync(Guid.NewGuid(), RepositoryWire.Put, isRepeat: false, 1000, _ => throw new OutOfMemoryException(), default);
        Assert.Equal((OperationState.Busy, null), (state, operation));
        Assert.Equal(0, _primary.Relay.BufferedBytes);
    }

    [Fact]
    public async Task Many_reads_and_writes_at_once_do_not_block_each_other()
    {
        await using var site = StartSite();
        await using var writer = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        await using var reader = await OpenRelayedAsync(SessionPurpose.Read);
        var chunks = Enumerable.Range(0, 4).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(3 * MiB, number))).ToList();
        await writer.PutAsync(chunks, default);
        var body = RepositoryWire.EncodeRecords(chunks, 0, 2);
        var transport = ((RemoteRepositorySession)writer).Transport;
        var ids = chunks.Select(chunk => chunk.Id).ToList();
        var work = Enumerable.Range(0, 12).Select(async _ => await transport.InvokeAsync("put", body, default)).Cast<Task>()
            .Concat(Enumerable.Range(0, 12).Select(async _ => Assert.Equal(chunks[0].Data.ToArray(), (await reader.ReadAsync(ids, default))[0].Data.ToArray())));
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task The_host_survives_restarts_of_the_Primary_and_closes_what_nobody_will_use_again()
    {
        await using var site = StartSite();
        var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        Assert.Equal(1, _fixture.Engine.SessionCount);
        await RestartAsync(Fast);
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => session.FlushAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => Task.FromResult(_fixture.Engine.SessionCount == 0 && site.Host.SessionCount == 0));

        await using var next = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        AssertSame(Files(), await _fixture.ReadAsync((await RepositoryFixture.SaveAsync(next, Files(), "task/a", "run-1")).Id));
        Assert.False(site.Host.Running.IsCompleted);
    }

    [Fact]
    public async Task The_host_closes_a_session_the_Primary_has_forgotten()
    {
        await using var site = StartSite(options: Fast with { SessionIdle = TimeSpan.FromMilliseconds(300) });
        await using var session = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        await WaitAsync(() => Task.FromResult(_fixture.Engine.SessionCount == 0));
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => session.KeepAliveAsync(default));
    }

    [Fact]
    public async Task A_Primary_that_does_not_know_repositories_yet_is_asked_again_until_it_does()
    {
        var port = _primary.Port;
        await _primary.DisposeAsync();
        await using (var old = await Primary.StartAsync(_root, Fast, _log, port, isOld: true))
        {
            await using var early = StartSite();
            await WaitAsync(() => Task.FromResult(early.Line.Requests.Count > 3));
            Assert.False(early.Host.Running.IsCompleted);
            Assert.All(early.Line.Codes, code => Assert.Equal(HttpStatusCode.NotFound, code));
            await old.DisposeAsync();
            _primary = await Primary.StartAsync(_root, Fast, _log, port);
            await using var session = await OpenRelayedAsync(SessionPurpose.Read);
            Assert.Equal(_fixture.Engine.RepositoryId, session.Info.RepositoryId);
        }
    }

    // ---- Both -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task One_Secondary_backs_up_into_the_repository_behind_another_one()
    {
        var hook = new HookTransport();
        await using var site = StartSite(hook: hook);
        var line = new Line();
        // Both lines break again and again.
        line.FailEvery(7);
        site.Line.FailEvery(11);
        var relayed = await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1");
        var id = _primary.Registry.Register(relayed, SiteA);
        SnapshotInfo version;
        await using (var session = await ConnectAsync(id, line))
        {
            Assert.Equal(_fixture.Engine.RepositoryId, session.Info.RepositoryId);
            version = await SaveInParallelAsync(session, Files(), "task/a", "run-1").WaitAsync(TimeSpan.FromSeconds(60));
            await Assert.ThrowsAsync<RepositoryException>(() => session.DeleteSnapshotsAsync([version.Id], default));
            var damaged = await Assert.ThrowsAsync<RepositoryDamagedException>(() => session.ReadAsync([ChunkId.Of("nicht da"u8)], default));
            Assert.Equal([ChunkId.Of("nicht da"u8)], damaged.Chunks);
        }
        await WaitAsync(() => Task.FromResult(_fixture.Engine.SessionCount == 0));
        AssertSame(Files(), await _fixture.ReadAsync(version.Id));
        Assert.Equal(1, hook.Count("commit"));
        Assert.True(line.Faults > 1 && site.Line.Faults > 1);

        await using var restore = await ConnectAsync(_primary.Registry.Register(await OpenRelayedAsync(SessionPurpose.Read), SiteA, SessionPurpose.Read), line);
        AssertSame(Files(), await RestoreAsync(restore, version.Id).WaitAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task When_the_Secondary_with_the_repository_is_gone_the_other_one_learns_that_its_session_is_lost()
    {
        await RestartAsync(Fast with { CallSilence = TimeSpan.FromMilliseconds(150), Patience = TimeSpan.FromMilliseconds(500) });
        await using var site = StartSite();
        await using var session = await ConnectAsync(_primary.Registry.Register(await OpenRelayedAsync(SessionPurpose.Backup, run: "run-1"), SiteA));
        await session.KeepAliveAsync(default);
        site.Line.IsDown = true;
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => session.KeepAliveAsync(default).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task Behind_a_Secondary_too_nobody_hears_of_the_blocks_of_somebody_else()
    {
        await using var site = StartSite();
        Task<IRepositorySession> OpenAs(string owner, SessionPurpose purpose, long limit = 0) => _primary.Relay.OpenAsync(SiteB, new SessionRequest
        {
            Purpose = purpose, Group = purpose == SessionPurpose.Backup ? "task/" + owner : "", RunId = purpose == SessionPurpose.Backup ? "run-" + owner : "", Owner = owner, OwnerLimit = limit
        }, "{\"target\":\"nas-b\"}", default);

        string id;
        await using (var anna = await OpenAs("anna", SessionPurpose.Backup)) id = (await RepositoryFixture.SaveAsync(anna, Files(), "task/anna", "run-anna")).Id;
        var block = ChunkId.Of(RepositoryFixture.Cut(Files().Values.MaxBy(content => content.Length)!).First().Span);
        await using (var ben = await OpenAs("ben", SessionPurpose.Backup, limit: 1))
        {
            Assert.True((await ben.MissingAsync([block], default))[0]);
            Assert.Null(await ben.GetSnapshotAsync(id, default));
            Assert.Empty(await ben.ListSnapshotsAsync(null, default));
            await Assert.ThrowsAnyAsync<RepositoryException>(() => ben.ReadAsync([block], default));
            // The limit arrives there as well.
            await Assert.ThrowsAnyAsync<RepositoryException>(() => RepositoryFixture.SaveAsync(ben, Files(), "task/ben", "run-ben"));
        }

        await using var reader = await OpenAs("anna", SessionPurpose.Read);
        Assert.True(reader.Info.OwnerBytes > 0);
        AssertSame(Files(), await RestoreAsync(reader, id));
    }

    [Fact]
    public async Task Tokens_and_what_names_the_target_appear_in_no_log_and_no_message()
    {
        await using var site = StartSite();
        site.Line.FailEvery(5);
        var line = new Line();
        line.FailEvery(5);
        var relayed = await _primary.Relay.OpenAsync(SiteB, new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "run-1" }, "{\"password\":\"Start12345\"}", default);
        await using (var session = await ConnectAsync(_primary.Registry.Register(relayed, SiteA), line))
            await RepositoryFixture.SaveAsync(session, new Dictionary<string, byte[]> { ["a.txt"] = "Hallo"u8.ToArray() }, "task/a", "run-1");
        var messages = new List<string> { (await Assert.ThrowsAsync<RepositorySessionLostException>(() => ConnectAsync("gibt-es-nicht"))).ToString() };
        await _primary.DisposeAsync();
        var gone = new PrimaryRepositoryTransport(Client(new Line()), _primary.Address, TokenA, "x", _log, Fast with { Patience = TimeSpan.FromMilliseconds(50) });
        messages.Add((await Assert.ThrowsAsync<RepositoryException>(() => gone.InvokeAsync("flush", default, default))).ToString());
        await Task.Delay(100);
        messages.AddRange(_log.Lines);
        Assert.True(messages.Count > 20, $"{messages.Count} lines");
        Assert.All(messages, message =>
        {
            Assert.DoesNotContain(TokenA, message);
            Assert.DoesNotContain(TokenB, message);
            Assert.DoesNotContain("Start12345", message);
        });
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------------------

    private async Task RestartAsync(RepositoryConnectionOptions options)
    {
        var port = _primary.Port;
        await _primary.DisposeAsync();
        _primary = await Primary.StartAsync(_root, options, _log, port);
    }

    private async Task<string> RegisterAsync(SessionPurpose purpose, string group = "task/a", string run = "run-1", HookTransport? hook = null)
    {
        var local = await _fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = purpose, Group = group, RunId = run }, default);
        if (hook is null) return _primary.Registry.Register(local, SiteA, purpose);
        hook.Inner = new LocalRepositoryTransport(local);
        return _primary.Registry.Register(hook, SiteA, local.Info, purpose);
    }

    private Task<IRepositorySession> ConnectAsync(string sessionId, Line? line = null, string token = TokenA, RepositoryConnectionOptions? options = null) =>
        PrimaryRepositoryTransport.OpenAsync(Client(line ?? new Line()), _primary.Address, token, sessionId, _log, default, options ?? Fast);

    private async Task<SnapshotInfo> BackUpAsync(string run, Dictionary<string, byte[]> files)
    {
        await using var session = await ConnectAsync(await RegisterAsync(SessionPurpose.Backup, run: run));
        return await RepositoryFixture.SaveAsync(session, files, "task/a", run);
    }

    private Task<IRepositorySession> OpenRelayedAsync(SessionPurpose purpose, string run = "") =>
        _primary.Relay.OpenAsync(SiteB, new SessionRequest { Purpose = purpose, Group = purpose == SessionPurpose.Backup ? "task/a" : "", RunId = run }, "{\"target\":\"nas-b\"}", default);

    private Site StartSite(HookTransport? hook = null, RepositoryConnectionOptions? options = null) => new(this, hook, options ?? Fast);

    /// <summary>The HTTP client of the running program, with a line in between that a test can disturb.</summary>
    private HttpClient Client(Line line)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_log));
        services.AddRepositoryConnection();
        services.AddHttpClient(PrimaryRepositoryTransport.ClientName).AddHttpMessageHandler(() => new LineHandler(line));
        var provider = services.BuildServiceProvider();
        _clients.Add(provider);
        return provider.GetRequiredService<IHttpClientFactory>().CreateClient(PrimaryRepositoryTransport.ClientName);
    }

    private HttpClient RawClient(string token)
    {
        var client = new HttpClient { BaseAddress = new Uri(_primary.Address + "/api/secondary/repository/v1/") };
        client.DefaultRequestHeaders.Add("X-MatBu-Instance-Token", token);
        return client;
    }

    private static async Task<(HttpStatusCode Code, string State, byte[] Body)> SendAsync(HttpClient client, string session, string operation, Guid id, byte[] body, bool isRepeat = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"sessions/{session}/{operation}") { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-MatBu-Request", id.ToString("N"));
        if (isRepeat) request.Headers.Add("X-MatBu-Repeat", "1");
        using var response = await client.SendAsync(request);
        return (response.StatusCode, response.Headers.TryGetValues("X-MatBu-Status", out var state) ? state.Single() : "", await response.Content.ReadAsByteArrayAsync());
    }

    private static async Task<(HttpStatusCode, string)> StateAsync(HttpClient client, string session, string operation, Guid id, byte[] body, bool isRepeat = false)
    {
        var (code, state, _) = await SendAsync(client, session, operation, id, body, isRepeat);
        return (code, state);
    }

    /// <summary>A backup as the source does it: several blocks on their way at once.</summary>
    private static async Task<SnapshotInfo> SaveInParallelAsync(IRepositorySession session, Dictionary<string, byte[]> files, string group, string run)
    {
        var parts = files.Values.SelectMany(RepositoryFixture.Cut).Select(part => ChunkCodec.Encode(ChunkKind.Data, part)).DistinctBy(chunk => chunk.Id).ToList();
        var missing = await session.MissingAsync([.. parts.Select(chunk => chunk.Id)], default);
        await Parallel.ForEachAsync(parts.Where((_, index) => missing[index]), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (chunk, token) => await session.PutAsync([chunk], token));
        await session.FlushAsync(default);
        return await RepositoryFixture.SaveAsync(session, files, group, run);
    }

    private static async Task<Dictionary<string, byte[]>> RestoreAsync(IRepositorySession session, string id)
    {
        var snapshot = await session.GetSnapshotAsync(id, default) ?? throw new InvalidOperationException("No such version.");
        var reader = new RepositoryReader(session);
        var files = new Dictionary<string, byte[]>();
        await foreach (var entry in reader.EntriesAsync(snapshot.Manifest))
        {
            using var content = new MemoryStream();
            await foreach (var part in reader.ReadFileAsync(entry)) content.Write(part.Span);
            files[entry.Path] = content.ToArray();
        }
        return files;
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        for (var waited = 0; waited < 400; waited++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        Assert.Fail("It did not happen within 10 seconds.");
    }

    /// <summary>A Primary with the endpoints and the store of the real one, whose Secondaries are site A and site B.</summary>
    private sealed class Primary : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private bool _stopped;

        public int Port { get; private set; }
        public string Address => $"http://127.0.0.1:{Port}";
        public RepositorySessionRegistry Registry => _app.Services.GetRequiredService<RepositorySessionRegistry>();
        public RepositoryRelay Relay => _app.Services.GetRequiredService<RepositoryRelay>();

        public static async Task<Primary> StartAsync(string root, RepositoryConnectionOptions options, CapturingLogger log, int port = 0, bool isOld = false, string? redirectTo = null)
        {
            Directory.CreateDirectory(root);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            // Kestrel ends requests that are slower than this. For blocks it must not.
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MinRequestBodyDataRate = kestrel.Limits.MinResponseDataRate = new MinDataRate(100 * MiB, TimeSpan.FromSeconds(1.01)));
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(log);
            Environment.SetEnvironmentVariable("MATBU_DATA_PATH", Path.Combine(root, "primary"));
            try { builder.Services.AddSingleton(new PersistentStore(builder.Environment)); }
            finally { Environment.SetEnvironmentVariable("MATBU_DATA_PATH", null); }
            builder.Services.AddSingleton(options);
            builder.Services.AddRepositoryConnection();
            var primary = new Primary { _app = builder.Build() };
            var store = primary._app.Services.GetRequiredService<PersistentStore>();
            store.Update(data =>
            {
                foreach (var (id, name, token) in new[] { (SiteA, "Standort A", TokenA), (SiteB, "Standort B", TokenB) })
                {
                    if (data.Instances.Any(instance => instance.Id == id)) continue;
                    data.Instances.Add(new MatBuInstance { Id = id, Name = name, Role = InstanceRole.Secondary, Enabled = true });
                    store.SetInstanceToken(data, id, token);
                }
            });
            if (redirectTo is not null) primary._app.MapFallback(context =>
            {
                context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
                context.Response.Headers.Location = redirectTo + context.Request.Path;
                return Task.CompletedTask;
            });
            else if (!isOld) primary._app.MapRepositoryApi();
            await primary._app.StartAsync();
            primary.Port = new Uri(primary._app.Urls.Single()).Port;
            return primary;
        }

        public async ValueTask DisposeAsync()
        {
            if (_stopped) return;
            _stopped = true;
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    /// <summary>Site B: a Secondary that has the repository of the fixture.</summary>
    private sealed class Site : IAsyncDisposable
    {
        public Line Line { get; } = new();
        public Exception? OpenError { get; set; }
        public RunningHost Host { get; }

        public Site(RepositoryRelayTests test, HookTransport? hook, RepositoryConnectionOptions options)
        {
            var client = new RepositoryHostClient(test.Client(Line), test._primary.Address, TokenB, test._log, options);
            Host = new RunningHost(client, async (_, request, token) =>
            {
                if (OpenError is not null) throw OpenError;
                var session = await test._fixture.Engine.OpenSessionAsync(request, token);
                if (hook is null) return session;
                hook.Inner = new LocalRepositoryTransport(session);
                return new RemoteRepositorySession(hook, session.Info);
            });
        }

        public ValueTask DisposeAsync() => new(Host.StopAsync());
    }

    private sealed class RunningHost
    {
        private readonly RepositoryHostClient _client;
        private readonly CancellationTokenSource _stop = new();

        public RunningHost(RepositoryHostClient client, Func<string, SessionRequest, CancellationToken, Task<IRepositorySession>> open)
        {
            _client = client;
            Running = client.RunAsync(open, _stop.Token);
        }

        public Task Running { get; }
        public int SessionCount => _client.SessionCount;

        /// <summary>Must end by itself and never with an error.</summary>
        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await Running.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    /// <summary>Counts what is really carried out, and holds it up.</summary>
    private sealed class HookTransport : IRepositoryTransport
    {
        private readonly List<string> _operations = [];
        public IRepositoryTransport Inner { get; set; } = null!;
        public Func<string, CancellationToken, Task> Before { get; set; } = (_, _) => Task.CompletedTask;

        public int Count(string operation)
        {
            lock (_operations) return _operations.Count(item => item == operation);
        }

        public async Task<byte[]> InvokeAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            lock (_operations) _operations.Add(operation);
            await Before(operation, cancellationToken);
            return await Inner.InvokeAsync(operation, body, cancellationToken);
        }

        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }

    private enum Fault { None, Break, LoseAnswer, LoginPage, BadGateway, TooManyRequests, Redirect }

    /// <summary>The line between a Secondary and the Primary.</summary>
    private sealed class Line
    {
        private readonly List<string> _requests = [];
        private readonly List<HttpStatusCode> _codes = [];
        private long _sent;
        private int _faults;
        private int _count;

        public Func<string, Fault> Fault { get; set; } = _ => RepositoryRelayTests.Fault.None;
        public volatile bool IsDown;
        /// <summary>For each request; 0 = as fast as it goes.</summary>
        public int BytesPerSecond { get; init; }
        public int AnswerBytesPerSecond { get; set; }
        /// <summary>Something in between takes the whole answer from the Primary before it passes it on.</summary>
        public bool IsProxied { get; set; }
        public IReadOnlyList<string> Requests { get { lock (_requests) return [.. _requests]; } }
        public IReadOnlyList<HttpStatusCode> Codes { get { lock (_codes) return [.. _codes]; } }
        public long SentBytes => Interlocked.Read(ref _sent);
        public int Faults => _faults;

        /// <summary>Every n-th request breaks: in turn before the Primary has seen it and after it has done the work.</summary>
        public void FailEvery(int number) => Fault = _ =>
        {
            var count = Interlocked.Increment(ref _count);
            return count % number != 0 ? RepositoryRelayTests.Fault.None : count / number % 2 == 0 ? RepositoryRelayTests.Fault.LoseAnswer : RepositoryRelayTests.Fault.Break;
        };

        public Fault Next(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_requests) _requests.Add(path);
            Interlocked.Add(ref _sent, request.Content?.Headers.ContentLength ?? 0);
            var fault = Fault(path);
            if (fault != RepositoryRelayTests.Fault.None) Interlocked.Increment(ref _faults);
            return fault;
        }

        public void Answered(HttpStatusCode code)
        {
            lock (_codes) _codes.Add(code);
        }
    }

    private sealed class LineHandler(Line line) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (line.IsDown) throw new HttpRequestException("line is down");
            var fault = line.Next(request);
            switch (fault)
            {
                case Fault.Break: throw new HttpRequestException("line broke");
                case Fault.LoginPage: return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Bitte anmelden</html>") };
                case Fault.BadGateway: return new HttpResponseMessage(HttpStatusCode.BadGateway);
                case Fault.TooManyRequests: return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                case Fault.Redirect: return new HttpResponseMessage(HttpStatusCode.PermanentRedirect);
            }
            if (line.BytesPerSecond > 0 && request.Content is { } content) request.Content = new SlowContent(content, line.BytesPerSecond);
            var response = await base.SendAsync(request, cancellationToken);
            line.Answered(response.StatusCode);
            // The cable is pulled while the answer is on its way.
            if (line.IsDown || fault == Fault.LoseAnswer)
            {
                // "After the work": everything the Primary wanted to say has been said.
                if (fault == Fault.LoseAnswer) await response.Content.LoadIntoBufferAsync(cancellationToken);
                response.Dispose();
                throw new HttpRequestException("the answer got lost");
            }
            if (line.IsProxied) await response.Content.LoadIntoBufferAsync(cancellationToken);
            if (line.AnswerBytesPerSecond > 0 && response.Content.Headers.ContentLength is > 0 and var length)
            {
                var slow = new StreamContent(new SlowStream(await response.Content.ReadAsStreamAsync(cancellationToken), line.AnswerBytesPerSecond));
                slow.Headers.ContentLength = length;
                response.Content = slow;
            }
            return response;
        }
    }

    private sealed class SlowContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly int _bytesPerSecond;

        public SlowContent(HttpContent inner, int bytesPerSecond)
        {
            _inner = inner;
            _bytesPerSecond = bytesPerSecond;
            foreach (var (name, values) in inner.Headers) Headers.TryAddWithoutValidation(name, values);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _inner.CopyToAsync(new SlowStream(stream, _bytesPerSecond));

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return true;
        }
    }

    private sealed class SlowStream(Stream inner, int bytesPerSecond) : Stream
    {
        private readonly System.Diagnostics.Stopwatch _time = System.Diagnostics.Stopwatch.StartNew();
        private long _moved;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await WaitAsync(buffer.Length, cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
            await inner.FlushAsync(cancellationToken);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, 16 * 1024)], cancellationToken);
            await WaitAsync(read, cancellationToken);
            return read;
        }

        private async Task WaitAsync(int length, CancellationToken cancellationToken)
        {
            _moved += length;
            var ahead = TimeSpan.FromSeconds((double)_moved / bytesPerSecond) - _time.Elapsed;
            if (ahead > TimeSpan.FromMilliseconds(5)) await Task.Delay(ahead, cancellationToken);
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }
}
