using System.Text;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>The second copy, which usually lies at the other end of a line.</summary>
public sealed class RepositoryCopierTests
{
    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>One run; the sessions of the source and of the target can be prepared, and those of the target count what they are asked.</summary>
    private static async Task<(CopyResult Result, List<TestSession> Targets)> CopyAsync(RepositoryFixture source, RepositoryFixture target, Action<TestSession>? setUpSource = null, Action<TestSession>? setUpTarget = null, string group = "task/a")
    {
        var targets = new List<TestSession>();
        async Task<IRepositorySession> OpenAsync(RepositoryFixture fixture, SessionRequest request, Action<TestSession>? setUp, List<TestSession>? list)
        {
            var session = new TestSession(await fixture.Engine.OpenSessionAsync(request, default)) { IsRemote = true };
            setUp?.Invoke(session);
            list?.Add(session);
            return session;
        }
        var result = await new RepositoryCopier(NullLogger<RepositoryCopier>.Instance).RunAsync(group, new RetentionRule(100_000, 10),
            request => OpenAsync(source, request, setUpSource, null), request => OpenAsync(target, request, setUpTarget, targets), progress: null, default);
        return (result, targets);
    }

    [Fact]
    public async Task What_the_version_before_had_is_not_asked_for_again()
    {
        await using var source = await BackupFixture.CreateAsync();
        await using var target = await RepositoryFixture.CreateAsync();
        var files = new MemorySource();
        for (var index = 0; index < 20_000; index++) files.Add($"{index / 1000:D2}/{index:D5}", Text($"Inhalt {index}"));
        var first = await source.BackupAsync(files);
        var questions = 0;
        void Count(TestSession session) => session.BeforeMissing = () => { questions++; return Task.CompletedTask; };
        var (result, targets) = await CopyAsync(source.Repository, target, setUpTarget: Count);
        Assert.Equal(new CopyResult(1), result);
        // Five for the blocks, one for the manifest.
        Assert.InRange(questions, 1, 8);
        Assert.Equal(targets.Sum(session => session.Asked.Count), targets.SelectMany(session => session.Asked).Distinct().Count());
        var known = targets.SelectMany(session => session.Asked).ToHashSet();

        files.Add("07/07500", Text("neu")).Add("99/dazu", Text("auch neu")).Remove("12/12345");
        var second = await source.BackupAsync(files);
        questions = 0;
        (result, targets) = await CopyAsync(source.Repository, target, setUpTarget: Count);
        Assert.Equal(new CopyResult(1), result);
        Assert.InRange(questions, 1, 3);
        var asked = targets.SelectMany(session => session.Asked).ToList();
        Assert.DoesNotContain(asked, known.Contains);
        Assert.InRange(asked.Count, 3, 10);
        foreach (var version in new[] { first.Snapshot.Id, second.Snapshot.Id }) Assert.Equal((await source.Repository.ReadAsync(version)).OrderBy(file => file.Key), (await target.ReadAsync(version)).OrderBy(file => file.Key));
    }

    [Fact]
    public async Task The_next_blocks_are_read_while_the_first_ones_are_sent()
    {
        await using var source = await RepositoryFixture.CreateAsync();
        await using var target = await RepositoryFixture.CreateAsync();
        var files = Enumerable.Range(0, 40).ToDictionary(index => $"{index:D2}", index => RepositoryFixture.Random(1_000_000, index));
        var version = await source.SaveAsync(files);
        int reads = 0, puts = 0;
        var goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (result, _) = await CopyAsync(source, target,
            session => session.BeforeRead = _ => { Interlocked.Increment(ref reads); GoOn(); },
            // The first one goes alone. The second arrives when another one is on its way and more has been read, in whatever order that happens.
            session => session.BeforePut = async _ =>
            {
                var put = Interlocked.Increment(ref puts);
                GoOn();
                if (put == 2) await goesOn.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });
        Assert.Equal(new CopyResult(1), result);
        Assert.Equal(files.OrderBy(file => file.Key), (await target.ReadAsync(version.Id)).OrderBy(file => file.Key));

        void GoOn()
        {
            if (Volatile.Read(ref reads) > 6 && Volatile.Read(ref puts) > 2) goesOn.TrySetResult();
        }
    }

