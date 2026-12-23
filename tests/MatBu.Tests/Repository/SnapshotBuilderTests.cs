using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public class SnapshotBuilderTests
{
    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static MemorySource Files(int count, string prefix = "f")
    {
        var source = new MemorySource();
        for (var index = 0; index < count; index++) source.Add($"{prefix}{index:D3}.txt", Text($"content {prefix} {index}"));
        return source;
    }

    // ---- What is read -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnUnchangedSecondRunReadsNothing()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("a.txt", "eins");
        fixture.Write("empty.bin", []);
        fixture.Write("Ordner/Übersicht ä€😀.txt", "zwei");
        fixture.Write("Ordner/tief/drei.bin", RepositoryFixture.Random(3_000_000, 1));
        var first = await fixture.BackupAsync();
        var second = await fixture.BackupAsync();

        Assert.Equal(4, first.Snapshot.Stats.Files);
        Assert.Equal(2, first.Snapshot.Stats.Folders);
        Assert.Equal(3_000_008, first.Snapshot.Stats.Bytes);
        Assert.Equal(3_000_008, first.Snapshot.Stats.ReadBytes);
        Assert.InRange(first.Snapshot.Stats.NewBytes, 3_000_008, 3_010_000);
        Assert.Empty(first.Warnings);
        Assert.Equal((4, 3_000_008, 0, 0), (second.Snapshot.Stats.Files, second.Snapshot.Stats.Bytes, second.Snapshot.Stats.ReadBytes, second.Snapshot.Stats.NewBytes));
        Assert.Equal(0, fixture.LastSession.Puts);
        Assert.Equal(4, second.ParentFiles);
        Assert.Equal(await fixture.EntriesAsync(first.Snapshot.Id), await fixture.EntriesAsync(second.Snapshot.Id), Same);
        Assert.Equal(RepositoryFixture.Random(3_000_000, 1), await fixture.ContentAsync(second.Snapshot.Id, "Ordner/tief/drei.bin"));
        Assert.Empty(Directory.GetFiles(fixture.State, "progress.json"));
    }

    private static bool Same(ManifestEntry left, ManifestEntry right)
    {
        var (first, second) = (new System.Buffers.ArrayBufferWriter<byte>(), new System.Buffers.ArrayBufferWriter<byte>());
        ManifestCodec.Write(first, left);
        ManifestCodec.Write(second, right);
        return first.WrittenSpan.SequenceEqual(second.WrittenSpan);
    }

    [Fact]
    public async Task OnlyWhatChangedIsReadAndSent()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = Files(30).Add("gone.txt", Text("weg"));
        await fixture.BackupAsync(source);
        source.Opened.Clear();
        source.Add("f003.txt", Text("another content"), MemorySource.Time + 1);
        source.Add("f004.txt", Text("content f 4"), changed: 5);
        source.Add("neu/x.txt", Text("neu"));
        source.Remove("gone.txt");
        var result = await fixture.BackupAsync(source);
        // Of f004 only the change time is new now: an older version without one does not count as changed.
        Assert.Equal(["f003.txt", "neu/x.txt"], source.Opened);
        Assert.Equal(31, result.Snapshot.Stats.Files);
        Assert.Equal(1, result.Snapshot.Stats.Folders);
        Assert.False(result.SourceShrank);
        Assert.Equal("another content", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "f003.txt")));

        source.Opened.Clear();
        source.Add("f004.txt", Text("content f 4"), changed: 6);
        source.Add("f005.txt", Text("content f 5"), id: 7);
        await fixture.BackupAsync(source);
        Assert.Equal(["f004.txt"], source.Opened);
        source.Opened.Clear();
        source.Add("f005.txt", Text("content f 5"), id: 8);
        await fixture.BackupAsync(source);
        Assert.Equal(["f005.txt"], source.Opened);
    }

    [Fact]
    public async Task AFileChangedDuringTheLastRunIsReadAgain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var clock = new TestClock();
        fixture.Limits = new SnapshotBuilderLimits { Clock = clock };
        var now = FileTimes.From(clock.GetUtcNow());
        var source = new MemorySource().Add("long-ago", Text("a"), now - 3_000_000_000).Add("just-before", Text("b"), now - 1_000_000_000).Add("just-after", Text("c"), now + 1_500_000_000)
            // No program can set the change time, so it counts more than an old looking time.
            .Add("moved-here", Text("d"), MemorySource.Time, changed: now).Add("set-to-now", Text("e"), now, changed: now - 100_000_000_000);
        await fixture.BackupAsync(source);
        source.Opened.Clear();
        clock.Advance(TimeSpan.FromHours(1));
        await fixture.BackupAsync(source);
        Assert.Equal(["just-after", "just-before", "moved-here"], source.Opened);
        source.Opened.Clear();
        clock.Advance(TimeSpan.FromHours(1));
        await fixture.BackupAsync(source);
        Assert.Empty(source.Opened);
    }

    [Fact]
    public async Task WithoutTheNotesOfTheLastRunItsDayIsReadAgain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var committed = FileTimes.From(fixture.Repository.Clock.GetUtcNow());
        var source = new MemorySource().Add("old", Text("a")).Add("that-day", Text("b"), committed - 3600_000_000_000);
        await fixture.BackupAsync(source);
        File.Delete(Path.Combine(fixture.State, "last-run.json"));
        source.Opened.Clear();
        await fixture.BackupAsync(source);
        Assert.Equal(["that-day"], source.Opened);
    }

    [Fact]
    public async Task ASilentChangeIsFoundByTheRollingRead()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = Files(40);
        await fixture.BackupAsync(source);
        source.Add("f007.txt", Text("CONTENT f 7"));
        var unnoticed = await fixture.BackupAsync(source);
        Assert.Equal("content f 7", Encoding.UTF8.GetString(await fixture.ContentAsync(unnoticed.Snapshot.Id, "f007.txt")));

        source.Opened.Clear();
        fixture.FullReadRuns = 5;
        SnapshotBuildResult last = null!;
        for (var run = 0; run < 5; run++) last = await fixture.BackupAsync(source);
        Assert.Equal("CONTENT f 7", Encoding.UTF8.GetString(await fixture.ContentAsync(last.Snapshot.Id, "f007.txt")));
        // Each file had its turn exactly once.
        Assert.Equal(40, source.Opened.Count);
        Assert.Equal(40, source.Opened.Distinct().Count());
    }

    [Fact]
    public async Task EveryFileHasItsTurnWhateverHappensBetweenTheVersions()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = Files(40);
        fixture.FullReadRuns = 5;
        await fixture.BackupAsync(source);
        source.Opened.Clear();
        for (var run = 0; run < 5; run++)
        {
            var id = Guid.NewGuid().ToString("N");
            await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(Files(41), run: id, setUp: session => session.FailAtPut(1)));
            await fixture.BackupAsync(source, run: id);
            await fixture.BackupAsync(Files(3), group: "task/b");
        }
        Assert.Equal(40, source.Opened.Distinct().Count());
    }

    // ---- Long files ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AFileOfMoreThan1024BlocksHasThemInLists()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const long size = 1030L * FastCdc.Maximum + 17;
        var source = new MemorySource().Add("sparse.img", size, () => new ZeroStream(size));
        var result = await fixture.BackupAsync(source);
        var entry = await fixture.EntryAsync(result.Snapshot.Id, "sparse.img");
        Assert.Empty(entry.Content);
        Assert.Single(entry.Lists);
        Assert.Equal(size, entry.Size);
        var chunks = await fixture.ReadAsync(result.Snapshot.Id, async (_, reader) =>
        {
            var list = new List<ChunkRef>();
            await foreach (var chunk in reader.ContentAsync(entry)) list.Add(chunk);
            return list;
        });
        Assert.Equal(1031, chunks.Count);
        Assert.Equal(size, chunks.Sum(chunk => (long)chunk.Length));
        // The same block over and over is sent once.
        Assert.InRange(result.Snapshot.Stats.NewBytes, FastCdc.Maximum, FastCdc.Maximum + 200_000);
    }

    private static SnapshotBuilderLimits ShortLists(BackupFixture fixture) => fixture.Limits with { BlocksInEntry = 4, BlocksInList = 4 };

    [Fact]
    public async Task ALongFileComesBackAsItWas()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Limits = ShortLists(fixture);
        const int size = 21_000_003;
        var source = new MemorySource().Add("short.bin", NoiseStream.Bytes(400_000, 2)).Add("long.bin", size, () => new NoiseStream(size, 1));
        var result = await fixture.BackupAsync(source);
        var entry = await fixture.EntryAsync(result.Snapshot.Id, "long.bin");
        Assert.True(entry.Lists.Count > 2);
        Assert.Equal(NoiseStream.Bytes(size, 1), await fixture.ContentAsync(result.Snapshot.Id, "long.bin"));
        Assert.Empty((await fixture.EntryAsync(result.Snapshot.Id, "short.bin")).Lists);
        source.Opened.Clear();
        var second = await fixture.BackupAsync(source);
        Assert.Empty(source.Opened);
        Assert.Equal(entry.Lists, (await fixture.EntryAsync(second.Snapshot.Id, "long.bin")).Lists);
    }

    // ---- Interrupted runs ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnInterruptedRunContinuesInTheTree()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.CheckpointInterval = TimeSpan.Zero;
        var source = Files(12, "a");
        source.Add("dir/b1", Text("b1")).Add("dir/b2", Text("b2"));
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(source, "run-1", session => session.FailAtPut(8)));
        var first = source.Opened.Count;
        Assert.InRange(first, 8, 9);
        Assert.True(File.Exists(Path.Combine(fixture.State, "progress.json")));

        source.Opened.Clear();
        var result = await fixture.BackupAsync(source, "run-1");
        // Everything before the last checkpoint counts; what was on its way when the line broke is read again.
        Assert.Equal([.. Enumerable.Range(7, 5).Select(index => $"a{index:D3}.txt"), "dir/b1", "dir/b2"], source.Opened);
        Assert.Equal(14, result.Snapshot.Stats.Files);
        Assert.Equal(result.Snapshot.Stats.Bytes, result.Snapshot.Stats.ReadBytes);
        Assert.False(File.Exists(Path.Combine(fixture.State, "progress.json")));
        Assert.Equal("content a 3", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "a003.txt")));
        Assert.Equal("b2", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "dir/b2")));
    }

    [Fact]
    public async Task AnotherRunUsesWhatAnInterruptedOneFoundAlsoTwice()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.CheckpointInterval = TimeSpan.Zero;
        var source = Files(12);
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(source, setUp: session => session.FailAtPut(9)));
        source.Opened.Clear();
        // A file at the front is new, and the next run already breaks off there: the work behind it must not be lost.
        source.Add("a-new", Text("new"));
        source.Add("b-new", Text("new too"));
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(source, setUp: session => session.FailAtPut(2)));
        Assert.Equal(["a-new", "b-new"], source.Opened);
        source.Opened.Clear();
        var result = await fixture.BackupAsync(source);
        Assert.Equal(["b-new", "f008.txt", "f009.txt", "f010.txt", "f011.txt"], source.Opened);
        Assert.Equal(14, result.Snapshot.Stats.Files);
        Assert.Equal("content f 5", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "f005.txt")));
    }

    [Fact]
    public async Task ALongFileContinuesWhereItWasInterrupted()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Limits = ShortLists(fixture);
        fixture.CheckpointInterval = TimeSpan.Zero;
        const int size = 24_000_000;
        var source = new MemorySource().Add("long.bin", size, () => new NoiseStream(size, 3), id: 9);
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(source, "run-1", session => session.FailAtPut(16)));

        var result = await fixture.BackupAsync(source, "run-1");
        Assert.InRange(fixture.LastSession.PutChunks, 1, 15);
        Assert.Equal(NoiseStream.Bytes(size, 3), await fixture.ContentAsync(result.Snapshot.Id, "long.bin"));
        // Put together both attempts read hardly more than the file: only what was cut but not yet safe is read twice.
        Assert.InRange(result.Snapshot.Stats.ReadBytes, size, size + 6_000_000);

        // The same with another content behind the same name: nothing of the old one may be used.
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(new MemorySource().Add("long.bin", size, () => new NoiseStream(size, 4), MemorySource.Time + 1, id: 9), "run-2", session => session.FailAtPut(12)));
        var changed = await fixture.BackupAsync(new MemorySource().Add("long.bin", size, () => new NoiseStream(size, 5), MemorySource.Time + 2, id: 9), "run-2");
        Assert.Equal(NoiseStream.Bytes(size, 5), await fixture.ContentAsync(changed.Snapshot.Id, "long.bin"));
    }

    [Fact]
    public async Task ReadingUpToWhereItWasInterruptedIsProgress()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.CheckpointInterval = TimeSpan.Zero;
        const int size = 24_000_000;
        var source = new MemorySource().Add("long.bin", size, () => new NoiseStream(size, 3) { IsForwardOnly = true }, id: 9);
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(source, "run-1", session => session.FailAtPut(16)));

        var reports = new List<SnapshotProgress>();
        var result = await fixture.BackupAsync(source, "run-1", progress: new DirectProgress<SnapshotProgress>(reports.Add));
        Assert.Equal(NoiseStream.Bytes(size, 3), await fixture.ContentAsync(result.Snapshot.Id, "long.bin"));
        // What a volume had to read once more counts, so nobody takes the run for a hanging one.
        Assert.True(result.Snapshot.Stats.ReadBytes > size + 6_000_000, $"{result.Snapshot.Stats.ReadBytes}");
        Assert.Contains(reports, report => report is { Current: "long.bin", ReadBytes: > 0 });
    }

    [Fact]
    public async Task BlocksOfAnInterruptedRunAreAskedForBeforeTheScan()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.CheckpointInterval = TimeSpan.Zero;
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(Files(12), "run-1", session => session.FailAtPut(9)));
        var source = Files(12);
        var askedBefore = 0;
        var lost = ChunkId.Of(Text("content f 2"));
        source.OnScan = _ =>
        {
            if (askedBefore == 0) askedBefore = fixture.LastSession.Asked.Count;
            return Task.CompletedTask;
        };
        var result = await fixture.BackupAsync(source, "run-1", session => session.Lost.Add(lost));
        Assert.InRange(askedBefore, 8, 20);
        // One of them is gone from the repository: only that file is read again.
        Assert.Equal(["f002.txt", "f008.txt", "f009.txt", "f010.txt", "f011.txt"], source.Opened);
        Assert.Equal("content f 2", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "f002.txt")));
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("shortened")]
    [InlineData("empty")]
    [InlineData("other group")]
    public async Task ACheckpointThatDoesNotFitIsIgnored(string kind)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.CheckpointInterval = TimeSpan.Zero;
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(Files(12), "run-1", session => session.FailAtPut(9)));
        var file = Path.Combine(fixture.State, "progress.json");
        var bytes = await File.ReadAllBytesAsync(file);
        if (kind == "damaged") bytes[bytes.Length / 3] ^= 1;
        await File.WriteAllBytesAsync(file, kind switch { "shortened" => bytes[..^70], "empty" => [], _ => bytes });
        var source = Files(12);
        var result = await fixture.BackupAsync(source, "run-1", group: kind == "other group" ? "task/b" : "task/a");
        Assert.Equal(12, source.Opened.Count);
        Assert.Equal(12, result.Snapshot.Stats.Files);
        Assert.Equal("content f 5", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "f005.txt")));
    }

    [Fact]
    public async Task ACheckpointOlderThanTheLastVersionIsIgnored()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var clock = fixture.Repository.Clock;
        fixture.Limits = new SnapshotBuilderLimits { Clock = clock };
        fixture.CheckpointInterval = TimeSpan.Zero;
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.BackupAsync(Files(5), "run-1", session => session.FailAtPut(5)));
        var old = await File.ReadAllBytesAsync(Path.Combine(fixture.State, "progress.json"));
        clock.Advance(TimeSpan.FromHours(1));
        await fixture.BackupAsync(Files(3).Add("f003.txt", Text("newer content"), MemorySource.Time + 1), "run-2");
        await File.WriteAllBytesAsync(Path.Combine(fixture.State, "progress.json"), old);
        clock.Advance(TimeSpan.FromHours(1));
        // The old state again, with its old times: the last version differs, so the file has to be read.
        var source = Files(4);
        await fixture.BackupAsync(source, "run-3");
        Assert.Equal(["f003.txt"], source.Opened);
    }

    [Fact]
    public async Task ALostAnswerToTheCommitKeepsWarningsAndTheGuard()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.BackupAsync(Files(50));
        var source = Files(25);
        source["f001.txt"] = source["f001.txt"] with { Error = "Zugriff verweigert" };
        await Assert.ThrowsAsync<IOException>(() => fixture.BackupAsync(source, "run-1", session => session.AfterCommit = () => throw new IOException("Verbindung verloren")));
        var again = new MemorySource();
        var result = await fixture.BackupAsync(again, "run-1");
        Assert.True(result.WasCompletedBefore);
        Assert.False(again.IsScanned);
        Assert.True(result.SourceShrank);
        Assert.Equal((50, 25), (result.ParentFiles, result.GoneFiles));
        Assert.Equal(1, result.WarningCount);
        Assert.Contains("f001.txt", Assert.Single(result.Warnings));
        // A third time, now without the notes.
        var third = await fixture.BackupAsync(again, "run-1");
        Assert.True(third is { WasCompletedBefore: true, SourceShrank: true, ParentFiles: 50, GoneFiles: 25, WarningCount: 1 });
        Assert.False(File.Exists(Path.Combine(fixture.State, "progress.json")));
    }

    // ---- What cannot be read ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableFolderKeepsWhatTheLastVersionHad(bool isLate)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        MemorySource Create() => new MemorySource().Add("a/1", Text("a1")).Add("secret/x", Text("x")).Add("secret/deep/y", Text("y")).Add("secret/deep/er/z", Text("z")).Add("secret-not/q", Text("q")).Add("z/2", Text("z2"));
        await fixture.BackupAsync(Create());
        for (var run = 0; run < 2; run++)
        {
            var source = Create();
            source["secret"] = isLate ? source["secret"] with { LateError = "Zugriff verweigert" } : source["secret"] with { Error = "Zugriff verweigert" };
            var result = await fixture.BackupAsync(source);
            Assert.Empty(source.Opened);
            Assert.Equal(["a", "secret", "secret-not", "z", "a/1", "secret/deep", "secret/x", "secret/deep/er", "secret/deep/y", "secret/deep/er/z", "secret-not/q", "z/2"], await fixture.PathsAsync(result.Snapshot.Id));
            Assert.Equal(6, result.Snapshot.Stats.Files);
            Assert.Equal(1, result.WarningCount);
            Assert.Equal("„secret“: Zugriff verweigert – Stand der letzten Version", Assert.Single(result.Warnings));
            Assert.Equal("z", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "secret/deep/er/z")));
        }

        var readable = Create();
        var last = await fixture.BackupAsync(readable);
        Assert.Empty(readable.Opened);
        Assert.Empty(last.Warnings);
        Assert.Null((await fixture.EntryAsync(last.Snapshot.Id, "secret")).Warning);
    }

    [Fact]
    public async Task AnUnreadableFolderNobodyKnewIsAWarning()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = Files(1).AddFolder("secret");
        source["secret"] = source["secret"] with { Error = "Zugriff verweigert" };
        var result = await fixture.BackupAsync(source);
        Assert.Equal("„secret“: Zugriff verweigert – Inhalt fehlt in dieser Version", Assert.Single(result.Warnings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderNobodyCouldEverReadIsNeverTakenForAnEmptyOne(bool isLate)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        MemorySource Create(string? unreadable = null)
        {
            var source = new MemorySource().Add("a/secret/x", Text("x")).Add("b", Text("b"));
            if (unreadable is not null) source[unreadable] = isLate ? source[unreadable] with { LateError = "Zugriff verweigert" } : source[unreadable] with { Error = "Zugriff verweigert" };
            return source;
        }
        async Task<string[]> MissingAsync(SnapshotBuildResult version) =>
            [.. (await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(Path.Combine(fixture.Restored, version.Snapshot.Id)))).Errors.Select(VersionRestorerTests.PathOf)];

        // The later versions only pass on what the first one knew.
        for (var run = 0; run < 2; run++)
        {
            var version = await fixture.BackupAsync(Create("a/secret"));
            Assert.Equal("„a/secret“: Zugriff verweigert – Inhalt fehlt in dieser Version", Assert.Single(version.Warnings));
            Assert.Equal(["a/secret"], await MissingAsync(version));
        }
        var kept = await fixture.BackupAsync(Create("a"));
        Assert.Equal("„a“: Zugriff verweigert – Stand der letzten Version", Assert.Single(kept.Warnings));
        Assert.Equal(["a/secret"], await MissingAsync(kept));

        Assert.Empty(await MissingAsync(await fixture.BackupAsync(Create())));
    }

    [Fact]
    public async Task AnUnreadableFileKeepsItsLastContent()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource().Add("known", Text("old content")).Add("other", Text("o"));
        await fixture.BackupAsync(source);

        source.Add("known", Text("new content!"), MemorySource.Time + 5).Add("unknown", Text("u"));
        source["known"] = source["known"] with { Error = "Zugriff verweigert" };
        source["unknown"] = source["unknown"] with { Error = "Zugriff verweigert" };
        var result = await fixture.BackupAsync(source);
        Assert.Equal(["„known“: Zugriff verweigert – Stand der letzten Version", "„unknown“: Zugriff verweigert – Inhalt fehlt in dieser Version"], result.Warnings);
        Assert.Equal("old content", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "known")));
        Assert.True(EntryWarnings.IsWithoutContent(await fixture.EntryAsync(result.Snapshot.Id, "unknown")));

        // Readable again, and with times as if nothing had happened: what had a warning is read anyway.
        source.Opened.Clear();
        source.Add("known", Text("old content")).Add("unknown", Text("u"));
        var last = await fixture.BackupAsync(source);
        Assert.Equal(["known", "unknown"], source.Opened);
        Assert.Empty(last.Warnings);
        Assert.Equal("u", Encoding.UTF8.GetString(await fixture.ContentAsync(last.Snapshot.Id, "unknown")));
    }

    [Fact]
    public async Task AReadErrorInTheMiddleOfAFileIsNoPartOfTheContent()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const int size = 9_000_000;
        var source = new MemorySource().Add("disk.img", size, () => new NoiseStream(size, 1)).Add("z", Text("z"));
        await fixture.BackupAsync(source);
        source.Add("disk.img", size, () => new NoiseStream(size, 2, failAt: 6_000_000), MemorySource.Time + 1);
        var result = await fixture.BackupAsync(source);
        Assert.Contains("Lesefehler – Stand der letzten Version", Assert.Single(result.Warnings));
        Assert.Equal(NoiseStream.Bytes(size, 1), await fixture.ContentAsync(result.Snapshot.Id, "disk.img"));
        Assert.Equal(2, result.Snapshot.Stats.Files);
    }

    [Fact]
    public async Task AMountPointThatIsEmptyNowKeepsItsContent()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        MemorySource Create(long? device)
        {
            var source = new MemorySource().Add("own.txt", Text("own")).AddFolder("disk", device);
            if (device is not null) source.Add("disk/photo", Text("photo")).Add("disk/sub/more", Text("more"));
            return source;
        }
        await fixture.BackupAsync(Create(77));
        Assert.Equal(77, (await fixture.EntryAsync((await fixture.BackupAsync(Create(77))).Snapshot.Id, "disk")).Device);
        for (var run = 0; run < 2; run++)
        {
            var unmounted = Create(null);
            unmounted.EmptyFolders.Add("disk");
            var result = await fixture.BackupAsync(unmounted);
            Assert.Contains("„disk“: Hier war ein Datenträger eingehängt", Assert.Single(result.Warnings));
            Assert.Equal("more", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "disk/sub/more")));
            Assert.Equal(3, result.Snapshot.Stats.Files);
        }
        // Files directly in it: someone uses the folder without the disk now.
        var used = Create(null).Add("disk/new", Text("n"));
        var last = await fixture.BackupAsync(used);
        Assert.Empty(last.Warnings);
        Assert.Equal(["disk", "own.txt", "disk/new"], await fixture.PathsAsync(last.Snapshot.Id));
    }

    // ---- A source that is gone ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnEmptyOrMissingSourceMakesNoVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        // One that never had files may be saved.
        var empty = await fixture.BackupAsync();
        Assert.Equal(0, empty.Snapshot.Stats.Files);
        fixture.Write("a/b.txt", "b");
        var full = await fixture.BackupAsync();

        File.Delete(Path.Combine(fixture.Source, "a", "b.txt"));
        var error = await Assert.ThrowsAsync<SnapshotSourceException>(() => fixture.BackupAsync());
        Assert.StartsWith("Die Quelle ist leer", error.Message);
        Directory.Delete(fixture.Source, recursive: true);
        error = await Assert.ThrowsAsync<SnapshotSourceException>(() => fixture.BackupAsync());
        Assert.Contains("ist nicht da", error.Message);
        Assert.Equal(full.Snapshot.Id, (await fixture.Repository.VersionsAsync())[0].Id);
    }

    [Fact]
    public async Task ASourceThatDisappearsDuringTheRunMakesNoVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        for (var index = 0; index < 5; index++) fixture.Write($"d{index}/file.txt", $"content {index}");
        await fixture.BackupAsync();
        for (var index = 0; index < 5; index++) fixture.Write($"d{index}/file.txt", $"new content {index}");
        await using var source = new HookedSource(fixture.LocalSource(), path =>
        {
            if (path == "d1/file.txt") Directory.Move(fixture.Source, fixture.Source + "-moved");
        });
        var error = await Assert.ThrowsAsync<SnapshotSourceException>(() => fixture.BackupAsync(source));
        Assert.Contains("verschwunden", error.Message);
        Assert.Single(await fixture.Repository.VersionsAsync());
    }

    [Theory]
    [InlineData(100, 80, true)]
    [InlineData(100, 81, false)]
    [InlineData(30, 11, true)]
    [InlineData(30, 15, false)]
    [InlineData(15, 1, true)]
    [InlineData(4, 1, true)]
    [InlineData(2, 1, false)]
    public async Task ASourceThatShrankIsMarked(int before, int after, bool isShrunk)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.BackupAsync(Files(before));
        var result = await fixture.BackupAsync(Files(after));
        Assert.Equal((isShrunk, before, before - after), (result.SourceShrank, result.ParentFiles, result.GoneFiles));
    }

    [Fact]
    public async Task AFewFilesThatGetANewNameEveryTimeAreNoShrunkenSource()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        for (var day = 1; day < 4; day++)
            Assert.False((await fixture.BackupAsync(new MemorySource().Add($"dump-{day}.sql", Text($"{day}")).Add($"log-{day}.txt", Text($"{day}")))).SourceShrank);
    }

    /// <summary>Forty photos in two folders and twenty letters; some have the same content, one has none.</summary>
    private static void WriteLibrary(BackupFixture fixture)
    {
        for (var index = 0; index < 40; index++) fixture.Write($"fotos/{(index < 20 ? "2025" : "2026")}/{index:D2}.jpg", index switch { 7 => "", > 30 => "gleich", _ => $"Bild {index}" });
        for (var index = 0; index < 20; index++) fixture.Write($"briefe/{index:D2}.txt", $"Brief {index}");
    }

    [Fact]
    public async Task ARenamedFolderIsNoShrunkenSource()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        WriteLibrary(fixture);
        if (OperatingSystem.IsLinux()) LinuxFile.CreateHardLink(Path.Combine(fixture.Source, "fotos/2025/01.jpg"), Path.Combine(fixture.Source, "fotos/2026/zweiter Name.jpg"));
        await fixture.BackupAsync();
        Directory.Move(Path.Combine(fixture.Source, "fotos"), Path.Combine(fixture.Source, "bilder"));
        var result = await fixture.BackupAsync();
        Assert.Equal((false, 0), (result.SourceShrank, result.GoneFiles));

        // Together with a loss only the loss counts.
        Directory.Move(Path.Combine(fixture.Source, "bilder"), Path.Combine(fixture.Source, "fotos"));
        Directory.Delete(Path.Combine(fixture.Source, "briefe"), recursive: true);
        result = await fixture.BackupAsync();
        Assert.Equal((true, 20), (result.SourceShrank, result.GoneFiles));
    }

    /// <summary>What malware does: every file gets another content and another name, and its message lies in every folder.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task FilesThatWereEncryptedAndRenamedStillHoldTheOldVersions(bool isPartOfARenamedLibrary, bool areEmptied)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        WriteLibrary(fixture);
        await fixture.BackupAsync();
        if (isPartOfARenamedLibrary) Directory.Move(Path.Combine(fixture.Source, "fotos"), Path.Combine(fixture.Source, "bilder"));
        var folders = isPartOfARenamedLibrary ? ["briefe"] : new[] { "briefe", "fotos/2025", "fotos/2026" };
        foreach (var folder in folders)
        {
            foreach (var path in Directory.GetFiles(Path.Combine(fixture.Source, folder)))
            {
                // The same length as before.
                File.WriteAllBytes(path, areEmptied ? [] : [.. (await File.ReadAllBytesAsync(path)).Select(value => (byte)(value ^ 0x5A)), .. path.EndsWith("07.jpg") ? "x"u8.ToArray() : []]);
                File.Move(path, path + ".locked");
            }
            for (var index = 0; index < 5; index++) fixture.Write($"{folder}/LESEN {index}.txt", "Zahlen Sie");
        }
        var result = await fixture.BackupAsync();
        Assert.True(result.SourceShrank);
        // The one that was empty before is the same file.
        Assert.Equal(isPartOfARenamedLibrary ? 20 : areEmptied ? 59 : 60, result.GoneFiles);
    }

    [Fact]
    public async Task WhatIsNoLongerSelectedIsNotMissing()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        for (var index = 0; index < 40; index++) fixture.Write($"{(index < 30 ? "much" : "little")}/{index}", $"{index}");
        await fixture.BackupAsync();
        await using var source = fixture.LocalSource("little");
        var result = await fixture.BackupAsync(source);
        Assert.False(result.SourceShrank);
        Assert.Equal(10, result.Snapshot.Stats.Files);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task ASelectedPathThatIsMissingKeepsItsLastContent()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("keep/a", "a");
        fixture.Write("keep/not", "n");
        fixture.Write("lost/deep/b", "b");
        await using (var source = fixture.LocalSource("keep/a", "lost/deep")) await fixture.BackupAsync(source);
        Directory.Delete(Path.Combine(fixture.Source, "lost"), recursive: true);
        await using var second = fixture.LocalSource("keep/a", "lost/deep");
        var result = await fixture.BackupAsync(second);
        Assert.Equal(["keep", "lost", "keep/a", "lost/deep", "lost/deep/b"], await fixture.PathsAsync(result.Snapshot.Id));
        Assert.Contains("„lost“: Der ausgewählte Pfad ist nicht da", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task ASelectionOfWhichNothingIsThereMakesNoVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("other/a", "a");
        fixture.Write("disk/b", "b");
        Directory.CreateDirectory(Path.Combine(fixture.Source, "empty", "deep"));
        async Task<string> FailAsync(params string[] selection)
        {
            await using var source = fixture.LocalSource(selection);
            return (await Assert.ThrowsAsync<SnapshotSourceException>(() => fixture.BackupAsync(source))).Message;
        }
        Assert.EndsWith("(gone/deep, away) enthält keine einzige Datei. Es wurde nichts gesichert; bitte die Auswahl prüfen. „away“: Der ausgewählte Pfad ist nicht da.", await FailAsync("gone/deep", "away"));
        Assert.EndsWith("bitte die Auswahl prüfen.", await FailAsync("empty"));

        // Nor when an earlier version has it: its old content would look like a new backup every night.
        await using (var source = fixture.LocalSource("disk")) await fixture.BackupAsync(source);
        Directory.Move(Path.Combine(fixture.Source, "disk"), Path.Combine(fixture.Source, "renamed"));
        Assert.Contains("„disk“: Der ausgewählte Pfad ist nicht da", await FailAsync("disk"));
        Assert.Single(await fixture.Repository.VersionsAsync());
        Directory.Move(Path.Combine(fixture.Source, "renamed"), Path.Combine(fixture.Source, "disk"));
        await using var again = fixture.LocalSource("disk");
        Assert.Empty((await fixture.BackupAsync(again)).Warnings);
    }

    // ---- Files in motion ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AFileThatChangesWhileItIsReadIsReadOnceMore()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource().Add("log", Text("one")).Add("busy", Text("0"));
        var busy = 0;
        source.OnOpen = path =>
        {
            if (path == "busy") source.Add("busy", Text($"busy {++busy}"), MemorySource.Time + busy);
            else if (source.Opened.Count(opened => opened == "log") == 1) source.Add("log", Text("one two"), MemorySource.Time + 1);
        };
        var result = await fixture.BackupAsync(source);
        Assert.Equal(4, source.Opened.Count);
        Assert.Equal("„busy“: Während der Sicherung geändert", Assert.Single(result.Warnings));
        var log = await fixture.EntryAsync(result.Snapshot.Id, "log");
        Assert.Equal((null, MemorySource.Time + 1), (log.Warning, log.Modified));
        Assert.Equal("one two", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "log")));
        Assert.Equal("busy 2", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "busy")));

        // It has a warning, so the next run reads it again even if it looks the same.
        source.OnOpen = null;
        source.Opened.Clear();
        result = await fixture.BackupAsync(source);
        Assert.Equal(["busy"], source.Opened);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task AFileThatVanishesWhileItIsReadIsLeftOut()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource().Add("known", Text("k")).Add("stays", Text("s"));
        await fixture.BackupAsync(source);
        source.Add("known", Text("k2"), MemorySource.Time + 1).Add("temporary", Text("t"));
        source.OnOpen = path => source.Remove(path);
        var result = await fixture.BackupAsync(source);
        Assert.Equal(["stays"], await fixture.PathsAsync(result.Snapshot.Id));
        Assert.Contains("„known“: Während der Sicherung verschwunden", Assert.Single(result.Warnings));
    }

    // ---- The way to the repository ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task BlocksInFlightStayBelowTheLimit()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const long limit = 24L * 1024 * 1024;
        fixture.Limits = fixture.Limits with { MemoryBytes = limit };
        const int size = 60_000_000;
        var source = new MemorySource().Add("noise.bin", size, () => new NoiseStream(size, 8));
        var result = await fixture.BackupAsync(source, setUp: session => session.BeforePut = _ => Task.Delay(40));
        // Eight of them are the buffer files are read into.
        Assert.InRange(fixture.LastSession.PeakInFlight, 1, limit - 8L * 1024 * 1024);
        Assert.True(fixture.LastSession.Puts > 5);
        Assert.Equal(NoiseStream.Bytes(size, 8), await fixture.ContentAsync(result.Snapshot.Id, "noise.bin"));
    }

    [Fact]
    public async Task ThePipelineCountsPlainAndCompressedBlocks()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await using var session = new TestSession(await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "r" }, CancellationToken.None));
        session.BeforePut = _ => Task.Delay(20);
        const long limit = 12L * 1024 * 1024;
        await using var pipeline = new ChunkPipeline(session, limit, 4, CancellationToken.None);
        for (var index = 0; index < 30; index++) await pipeline.AddAsync(RepositoryFixture.Random(1_000_000, index), ChunkKind.Data);
        // Known by now: nothing to do.
        await pipeline.AddAsync(RepositoryFixture.Random(1_000_000, 3), ChunkKind.Data);
        // Longer than the limit allows for two at once, but it must go through.
        await pipeline.AddAsync(RepositoryFixture.Random(FastCdc.Maximum, 99), ChunkKind.Data);
        await pipeline.DrainAsync();
        Assert.InRange(pipeline.PeakBytes, limit / 2, limit);
        Assert.Equal(30_000_000 + FastCdc.Maximum, pipeline.NewBytes);
        Assert.Equal(31, session.PutChunks);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3600, 4)]
    public async Task OnASlowLineLargeBlocksGoOneAfterTheOther(int secondsOnTheWay, int most)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await using var session = new TestSession(await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "r" }, CancellationToken.None)) { IsRemote = true };
        int running = 0, peak = 0;
        var isFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforePut = async number =>
        {
            // The first one goes alone in any case.
            if (number == 1) Assert.Equal(0, running);
            var now = Interlocked.Increment(ref running);
            lock (isFull) peak = Math.Max(peak, now);
            if (now == most) isFull.TrySetResult();
            if (number > 1) await isFull.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // Time for one that should not start beside it.
            await Task.Delay(30);
            Interlocked.Decrement(ref running);
        };
        await using (var pipeline = new ChunkPipeline(session, 100_000_000, 4, CancellationToken.None) { Line = new LineLoad(isRemote: true, TimeSpan.FromSeconds(secondsOnTheWay)) })
        {
            for (var index = 0; index < 12; index++) await pipeline.AddAsync(RepositoryFixture.Random(FastCdc.Maximum, index), ChunkKind.Data);
            await pipeline.DrainAsync();
        }
        Assert.Equal((most, 12), (peak, session.PutChunks));
    }

    [Fact]
    public async Task WhatHasArrivedIsReportedWhileTheRunOnlyWaitsForTheLine()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Limits = fixture.Limits with { Senders = 1 };
        const int size = 12_000_000;
        long begun = 0, reported = 0;
        long sent = 0;
        var changed = new SemaphoreSlim(0);
        await fixture.BackupAsync(new MemorySource().Add("noise.bin", size, () => new NoiseStream(size, 8)), setUp: session =>
        {
            (session.IsRemote, session.PreferredPutLength) = (true, 1024 * 1024);
            // Each put goes on only when the one before it was reported, although nothing is left to read.
            session.BeforePut = async number =>
            {
                while (Interlocked.Read(ref reported) < Interlocked.Read(ref begun)) Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(30)), $"put {number}");
                Interlocked.Increment(ref begun);
            };
        }, progress: new DirectProgress<SnapshotProgress>(value =>
        {
            if (value.SentBytes <= sent) return;
            sent = value.SentBytes;
            Interlocked.Exchange(ref reported, Interlocked.Read(ref begun));
            changed.Release();
        }));
        Assert.InRange(fixture.LastSession.Puts, 6, 20);
    }

    [Fact]
    public async Task ARunOfAFailingRepositoryEndsWithItsError()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const int size = 40_000_000;
        var source = new MemorySource().Add("noise.bin", size, () => new NoiseStream(size, 8));
        var error = await Assert.ThrowsAsync<RepositoryFullException>(() => fixture.BackupAsync(source, setUp: session => session.BeforePut = _ => throw new RepositoryFullException("voll")));
        Assert.Equal("voll", error.Message);
        Assert.Empty(await fixture.Repository.VersionsAsync());
    }

    [Fact]
    public async Task BlocksOfADamagedParentAreCheckedAndReadAgain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = Files(10).Add("unreadable", Text("lost and gone")).Add("dir/kept", Text("lost too"));
        await fixture.BackupAsync(source);
        source.Opened.Clear();
        source["unreadable"] = source["unreadable"] with { Error = "Zugriff verweigert" };
        source["dir"] = source["dir"] with { Error = "Zugriff verweigert" };
        var result = await fixture.BackupAsync(source, setUp: session =>
        {
            session.ParentIntact = false;
            foreach (var text in new[] { "content f 4", "lost and gone", "lost too" }) session.Lost.Add(ChunkId.Of(Text(text)));
        });
        Assert.Equal(["f004.txt"], source.Opened);
        // What is neither in the repository nor readable must not look as if it were saved.
        var unreadable = await fixture.EntryAsync(result.Snapshot.Id, "unreadable");
        Assert.True(EntryWarnings.IsWithoutContent(unreadable));
        Assert.True(EntryWarnings.IsWithoutContent(await fixture.EntryAsync(result.Snapshot.Id, "dir/kept")));
        Assert.Equal(2, result.Warnings.Count);
    }

    [Fact]
    public async Task ADamagedPartOfTheLastManifestCostsReadingAgainAndNothingElse()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        MemorySource Create()
        {
            var many = new MemorySource();
            for (var index = 0; index < 3000; index++) many.Add($"d{index / 100:D2}/{index:D4}-{new string('x', 200)}", Text($"{index % 7}"));
            return many;
        }
        var first = await fixture.BackupAsync(Create());
        var manifest = await fixture.ReadAsync(first.Snapshot.Id, (snapshot, _) => Task.FromResult(snapshot.Manifest));
        Assert.True(manifest.Count > 3);
        fixture.Cache = new MetadataCache(Path.Combine(fixture.Repository.Root, "cache-2"));
        var source = Create();
        // In the lost part lies a folder that can no longer be read: only now something is really missing, and that is said.
        var unreadable = manifest[1].Folder;
        source[unreadable] = source[unreadable] with { LateError = "Zugriff verweigert" };
        var result = await fixture.BackupAsync(source, setUp: session =>
        {
            session.ParentIntact = false;
            session.Lost.Add(manifest[1].Id);
        });
        Assert.InRange(source.Opened.Count, 1, 2000);
        Assert.Contains(result.Warnings, warning => warning.StartsWith("Ein Teil des Inhaltsverzeichnisses der letzten Version ist beschädigt"));
        Assert.Contains(result.Warnings, warning => warning.StartsWith($"„{unreadable}“: Zugriff verweigert"));
        Assert.InRange(result.Snapshot.Stats.Files, 2900, 2999);
    }

    [Fact]
    public async Task TheSessionIsKeptAliveWhileNothingIsSent()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Limits = fixture.Limits with { KeepAlive = TimeSpan.FromMilliseconds(80) };
        var source = Files(3);
        source.OnScan = path => path == "f001.txt" ? Task.Delay(400) : Task.CompletedTask;
        await fixture.BackupAsync(source);
        Assert.InRange(fixture.LastSession.KeepAlives, 2, 100);
    }

    [Fact]
    public async Task ACancelledRunMakesNoVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        using var stop = new CancellationTokenSource();
        var source = Files(10);
        source.OnOpen = path => { if (path == "f005.txt") stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.BackupAsync(source, cancellationToken: stop.Token));
        Assert.Empty(await fixture.Repository.VersionsAsync());
        Assert.Equal(10, (await fixture.BackupAsync(Files(10))).Snapshot.Stats.Files);
    }

    // ---- Links and order ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SeveralNamesOfAFileAreOneFileAndLinks()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        MemorySource Create() => new MemorySource().Add("a", Text("shared"), id: 5, device: 1).Add("b", Text("other"), id: 5, device: 2).Add("d/c", Text("shared"), id: 5, device: 1).Add("d/e", Text("shared"), id: 5, device: 1).Add("d/f", Text("other"), id: 5, device: 2).Add("single", Text("s"), id: 6);
        var source = Create();
        for (var run = 0; run < 2; run++)
        {
            source.Opened.Clear();
            var result = await fixture.BackupAsync(source);
            Assert.Equal(run == 0 ? ["a", "b", "single"] : [], source.Opened);
            var entries = await fixture.EntriesAsync(result.Snapshot.Id);
            Assert.Equal([("a", EntryType.File, null), ("b", EntryType.File, null), ("d", EntryType.Folder, null), ("single", EntryType.File, null), ("d/c", EntryType.HardLink, "a"), ("d/e", EntryType.HardLink, "a"), ("d/f", EntryType.HardLink, "b")],
                entries.Select(entry => (entry.Path, entry.Type, entry.Link)));
            Assert.All(entries, entry => Assert.Null(entry.Device));
            Assert.Equal(6, result.Snapshot.Stats.Files);
            Assert.Equal(12, result.Snapshot.Stats.Bytes);
        }

        // The first name is gone: the next one becomes the file, and the others refer to that.
        source = Create();
        source.Remove("a");
        var last = await fixture.BackupAsync(source);
        Assert.Equal("shared", Encoding.UTF8.GetString(await fixture.ContentAsync(last.Snapshot.Id, "d/c")));
        Assert.Equal("d/c", (await fixture.EntryAsync(last.Snapshot.Id, "d/e")).Link);

        // The folder with the links cannot be read and their file has changed: the links keep the content they had.
        source = Create();
        source.Add("b", Text("other, but new"), MemorySource.Time + 1, id: 5, device: 2);
        source["d"] = source["d"] with { Error = "Zugriff verweigert" };
        last = await fixture.BackupAsync(source);
        Assert.Equal("other", Encoding.UTF8.GetString(await fixture.ContentAsync(last.Snapshot.Id, "d/f")));
        Assert.Equal("d/c", (await fixture.EntryAsync(last.Snapshot.Id, "d/e")).Link);
        Assert.Equal("shared", Encoding.UTF8.GetString(await fixture.ContentAsync(last.Snapshot.Id, "d/c")));
        Assert.Equal("other, but new", Encoding.UTF8.GetString(await fixture.ContentAsync(last.Snapshot.Id, "b")));
        Assert.Empty(Directory.GetFiles(fixture.State, "links.db*"));
    }

    [Fact]
    public async Task ProgressGrowsToTheWholeSource()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var reports = new List<SnapshotProgress>();
        var progress = new DirectProgress<SnapshotProgress>(reports.Add);
        await fixture.BackupAsync(Files(20), progress: progress);
        Assert.Equal(20, reports[^1].Files);
        Assert.Equal(reports[^1].TotalBytes, reports[^1].Bytes);
        // The size of a first version is not known, and must not look as if everything was done.
        Assert.All(reports.SkipLast(1), report => Assert.Equal(0, report.TotalBytes));

        reports.Clear();
        await fixture.BackupAsync(Files(30), progress: progress);
        Assert.All(reports, report => Assert.True(report.Bytes <= report.TotalBytes));
    }

    [Fact]
    public async Task TheSizeOfASourceIsKnownOnlyWhenAllOfItWasCounted()
    {
        await using var size = new SourceSize(Files(20), CancellationToken.None);
        for (var end = DateTime.UtcNow.AddSeconds(10); size.Bytes == 0 && DateTime.UtcNow < end;) await Task.Delay(10);
        long expected = 0;
        await foreach (var item in Files(20).ScanAsync(CancellationToken.None)) expected += item.Entry.Type == EntryType.File ? item.Entry.Size : 0;
        Assert.Equal(expected, size.Bytes);
    }
}

internal sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>Something happens when a file is opened.</summary>
internal sealed class HookedSource(ISnapshotSource inner, Action<string> onOpen) : ISnapshotSource
{
    public SnapshotSourceInfo Info => inner.Info;
    public IAsyncEnumerable<SourceEntry> ScanAsync(CancellationToken cancellationToken) => inner.ScanAsync(cancellationToken);
    public Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken) => inner.GetAsync(entry, cancellationToken);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        onOpen(entry.Path);
        return inner.OpenReadAsync(entry, cancellationToken);
    }
}

internal sealed class ZeroStream(long length) : Stream
{
    public override long Position { get; set; }
    public override long Length => length;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    public override int Read(Span<byte> buffer)
    {
        var count = (int)Math.Min(buffer.Length, length - Position);
        buffer[..count].Clear();
        Position += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => length + offset };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
