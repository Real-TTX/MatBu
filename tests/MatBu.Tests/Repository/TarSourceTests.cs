using System.Formats.Tar;
using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public class TarSourceTests
{
    private static readonly SnapshotSourceInfo Info = new() { Kind = "docker", Name = "volume" };

    /// <summary>A stream like that of a Docker answer: only forward, in small pieces.</summary>
    private sealed class PipeLikeStream(byte[] content, int piece = 1000) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            count = Math.Min(Math.Min(count, piece), content.Length - _position);
            Array.Copy(content, _position, buffer, offset, count);
            _position += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<byte[]> TarAsync(params (TarItem Item, byte[]? Content)[] items)
    {
        using var output = new MemoryStream();
        var writer = new TarItemWriter(output);
        foreach (var (item, content) in items)
        {
            await writer.WriteAsync(item with { Size = content?.Length ?? 0 }, CancellationToken.None);
            if (content is not null) await writer.WriteDataAsync(content, CancellationToken.None);
        }
        await writer.FinishAsync(CancellationToken.None);
        return output.ToArray();
    }

    private static (TarItem, byte[]?) File(string name, string content, long time = MemorySource.Time) => (new TarItem { Name = name, Modified = time, Mode = 0x1A4 }, Encoding.UTF8.GetBytes(content));
    private static (TarItem, byte[]?) Folder(string name) => (new TarItem { Name = name, Type = TarItem.Folder, Modified = MemorySource.Time, Mode = 0x1ED }, null);
    private static (TarItem, byte[]?) Link(string name, string target, char type = TarItem.HardLink) => (new TarItem { Name = name, Type = type, Link = target }, null);

    private static async Task<List<SourceEntry>> ScanAsync(ISnapshotSource source)
    {
        var entries = new List<SourceEntry>();
        await foreach (var entry in source.ScanAsync(CancellationToken.None)) entries.Add(entry);
        return entries;
    }

    private static async Task<string> TextAsync(ISnapshotSource source, ManifestEntry entry)
    {
        await using var stream = await source.OpenReadAsync(entry, CancellationToken.None);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task ASelectionOfWhichNothingIsInTheArchiveMakesNoVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await using var source = await TarSource.OpenAsync(new PipeLikeStream(await TarAsync(File("source/a", "a"))), fixture.Work, ["b", "c/d"], Info, CancellationToken.None, "source");
        await Assert.ThrowsAsync<SnapshotSourceException>(() => fixture.BackupAsync(source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EntriesComeInTheOrderOfAManifest(bool canSeek)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        // As a file system delivers them; "source/" is what Docker puts in front.
        var tar = await TarAsync(Folder("source/"), File("source/z.txt", "z"), Folder("source/b/"), File("source/b/2", "b2"), Folder("source/b/deep/"), File("source/b/deep/x", "x"), File("source/b/1", "b1"), Folder("source/a-b/"),
            File("source/a-b/q", "q"), Folder("source/a/"), File("source/a/ü", "ü"), File("source/empty", ""), File("source/.matbu/old", "old"));
        // Not at the beginning of the stream: positions count from where the archive begins.
        using var padded = new MemoryStream([1, 2, 3, .. tar]) { Position = 3 };
        await using var source = await TarSource.OpenAsync(canSeek ? padded : new PipeLikeStream(tar), fixture.Work, [], Info, CancellationToken.None, "source");
        var entries = await ScanAsync(source);
        Assert.Equal(["a", "a-b", "b", "empty", "z.txt", "a/ü", "a-b/q", "b/1", "b/2", "b/deep", "b/deep/x"], entries.Select(entry => entry.Entry.Path));
        Assert.All(entries.Zip(entries.Skip(1)), pair => Assert.True(ManifestOrder.Compare(pair.First.Entry, pair.Second.Entry) < 0));
        Assert.All(entries, entry => Assert.Null(entry.Error));
        foreach (var (path, content) in new[] { ("b/deep/x", "x"), ("z.txt", "z"), ("b/1", "b1"), ("empty", ""), ("a/ü", "ü") })
            Assert.Equal(content, await TextAsync(source, entries.Single(entry => entry.Entry.Path == path).Entry));
        Assert.Equal((MemorySource.Time, 0x1A4), (entries[4].Entry.Modified, entries[4].Entry.Mode));
        Assert.Equal(canSeek ? 0 : 9, source.CopiedBytes);
        // The names and contents of the files are nowhere to be found, also when MatBu is killed now. Only Windows cannot do that.
        if (!OperatingSystem.IsWindows()) Assert.Empty(Directory.GetFiles(fixture.Work, "*", SearchOption.AllDirectories));
        await source.DisposeAsync();
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Work));
    }

    [Fact]
    public async Task OnlySelectedContentIsKept()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var tar = await TarAsync(Folder("./"), File("./big", new string('b', 5000)), Folder("./a"), File("./a/one", "1"), File("./a/two", "2"), Folder("./a/sub"), File("./a/sub/x", "x"), File("./c/d/e", "e"), Link("./a/link", "./big"));
        await using var source = await TarSource.OpenAsync(new PipeLikeStream(tar), fixture.Work, ["a/link", "a/sub", "a/two", "c/d", "missing/file"], Info, CancellationToken.None);
        var entries = await ScanAsync(source);
        // The folders above a selected path belong to it, also when the archive has no entry for them.
        Assert.Equal(["a", "c", "missing", "a/link", "a/sub", "a/two", "a/sub/x", "c/d", "c/d/e"], entries.Select(entry => entry.Entry.Path));
        Assert.Equal(["Der ausgewählte Pfad ist nicht da", "Harter Link auf eine Datei, die nicht ausgewählt ist"], entries.Where(entry => entry.Error is not null).Select(entry => entry.Error));
        Assert.Equal(3, source.CopiedBytes);
        Assert.Equal("e", await TextAsync(source, entries[^1].Entry));
    }

    [Fact]
    public async Task HardLinksBecomeOneFileWithSeveralNames()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        // The name that comes first in a manifest is not the one that has the content in the archive.
        var tar = await TarAsync(File("m/data", "shared"), Link("a", "m/data"), Link("z/other", "a"), File("n", "alone"), Link("dangling", "nowhere"));
        async Task<SnapshotBuildResult> RunAsync(byte[] content)
        {
            await using var source = await TarSource.OpenAsync(new PipeLikeStream(content), fixture.Work, [], Info, CancellationToken.None);
            return await fixture.BackupAsync(source);
        }
        var result = await RunAsync(tar);
        var entries = await fixture.EntriesAsync(result.Snapshot.Id);
        Assert.Equal([("a", EntryType.File, null), ("dangling", EntryType.File, null), ("m", EntryType.Folder, null), ("n", EntryType.File, null), ("z", EntryType.Folder, null), ("m/data", EntryType.HardLink, "a"), ("z/other", EntryType.HardLink, "a")],
            entries.Select(entry => (entry.Path, entry.Type, entry.Link)));
        Assert.Equal("shared", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "a")));
        Assert.Contains("„dangling“: Harter Link auf „nowhere“, das im Archiv fehlt", Assert.Single(result.Warnings));
        // The same files in another order.
        var second = await RunAsync(await TarAsync(File("n", "alone"), Link("dangling", "nowhere"), File("m/data", "shared"), Link("z/other", "m/data"), Link("a", "z/other")));
        Assert.Equal("shared", Encoding.UTF8.GetString(await fixture.ContentAsync(second.Snapshot.Id, "a")));
        Assert.Equal(0, second.Snapshot.Stats.NewBytes);
    }

    [Fact]
    public async Task EveryKindOfEntryAndItsDetailsArrive()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var binary = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        var longName = string.Join('/', Enumerable.Repeat("ein ziemlich langer Ordnername mit Ümlaut", 5)) + "/file";
        var tar = await TarAsync(
            (new TarItem { Name = longName, Modified = MemorySource.Time + 123_456_789, Mode = 0xDED, UserId = 100_000_000_000, GroupId = 33, Attributes = new() { ["user.binary"] = binary, ["security.capability"] = [1, 0, 0, 2], ["user.=\n"] = [10, 61] } }, [1, 2, 3]),
            (new TarItem { Name = "old", Modified = -5_500_000_000, Mode = 0x180 }, [9]),
            Link("link", "../außerhalb/" + new string('x', 200), TarItem.SymbolicLink),
            (new TarItem { Name = "pipe", Type = TarItem.Pipe, Mode = 0x1B0 }, null),
            (new TarItem { Name = "null", Type = TarItem.CharacterDevice, Mode = 0x1B6, Major = 1, Minor = 3 }, null));
        await using var source = await TarSource.OpenAsync(new PipeLikeStream(tar), fixture.Work, [], Info, CancellationToken.None);
        var entries = (await ScanAsync(source)).ToDictionary(entry => entry.Entry.Path, entry => entry.Entry);
        var file = entries[longName];
        Assert.Equal((MemorySource.Time + 123_456_789, 0xDED, 100_000_000_000, 33, 3), (file.Modified, file.Mode, file.UserId, file.GroupId, file.Size));
        Assert.Equal(binary, file.ExtendedAttributes!["user.binary"]);
        Assert.Equal([1, 0, 0, 2], file.ExtendedAttributes!["security.capability"]);
        Assert.Equal([10, 61], file.ExtendedAttributes!["user.=\n"]);
        Assert.Equal(-5_500_000_000, entries["old"].Modified);
        Assert.Equal("../außerhalb/" + new string('x', 200), entries["link"].Link);
        Assert.Equal(EntryType.Pipe, entries["pipe"].Type);
        Assert.Equal((EntryType.Device, 0x21B6, 1L << 32 | 3), (entries["null"].Type, entries["null"].Mode, entries["null"].Device));
    }

    [Theory]
    [InlineData(TarEntryFormat.Pax)]
    [InlineData(TarEntryFormat.Gnu)]
    [InlineData(TarEntryFormat.Ustar)]
    [InlineData(TarEntryFormat.V7)]
    public async Task ArchivesOfOtherProgramsAreUnderstood(TarEntryFormat format)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var longName = format is TarEntryFormat.Pax or TarEntryFormat.Gnu ? new string('n', 180) + "ä" : "short";
        using var archive = new MemoryStream();
        await using (var writer = new TarWriter(archive, format, leaveOpen: true))
        {
            var isOld = format == TarEntryFormat.V7;
            TarEntry Create(TarEntryType type, string name) => format switch
            {
                TarEntryFormat.Pax => new PaxTarEntry(type, name),
                TarEntryFormat.Gnu => new GnuTarEntry(type, name),
                TarEntryFormat.Ustar => new UstarTarEntry(type, name),
                _ => new V7TarEntry(type, name)
            };
            var time = new DateTimeOffset(2024, 5, 17, 9, 30, 11, TimeSpan.Zero);
            var folder = Create(TarEntryType.Directory, "dir/");
            folder.ModificationTime = time;
            await writer.WriteEntryAsync(folder);
            var file = Create(isOld ? TarEntryType.V7RegularFile : TarEntryType.RegularFile, "dir/" + longName);
            file.DataStream = new MemoryStream(RepositoryFixture.Random(70_000, 1));
            file.ModificationTime = time;
            file.Uid = 1000;
            await writer.WriteEntryAsync(file);
            var link = Create(TarEntryType.SymbolicLink, "link");
            link.LinkName = "dir/" + longName;
            await writer.WriteEntryAsync(link);
        }
        await using var source = await TarSource.OpenAsync(new PipeLikeStream(archive.ToArray()), fixture.Work, [], Info, CancellationToken.None);
        var entries = await ScanAsync(source);
        Assert.Equal(["dir", "link", "dir/" + longName], entries.Select(entry => entry.Entry.Path));
        Assert.Equal("dir/" + longName, entries[1].Entry.Link);
        Assert.Equal((70_000, 1000, MemorySource.Time), (entries[2].Entry.Size, entries[2].Entry.UserId, entries[2].Entry.Modified));
        await using var stream = await source.OpenReadAsync(entries[2].Entry, CancellationToken.None);
        using var content = new MemoryStream();
        await stream.CopyToAsync(content);
        Assert.Equal(RepositoryFixture.Random(70_000, 1), content.ToArray());
    }

    [Fact]
    public async Task AnArchiveThatStopsMakesNoVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var tar = await TarAsync(File("a", new string('a', 2000)), File("b", "b"));
        foreach (var length in new[] { 0, 300, 512, 1500, 2560, 3072, tar.Length - 1024 })
            foreach (var canSeek in new[] { false, true })
            {
                var error = await Assert.ThrowsAsync<SnapshotSourceException>(() => TarSource.OpenAsync(canSeek ? new MemoryStream(tar[..length]) : new PipeLikeStream(tar[..length]), fixture.Work, [], Info, CancellationToken.None));
                Assert.Contains("unvollständig", error.Message);
                Assert.Empty(Directory.GetFileSystemEntries(fixture.Work));
            }
        tar[600 + 2048] ^= 1;
        Assert.Contains("beschädigt", (await Assert.ThrowsAsync<SnapshotSourceException>(() => TarSource.OpenAsync(new PipeLikeStream(tar), fixture.Work, [], Info, CancellationToken.None))).Message);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    public async Task AnArchiveWithPathsThatLeadOutIsRefused(string name)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var tar = await TarAsync(File(name, "x"));
        Assert.Contains("ungültigen Pfad", (await Assert.ThrowsAsync<SnapshotSourceException>(() => TarSource.OpenAsync(new PipeLikeStream(tar), fixture.Work, [], Info, CancellationToken.None))).Message);
    }

    [Fact]
    public async Task ASecondRunWithTheSameArchiveReadsNothing()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var tar = await TarAsync(File("source/a", "a"), File("source/dir/b", "b"));
        var noTimes = 0L;
        for (var run = 0; run < 2; run++)
        {
            await using var source = await TarSource.OpenAsync(new PipeLikeStream(tar), fixture.Work, [], Info, CancellationToken.None, "source");
            noTimes = (await fixture.BackupAsync(source)).Snapshot.Stats.ReadBytes;
        }
        Assert.Equal(0, noTimes);
    }
}