    [Fact]
    public async Task Disks_of_Proxmox_are_copied_with_their_lists()
    {
        await using var source = await RepositoryFixture.CreateAsync();
        await using var target = await RepositoryFixture.CreateAsync();
        const string group = "proxmox/1/vm/100";
        async Task<SnapshotInfo> SaveAsync(string run, params int[][] lists)
        {
            await using var session = await source.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = run }, default);
            async Task<ChunkId> PutAsync(byte[] content, ChunkKind kind)
            {
                var id = ChunkId.Of(content);
                await session.PutAsync([ChunkCodec.Encode(id, kind, content)], default);
                return id;
            }
            var ids = new List<ChunkId>();
            foreach (var list in lists)
            {
                var blocks = new List<ChunkRef>();
                foreach (var seed in list) blocks.Add(new ChunkRef(await PutAsync(RepositoryFixture.Random(50_000, seed), ChunkKind.Data), 50_000));
                ids.Add(await PutAsync(ChunkList.Encode(blocks), ChunkKind.Metadata));
            }
            var archives = new ProxmoxArchive[]
            {
                new() { Name = "drive-scsi0.img.fidx", Form = "fixed", Lists = ids },
                new() { Name = "qemu-server.conf.blob", Form = "blob", Parts = [await PutAsync(Text("Konfiguration " + run), ChunkKind.Metadata)] }
            };
            return await session.CommitAsync(new SnapshotDocument { Kind = SnapshotDocument.ProxmoxKind, Group = group, RunId = run, Proxmox = new ProxmoxSnapshotInfo { Type = "vm", Id = "100", Archives = archives } }, default);
        }
        await SaveAsync("1", [1, 2, 3], [4, 5, 6]);
        Assert.Equal(1, (await CopyAsync(source, target, group: group)).Result.Copied);
        var second = await SaveAsync("2", [1, 2, 3], [4, 7, 6]);
        var (result, targets) = await CopyAsync(source, target, group: group);
        Assert.Equal(new CopyResult(1), result);
        // The commit has looked for every block. Nothing of the list that has not changed was asked for.
        var asked = targets.SelectMany(session => session.Asked).ToHashSet();
        Assert.DoesNotContain(ChunkId.Of(RepositoryFixture.Random(50_000, 1)), asked);
        Assert.Contains(ChunkId.Of(RepositoryFixture.Random(50_000, 7)), asked);
        Assert.Equal(second.Id, (await target.VersionsAsync(group))[0].Id);
    }

    [Fact]
    public async Task Notes_and_protection_reach_the_copy_also_later_and_nothing_set_there_is_lost()
    {
        await using var source = await RepositoryFixture.CreateAsync();
        await using var target = await RepositoryFixture.CreateAsync();
        async Task MarkAsync(RepositoryFixture fixture, string id, string? notes, bool? isProtected)
        {
            await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
            await session.MarkSnapshotAsync(id, notes, isProtected, default);
        }
        async Task<(string, bool)> CopyOfAsync(string id) => (await target.VersionsAsync()).Where(item => item.Id == id).Select(item => (item.Notes, item.Protected)).Single();

        // The run ends between the version and its marks.
        var first = await source.SaveAsync(new Dictionary<string, byte[]> { ["a"] = Text("a") });
        await MarkAsync(source, first.Id, "vor dem Umbau", true);
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => CopyAsync(source, target, setUpTarget: session => session.BeforeMark = () => throw new RepositorySessionLostException("Verbindung verloren")));
        Assert.Equal(("", false), await CopyOfAsync(first.Id));
        Assert.Equal(new CopyResult(0, Marked: 1), (await CopyAsync(source, target)).Result);
        Assert.Equal(("vor dem Umbau", true), await CopyOfAsync(first.Id));

        // Protected after it was copied; the others have something of their own at the second repository.
        source.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await source.SaveAsync(new Dictionary<string, byte[]> { ["a"] = Text("b") });
        source.Clock.Advance(TimeSpan.FromMinutes(1));
        var third = await source.SaveAsync(new Dictionary<string, byte[]> { ["a"] = Text("c") });
        Assert.Equal(new CopyResult(2), (await CopyAsync(source, target)).Result);
        await MarkAsync(source, second.Id, null, true);
        await MarkAsync(source, first.Id, "", false);
        await MarkAsync(target, third.Id, "nur hier", true);
        await MarkAsync(source, third.Id, "nur dort", null);
        Assert.Equal(new CopyResult(0, Marked: 1), (await CopyAsync(source, target)).Result);
        Assert.Equal(("", true), await CopyOfAsync(second.Id));
        Assert.Equal(("vor dem Umbau", true), await CopyOfAsync(first.Id));
        Assert.Equal(("nur hier", true), await CopyOfAsync(third.Id));
        // In line: nothing is written any more.
        Assert.Equal(new CopyResult(0), (await CopyAsync(source, target)).Result);
    }
}
