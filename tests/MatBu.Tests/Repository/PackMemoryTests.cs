using System.Runtime;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>How much memory packs take while they are filled and written.</summary>
public sealed class PackMemoryTests
{
    private const int MiB = 1024 * 1024;

    private static List<StoredChunk> Blocks(int count, int length, int seed = 1) => [.. Enumerable.Range(seed * 1000, count).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(length, number)))];

    /// <summary>The heap gets 60 % of a container (MatBu.csproj).</summary>
    [Theory]
    [InlineData(64 * 1024, 128, GCLatencyMode.Interactive)]
    [InlineData(1024, 128, GCLatencyMode.Interactive)]
    [InlineData(512, 121, GCLatencyMode.Interactive)]
    [InlineData(256, 44, GCLatencyMode.Batch)]
    [InlineData(192, 25, GCLatencyMode.Batch)]
    [InlineData(64, 16, GCLatencyMode.Batch)]
    public void It_follows_what_the_container_gets(long container, long expected, GCLatencyMode collection)
    {
        Assert.Equal(collection, MatBu.Services.Repository.MemoryShare.CollectionFor(container * MiB * 60 / 100));
        Assert.Contains("\"System.GC.HeapHardLimitPercent\": 60", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "MatBu.runtimeconfig.json")));
        Assert.Equal(expected, PackMemory.LimitFor(container * MiB * 60 / 100) / MiB);
    }

    [Fact]
    public void Pieces_are_used_again_only_as_long_as_packs_are_in_work()
    {
        var memory = new PackMemory(MiB);
        var (first, second) = (memory.Take(), memory.Take());
        memory.Give([first]);
        Assert.Same(first, memory.Take());
        Assert.Equal(2L * MiB, memory.Used);
        memory.Give([first, second]);
        Assert.Equal(0, memory.Used);
        var next = memory.Take();
        Assert.NotSame(first, next);
        Assert.NotSame(second, next);
    }

    [Fact]
    public async Task While_a_slow_target_takes_a_pack_only_as_much_of_the_next_one_is_filled_as_there_is_memory_for()
    {
        var memory = new PackMemory(48L * MiB);
        var (isWriting, target) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.Engine.DisposeAsync();
        fixture.PackMemory = memory;
        fixture.Wrap = storage => new FaultyStorage(storage)
        {
            BeforeWrite = path =>
            {
                if (!path.StartsWith("packs/", StringComparison.Ordinal)) return Task.CompletedTask;
                isWriting.TrySetResult();
                return target.Task;
            }
        };
        await fixture.OpenAsync();
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "1" }, default);
        var blocks = Blocks(count: 20, length: 4 * MiB);
        var done = 0;
        var putting = Task.Run(async () =>
        {
            foreach (var block in blocks)
            {
                await session.PutAsync([block], default);
                Interlocked.Increment(ref done);
            }
        });
        try
        {
            await isWriting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // One pack of 32 MiB is on its way; there is room for three more blocks, and with the fourth it would be too much.
            for (var wait = 0; Volatile.Read(ref done) < 11 && wait < 500; wait++) await Task.Delay(10);
            await Task.Delay(100);
            Assert.Equal(11, Volatile.Read(ref done));
            Assert.False(putting.IsCompleted);
            Assert.InRange(memory.Used, 44L * MiB, 48L * MiB);
        }
        finally { target.SetResult(); }
        await putting.WaitAsync(TimeSpan.FromSeconds(30));
        await session.FlushAsync(default);
        Assert.Equal(0, memory.Used);
        foreach (var block in blocks) ChunkCodec.Verify((await session.ReadAsync([block.Id], default))[0]);
    }

    /// <summary>Somebody else in this process has it all: a run goes on, one pack after the other.</summary>
    [Fact]
    public async Task Without_any_memory_left_a_run_still_gets_through()
    {
        var memory = new PackMemory(0);
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.Engine.DisposeAsync();
        fixture.PackMemory = memory;
        await fixture.OpenAsync();
        var files = new Dictionary<string, byte[]> { ["groß.bin"] = RepositoryFixture.Random(40 * MiB, 1) };
        var version = await fixture.SaveAsync(files).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(ChunkId.Of(files["groß.bin"]), ChunkId.Of((await fixture.ReadAsync(version.Id))["groß.bin"]));
        Assert.Equal(0, memory.Used);
    }

    /// <summary>A pack nobody finishes gives its memory back as well.</summary>
    [Fact]
    public async Task What_was_never_written_gives_its_memory_back()
    {
        var memory = new PackMemory(48L * MiB);
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.Engine.DisposeAsync();
        fixture.PackMemory = memory;
        await fixture.OpenAsync();
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "1" }, default))
        {
            await session.PutAsync(Blocks(count: 1, length: 3 * MiB), default);
            Assert.InRange(memory.Used, 3L * MiB, 4L * MiB);
        }
        await fixture.Engine.DisposeAsync();
        Assert.Equal(0, memory.Used);
    }

    /// <summary>A request lies in memory as a whole. If the pack kept its blocks, one new block would keep all of it; if they were copied beforehand, all of it would lie there twice.</summary>
    [Fact]
    public async Task The_memory_of_a_block_belongs_to_whoever_brought_it_as_soon_as_it_was_taken()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "1" }, default);
        var blocks = Blocks(count: 3, length: 700_000);
        var body = RepositoryWire.EncodeRecords(blocks, 0, blocks.Count);
        await RepositoryWire.HandleAsync(session, RepositoryWire.Put, body, default);
        Array.Clear(body);
        // From memory first, then from the target.
        foreach (var block in blocks) Assert.Equal(block.Data.ToArray(), (await session.ReadAsync([block.Id], default))[0].Data.ToArray());
        await session.FlushAsync(default);
        foreach (var block in blocks) Assert.Equal(block.Data.ToArray(), (await session.ReadAsync([block.Id], default))[0].Data.ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(MiB - 100)]
    [InlineData(MiB)]
    [InlineData(3 * MiB + 7)]
    public void A_pack_holds_its_blocks_wherever_its_pieces_end(int length)
    {
        var memory = new PackMemory(0);
        var blocks = Blocks(count: 5, length);
        using (var pack = new PackBuilder(ChunkKind.Data, memory))
        {
            foreach (var block in blocks) pack.Add(block);
            foreach (var block in blocks) Assert.Equal(block.Data.ToArray(), pack.Read(block.Id).Data.ToArray());
            var expected = new List<byte>(PackFormat.CreateHeader(ChunkKind.Data));
            foreach (var block in blocks)
            {
                var header = new byte[PackFormat.RecordHeaderLength];
                PackFormat.WriteRecordHeader(header, block);
                expected.AddRange(header);
                expected.AddRange(block.Data.ToArray());
            }
            expected.AddRange(PackFormat.CreateTable(pack.Entries, expected.Count));
            var content = pack.Finish();
            var file = new byte[content.Length];
            content.Read(0, file);
            Assert.True(file.AsSpan().SequenceEqual(expected.ToArray()));
            Assert.Equal(ChunkId.Of(file), content.Hash);
        }
        Assert.Equal(0, memory.Used);
    }
}
