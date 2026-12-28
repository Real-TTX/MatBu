using System.Buffers.Binary;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>The operations as bytes: everything arrives as it was sent, errors as what they are, and nothing that comes in is believed.</summary>
public sealed class RepositoryWireTests
{
    private const int MiB = 1024 * 1024;

    /// <summary>What a line does to a session, without a line: requests and answers become bytes, errors as well.</summary>
    private sealed class WireTransport(IRepositorySession session) : IRepositoryTransport
    {
        public List<(string Operation, int Length)> Requests { get; } = [];
        public Func<string, ReadOnlyMemory<byte>, byte[]?>? Answer { get; set; }

        public async Task<byte[]> InvokeAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add((operation, body.Length));
            if (Answer?.Invoke(operation, body) is { } prepared) return prepared;
            // The buffer is used again at once, as a line would do.
            var buffer = body.ToArray();
            try { return await RepositoryWire.HandleAsync(session, operation, buffer, cancellationToken); }
            catch (Exception exception) { throw RepositoryWire.DecodeError(RepositoryWire.EncodeError(exception, NullLogger.Instance, operation)); }
            finally { Array.Fill(buffer, (byte)0xEE); }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(RemoteRepositorySession Session, WireTransport Transport)> OpenAsync(RepositoryFixture fixture, SessionPurpose purpose, string group = "", string run = "")
    {
        var local = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = purpose, Group = group, RunId = run }, default);
        var transport = new WireTransport(local);
        return (new RemoteRepositorySession(transport, local.Info), transport);
    }

    [Fact]
    public async Task Every_operation_does_over_the_wire_what_it_does_directly()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var files = new Dictionary<string, byte[]> { ["groß.bin"] = RepositoryFixture.Random(9 * MiB, 1), ["leer.txt"] = [], ["ordner/klein.txt"] = "Hallo"u8.ToArray(), ["ordner/nullen.bin"] = new byte[3 * MiB] };
        SnapshotInfo version;
        await using (var writer = (await OpenAsync(fixture, SessionPurpose.Backup, "task/a", "run-1")).Session)
        {
            await writer.KeepAliveAsync(default);
            version = await RepositoryFixture.SaveAsync(writer, files, "task/a", "run-1");
            await writer.FlushAsync(default);
            // The same commit again: the version it has already made.
            Assert.Equal(version, await writer.CommitAsync(new SnapshotDocument { Group = "task/a", RunId = "run-1" }, default));
        }
        // The buffers of the requests were overwritten, so the store must have made its own copies.
        Assert.Equal(files["groß.bin"], (await fixture.ReadAsync(version.Id))["groß.bin"]);

        var second = await fixture.SaveAsync(files, "task/b");
        await using var manager = (await OpenAsync(fixture, SessionPurpose.Manage)).Session;
        await using var direct = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);

        var document = await manager.GetSnapshotAsync(version.Id, default);
        Assert.Equal(RepositoryJson.ToBytes((await direct.GetSnapshotAsync(version.Id, default))!), RepositoryJson.ToBytes(document!));
        Assert.Null(await manager.GetSnapshotAsync("gibt es nicht", default));
        var reader = new RepositoryReader(manager);
        foreach (var (path, content) in files)
        {
            using var read = new MemoryStream();
            await foreach (var part in reader.ReadFileAsync((await reader.FindAsync(document!.Manifest, path, default))!)) read.Write(part.Span);
            Assert.True(content.AsSpan().SequenceEqual(read.ToArray()), path);
        }

        await manager.MarkSnapshotAsync(version.Id, "vor dem Umzug „alt“", true, default);
        await manager.MarkSnapshotAsync(version.Id, null, null, default);
        Assert.Equal(await direct.ListSnapshotsAsync(null, default), await manager.ListSnapshotsAsync(null, default));
        var listed = Assert.Single(await manager.ListSnapshotsAsync("task/a", default));
        Assert.Equal(("vor dem Umzug „alt“", true), (listed.Notes, listed.Protected));

        var state = await manager.GetStatusAsync(default);
        Assert.True(state.FreeBytes > 0);
        // Others write to the same disk between the two questions.
        var there = await direct.GetStatusAsync(default);
        Assert.Equal(there.OwnerBytes, state.OwnerBytes);
        Assert.Equal(there with { FreeBytes = state.FreeBytes, OwnerBytes = state.OwnerBytes }, state);
        Assert.Equal(1, await manager.DeleteSnapshotsAsync([second.Id], default));
        Assert.Equal([second.Id], await manager.ListDeletedSnapshotsAsync(default));
        var result = await manager.MaintainAsync(new MaintenanceRequest { Retention = new Dictionary<string, RetentionRule> { ["task/a"] = new(30, 1) { Hold = true } }, Cleanup = true, CheckPart = 1 }, default);
        Assert.True(result.CheckedPacks > 0);
        Assert.Equal(0, result.DamagedPacks);
    }

    [Fact]
    public async Task Closing_ends_the_session_on_the_other_side()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var (session, _) = await OpenAsync(fixture, SessionPurpose.Backup, "task/a", "run-1");
        Assert.Equal(1, fixture.Engine.SessionCount);
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Equal(0, fixture.Engine.SessionCount);
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => session.KeepAliveAsync(default));
    }

    [Fact]
    public async Task Errors_arrive_as_what_they_are()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var (session, _) = await OpenAsync(fixture, SessionPurpose.Backup, "task/a", "run-1");
        var missing = ChunkId.Of("nicht da"u8);
        var damaged = await Assert.ThrowsAsync<RepositoryDamagedException>(() => session.ReadAsync([missing], default));
        Assert.Equal([missing], damaged.Chunks);
        damaged = await Assert.ThrowsAsync<RepositoryDamagedException>(() => session.CommitAsync(new SnapshotDocument { Group = "task/a", Manifest = [new ManifestRef { Id = missing }] }, default));
        Assert.Equal([missing], damaged.Chunks);

        // A block whose content is not what its name says.
        var good = ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(1000, 5));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.PutAsync([good with { Id = missing }], default));
        Assert.True((await session.MissingAsync([missing], default))[0]);
    }

    [Theory]
    [InlineData(typeof(RepositoryException))]
    [InlineData(typeof(RepositoryOwnershipException))]
    [InlineData(typeof(RepositoryNotFoundException))]
    [InlineData(typeof(RepositoryDamagedException))]
    [InlineData(typeof(RepositoryFullException))]
    [InlineData(typeof(RepositorySessionLostException))]
    [InlineData(typeof(InvalidDataException))]
    public void An_error_keeps_its_type_and_its_message(Type type)
    {
        const string message = "Das Ziel „NAS“ ist voll: noch 4,1 GB";
        var error = (Exception)(type == typeof(InvalidDataException) || type == typeof(RepositoryOwnershipException) || type == typeof(RepositoryNotFoundException) || type == typeof(RepositoryFullException)
            ? Activator.CreateInstance(type, message)!
            : Activator.CreateInstance(type, message, null)!);
        var arrived = RepositoryWire.DecodeError(RepositoryWire.EncodeError(error, NullLogger.Instance, "put"));
        Assert.IsType(type, arrived);
        Assert.Equal(message, arrived.Message);
    }

    [Fact]
    public void A_foreign_error_is_logged_where_it_happened_and_arrives_without_details()
    {
        var log = new CapturingLogger();
        var arrived = RepositoryWire.DecodeError(RepositoryWire.EncodeError(new InvalidOperationException("password=geheim"), log, "put"));
        Assert.IsType<RepositoryException>(arrived);
        Assert.DoesNotContain("geheim", arrived.Message);
        Assert.Contains("password=geheim", Assert.Single(log.Lines));
        // The Primary has to learn which key the repository asks for.
        Assert.Equal(("Der Schlüssel passt nicht.", "abc"), RepositoryWire.DecodeError(RepositoryWire.EncodeError(new RepositoryKeyException("Der Schlüssel passt nicht.", "abc"), log, "open")) is RepositoryKeyException key ? (key.Message, key.KeyId) : default);
        Assert.IsType<RepositorySessionLostException>(RepositoryWire.DecodeError(RepositoryWire.EncodeError(new OperationCanceledException(), log, "put")));
        Assert.IsType<RepositoryException>(RepositoryWire.DecodeError("<html>502</html>"u8));
    }

    [Fact]
    public async Task Requests_are_split_into_what_the_line_can_take()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var (session, transport) = await OpenAsync(fixture, SessionPurpose.Backup, "task/a", "run-1");
        var known = ChunkCodec.Encode(ChunkKind.Data, "schon da"u8.ToArray());
        await session.PutAsync([known], default);
        var ids = Enumerable.Range(0, 10_000).Select(number => number == 9_500 ? known.Id : ChunkId.Of(BitConverter.GetBytes(number))).ToList();
        var missing = await session.MissingAsync(ids, default);
        Assert.Equal(10_000, missing.Length);
        Assert.Equal([9_500], Enumerable.Range(0, 10_000).Where(index => !missing[index]));
        Assert.Equal(3, transport.Requests.Count(request => request.Operation == "missing"));
        Assert.All(transport.Requests, request => Assert.True(request.Length <= 4 + 4096 * 32));
        Assert.Empty(await session.MissingAsync([], default));

        transport.Requests.Clear();
        var chunks = Enumerable.Range(0, 12).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(3 * MiB, number))).ToList();
        Assert.Equal(12L * 3 * MiB, await session.PutAsync(chunks, default));
        Assert.Equal(4, transport.Requests.Count);
        Assert.All(transport.Requests, request => Assert.InRange(request.Length, 1, 8 * MiB + 3 * MiB + 48));

        transport.Requests.Clear();
        var small = Enumerable.Range(0, 5000).Select(number => ChunkCodec.Encode(ChunkKind.Data, BitConverter.GetBytes(number))).ToList();
        await session.PutAsync(small, default);
        Assert.Equal(2, transport.Requests.Count);
        var read = await session.ReadAsync([.. small.Select(chunk => chunk.Id)], default);
        Assert.Equal(256, read.Count);
        // About 8 MiB at a time; the caller asks for the rest.
        Assert.Equal(2, (await session.ReadAsync([.. chunks.Select(chunk => chunk.Id)], default)).Count);
        Assert.Empty(await session.ReadAsync([], default));
        await session.FlushAsync(default);
    }

    [Fact]
    public async Task An_answer_that_does_not_fit_the_question_is_refused()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var (session, transport) = await OpenAsync(fixture, SessionPurpose.Read);
        var one = ChunkCodec.Encode(ChunkKind.Data, "eins"u8.ToArray());
        var two = ChunkCodec.Encode(ChunkKind.Data, "zwei"u8.ToArray());
        transport.Answer = (operation, _) => operation switch { "missing" => new byte[2], "read" => RepositoryWire.EncodeRecords([two]), "commit" => "{}"u8.ToArray(), _ => [] };
        await Assert.ThrowsAsync<InvalidDataException>(() => session.MissingAsync([one.Id], default));
        await Assert.ThrowsAsync<RepositoryException>(() => session.ReadAsync([one.Id], default));
        await Assert.ThrowsAsync<RepositoryException>(() => session.CommitAsync(new SnapshotDocument(), default));
        transport.Answer = (_, _) => [];
        await Assert.ThrowsAsync<RepositoryException>(() => session.ReadAsync([one.Id], default));
        await Assert.ThrowsAnyAsync<Exception>(() => session.CommitAsync(new SnapshotDocument(), default));
        await Assert.ThrowsAnyAsync<Exception>(() => session.GetStatusAsync(default));
        transport.Answer = (_, _) => RepositoryWire.EncodeRecords([one, two]);
        await Assert.ThrowsAsync<RepositoryException>(() => session.ReadAsync([one.Id], default));
    }

    public static TheoryData<string, byte[]> HostileBodies()
    {
        static byte[] Count(uint count, int length)
        {
            var body = new byte[4 + length];
            BinaryPrimitives.WriteUInt32LittleEndian(body, count);
            return body;
        }

        static byte[] Record(Action<byte[]> change, int data = 100)
        {
            var body = new byte[PackFormat.RecordHeaderLength + data];
            PackFormat.WriteRecordHeader(body, new StoredChunk(default, ChunkKind.Data, ChunkEncoding.Raw, data, new byte[data]));
            change(body);
            return body;
        }

        var tooMany = new byte[(RepositoryWire.MaximumRecords + 1) * PackFormat.RecordHeaderLength];
        for (var index = 0; index <= RepositoryWire.MaximumRecords; index++) PackFormat.WriteRecordHeader(tooMany.AsSpan(index * PackFormat.RecordHeaderLength), new StoredChunk(default, ChunkKind.Data, ChunkEncoding.Raw, 0, default));
        return new TheoryData<string, byte[]>
        {
            { "missing", [] },
            { "missing", [1, 0] },
            { "missing", Count(uint.MaxValue, 0) },
            { "missing", Count(uint.MaxValue, 32) },
            { "missing", Count(0x0800_0001, 32) }, // 32 bytes each: exactly one more than 2^32 bytes
            { "missing", Count(2, 32) },
            { "missing", Count(1, 33) },
            { "missing", Count(4097, 4097 * 32) },
            { "read", Count(257, 257 * 32) },
            { "read", Count(int.MaxValue, 0) },
            { "put", new byte[10] },
            { "put", new byte[200] },
            { "put", Record(_ => { })[..^1] },
            { "put", [.. Record(_ => { }), 1, 2, 3] },
            { "put", Record(body => BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), uint.MaxValue)) },
            { "put", Record(body => BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), uint.MaxValue)) },
            { "put", Record(body => { body[4] = 1; BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), 16 * MiB); }) },
            { "put", Record(body => body[4] = 7) },
            { "put", Record(body => body[5] = 0) },
            // A packed block that claims 16 MiB of plain content and is nothing of the kind.
            { "put", tooMany },
            { "commit", "{"u8.ToArray() },
            { "commit", [] },
            { "commit", "null"u8.ToArray() },
            { "get", "[1,2]"u8.ToArray() },
            { "maintain", "{\"checkPart\":\"viele\"}"u8.ToArray() },
            { "delete", new byte[5 * MiB] }
        };
    }

    [Theory]
    [MemberData(nameof(HostileBodies))]
    public async Task What_arrives_broken_is_refused_before_memory_is_taken_for_it(string operation, byte[] body)
    {
        var session = new RefusingSession();
        await HandleAsync();
        var before = GC.GetAllocatedBytesForCurrentThread();
        await HandleAsync();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated <= 64 * 1024 + 4L * body.Length, $"{allocated} bytes for a body of {body.Length}");
        Assert.False(session.WasReached);

        async Task HandleAsync()
        {
            try { await RepositoryWire.HandleAsync(session, operation, body, default); }
            catch (InvalidDataException) { return; }
            Assert.Fail("It was accepted.");
        }
    }

    [Fact]
    public async Task A_body_over_32_MiB_and_an_unknown_operation_are_refused()
    {
        var session = new RefusingSession();
        await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryWire.HandleAsync(session, "put", new byte[32 * MiB + 1], default));
        var unknown = await Assert.ThrowsAsync<RepositoryException>(() => RepositoryWire.HandleAsync(session, "format", default, default));
        Assert.Contains("format", unknown.Message);
        await Assert.ThrowsAsync<RepositoryException>(() => RepositoryWire.HandleAsync(session, "open", default, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryWire.ReceiveAsync(new MemoryStream(), 33L * MiB, () => { }, default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => RepositoryWire.ReceiveAsync(new MemoryStream(new byte[9]), 10, () => { }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryWire.ReceiveAsync(new MemoryStream(new byte[32 * MiB + 1]), null, () => { }, default));
        Assert.Equal(new byte[70_000], await RepositoryWire.ReceiveAsync(new MemoryStream(new byte[70_000]), null, () => { }, default));
    }

    [Fact]
    public void A_put_takes_about_as_long_as_it_should()
    {
        var pacer = new PutPacer(TimeSpan.FromSeconds(15));
        // 2 Mbit/s, one after the other: 15 seconds are 3.75 MB.
        for (var round = 0; round < 5; round++) pacer.Finished(pacer.Length, TimeSpan.FromSeconds(pacer.Length / 250_000.0));
        Assert.InRange(pacer.Length, 2_500_000, 5_000_000);
        // Four at the same time share the line.
        for (var round = 0; round < 5; round++) pacer.Finished(pacer.Length, TimeSpan.FromSeconds(pacer.Length / 62_500.0));
        Assert.InRange(pacer.Length, 600_000, 1_300_000);
        // Small ones say nothing about the line.
        var before = pacer.Length;
        pacer.Finished(1000, TimeSpan.FromMilliseconds(1));
        Assert.Equal(before, pacer.Length);
        for (var round = 0; round < 20; round++) pacer.Failed();
        Assert.Equal(64 * 1024, pacer.Length);
        for (var round = 0; round < 10; round++) pacer.Finished(pacer.Length, TimeSpan.FromMilliseconds(10));
        Assert.Equal(8 * MiB, pacer.Length);
        pacer.Finished(17 * MiB, TimeSpan.Zero);
        Assert.Equal(8 * MiB, pacer.Length);
    }

    [Fact]
    public async Task Bodies_wait_until_there_is_memory_for_them()
    {
        var budget = new BodyBudget(10 * MiB);
        var first = await budget.ReserveAsync(8 * MiB, default);
        using var cancelled = new CancellationTokenSource();
        var given = budget.ReserveAsync(4 * MiB, cancelled.Token);
        // Larger than everything there is: gets all of it, but only alone.
        var huge = budget.ReserveAsync(99 * MiB, default);
        var small = budget.ReserveAsync(1 * MiB, default);
        Assert.Null(await budget.TryReserveAsync(1 * MiB, TimeSpan.FromMilliseconds(20), default));
        // A sign of life never waits.
        (await budget.ReserveAsync(1000, default)).Dispose();
        Assert.False(given.IsCompleted || huge.IsCompleted || small.IsCompleted);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given);
        Assert.Equal(8 * MiB, budget.Used);

        first.Dispose();
        first.Dispose();
        var all = await huge;
        Assert.Equal(10 * MiB, budget.Used);
        Assert.False(small.IsCompleted);
        all.Dispose();
        (await small).Dispose();
        Assert.Equal((0L, 0), (budget.Used, budget.Waiting));
    }

    [Fact]
    public async Task Bodies_on_slow_lines_get_a_quarter_of_the_memory_each_and_half_of_it_together()
    {
        var budget = new BodyBudget(16 * MiB);
        var slow = budget.ForSlowLine(1);
        Assert.Same(slow, budget.ForSlowLine(1));
        var first = await slow.ReserveAsync(4 * MiB, default);
        var second = slow.ReserveAsync(4 * MiB, default);
        // Another slow line does not wait for what this one has still to send, only a third one finds nothing left.
        var beside = await budget.ForSlowLine(2).ReserveAsync(4 * MiB, default);
        var third = budget.ForSlowLine(3).ReserveAsync(4 * MiB, default);
        // The other half is there at once, however long the slow ones take.
        var other = await budget.ReserveAsync(8 * MiB, default);
        Assert.False(second.IsCompleted || third.IsCompleted);
        Assert.Equal((16L * MiB, 4L * MiB), (budget.Used, slow.Used));
        beside.Dispose();
        (await third).Dispose();
        first.Dispose();
        (await second).Dispose();

        // It counts for the whole as well, and one that gives up waiting there leaves nothing behind.
        var more = await budget.ReserveAsync(8 * MiB, default);
        Assert.Null(await slow.TryReserveAsync(4 * MiB, TimeSpan.FromMilliseconds(20), default));
        Assert.Equal((16L * MiB, 0L), (budget.Used, slow.Used));
        other.Dispose();
        more.Dispose();
        // Larger than its share: alone, and counted in full where there is room for all of it.
        var huge = await slow.ReserveAsync(12 * MiB, default);
        Assert.Equal((12L * MiB, 4L * MiB), (budget.Used, slow.Used));
        // It leaves another slow line its share.
        (await budget.ForSlowLine(2).ReserveAsync(4 * MiB, default)).Dispose();
        huge.Dispose();
        Assert.Equal((0L, 0L, 0), (budget.Used, slow.Used, budget.Waiting));
    }

    /// <summary>Must never be reached by a request that is broken.</summary>
    private sealed class RefusingSession : IRepositorySession
    {
        public bool WasReached { get; private set; }

        private Task<T> Reached<T>()
        {
            WasReached = true;
            throw new InvalidOperationException("The request should have been refused.");
        }

        public SessionInfo Info => new();
        public Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => Reached<bool[]>();
        public Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken) => Reached<long>();
        public Task FlushAsync(CancellationToken cancellationToken) => Reached<bool>();
        public Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken) => Reached<SnapshotInfo>();
        public Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => Reached<IReadOnlyList<StoredChunk>>();
        public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) => Reached<IReadOnlyList<SnapshotInfo>>();
        public Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken) => Reached<IReadOnlyList<string>>();
        public Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken) => Reached<SnapshotDocument?>();
        public Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken) => Reached<int>();
        public Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken) => Reached<bool>();
        public Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken) => Reached<RepositoryStatus>();
        public Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken) => Reached<MaintenanceResult>();
        public Task KeepAliveAsync(CancellationToken cancellationToken) => Reached<bool>();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Everything that is written to a log, with the exceptions.</summary>
internal sealed class CapturingLogger : ILogger, ILoggerProvider, ILoggerFactory
{
    private readonly List<string> _lines = [];
    public IReadOnlyList<string> Lines { get { lock (_lines) return [.. _lines]; } }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add($"{logLevel}: {formatter(state, exception)} {exception}");
    }

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
}
