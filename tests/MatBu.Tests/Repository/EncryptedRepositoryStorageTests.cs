using System.Security.Cryptography;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>The files of an encrypted repository: their form, what happens to a file somebody has changed, and the rules of <see cref="IRepositoryStorage"/> over it.</summary>
public sealed class EncryptedRepositoryStorageTests : IDisposable
{
    private const int KiB = 1024;
    private const int Segment = 64 * KiB;
    private const string Pack = "packs/ab/x.pack";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-encrypted-" + Guid.NewGuid().ToString("N"));
    private readonly RepositoryKey _key = RepositoryKeyTests.Known;

    public EncryptedRepositoryStorageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string PathOf(string path) => Path.Combine(_root, "MatBu", "repository", path);
    private LocalRepositoryStorage Plain() => new(_root);
    private EncryptedRepositoryStorage Encrypted(RepositoryKey? key = null) => new(Plain(), key ?? _key);

    /// <summary>The pieces of a pack are of any length and have nothing to do with the segments.</summary>
    private static Task WriteAsync(IRepositoryStorage storage, string path, byte[] content, string replacedTo = "trash/20261222/alt")
    {
        var pieces = new List<ReadOnlyMemory<byte>>();
        for (int start = 0, length = 16; start < content.Length; start += length, length = pieces.Count % 2 == 0 ? 48 : 70_001) pieces.Add(content.AsMemory(start, Math.Min(length, content.Length - start)));
        return storage.WriteAsync(path, [.. pieces, ReadOnlyMemory<byte>.Empty], ChunkId.Of(content), replacedTo, default);
    }

    /// <summary>The first file of a repository creates its folder.</summary>
    private async Task<EncryptedRepositoryStorage> CreateAsync()
    {
        var storage = Encrypted();
        await WriteAsync(storage, "repository.json", "{}"u8.ToArray());
        return storage;
    }

    // ---- The form -----------------------------------------------------------------------------------------------------------------

    /// <summary>These bytes come from another program that was written after docs/REPOSITORY-FORMAT.md: whoever has the key and the description can read the files.</summary>
    [Fact]
    public async Task A_file_looks_as_it_is_described()
    {
        using var storage = await CreateAsync();
        await WriteAsync(storage, "packs/01/x.pack", "Hallo"u8.ToArray());
        await WriteAsync(storage, "packs/02/x.pack", [.. Enumerable.Range(0, 200_000).Select(value => (byte)(value * 7 + (value >> 8)))]);
        await WriteAsync(storage, "packs/03/x.pack", []);

        Assert.Equal("4d42435259505431050000000000000067b87772748bf3d57f93b3d1ab57536c441b814e3a9ddbe2d0a717ee6cd983d3cebf6509945fbf01d053a82c14df38b9ab24db1dd0",
            Convert.ToHexStringLower(await File.ReadAllBytesAsync(PathOf("packs/01/x.pack"))));
        var large = await File.ReadAllBytesAsync(PathOf("packs/02/x.pack"));
        Assert.Equal((200_112, "14f0b3747de2fd2215b367bb630ea1b18417e46afd6b45dca544be794b452a29"), (large.Length, ChunkId.Of(large).ToString()));
        Assert.Equal("7e22ba6f8bade2821d651ccd64b1b9dbf348d4c6409530c4e8fb26e001939700", ChunkId.Of(await File.ReadAllBytesAsync(PathOf("packs/03/x.pack"))).ToString());
        // What says which key is needed must be readable without it.
        Assert.Equal("{}", await File.ReadAllTextAsync(PathOf("repository.json")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Segment - 1)]
    [InlineData(Segment)]
    [InlineData(Segment + 1)]
    [InlineData(2 * Segment)]
    [InlineData(1024 * KiB + 3)]
    [InlineData(5000 * KiB)]
    public async Task Every_length_comes_back_whole_and_in_parts(int length)
    {
        using var storage = await CreateAsync();
        var content = RepositoryFixture.Random(length, length);
        await WriteAsync(storage, Pack, content);
        Assert.Equal(EncryptedFile.StoredLengthOf(length), new FileInfo(PathOf(Pack)).Length);
        Assert.Equal(length, EncryptedFile.PlainLengthOf(EncryptedFile.StoredLengthOf(length)));
        Assert.Equal([new StorageEntry("x.pack", length, false)], await storage.ListAsync("packs/ab", default));
        Assert.Equal((length, ChunkId.Of(content)), await storage.HashAsync(Pack, default));
        Assert.Equal(content, await storage.ReadFileAsync(Pack, length, default));
        foreach (var (offset, count) in new[] { (0, length), (0, 1), (length / 2, length / 3), (length - 1, 1), (Segment - 1, 2), (Segment, Segment), (Segment + 5, 7), (length, 0) })
        {
            if (offset < 0 || offset + count > length) continue;
            var range = new byte[count];
            await storage.ReadRangeAsync(Pack, offset, range, default);
            Assert.True(content.AsSpan(offset, count).SequenceEqual(range), $"{offset}+{count}");
        }
        await Assert.ThrowsAsync<EndOfStreamException>(() => storage.ReadRangeAsync(Pack, length, new byte[1], default));
    }

    [Fact]
    public void Every_length_at_the_target_has_one_meaning_or_none()
    {
        var expected = 0L;
        for (var stored = 0L; stored < EncryptedFile.StoredLengthOf(3 * Segment + 10); stored++)
        {
            if (stored != EncryptedFile.StoredLengthOf(expected))
            {
                Assert.Null(EncryptedFile.PlainLengthOf(stored));
                continue;
            }
            Assert.Equal(expected++, EncryptedFile.PlainLengthOf(stored));
        }
        Assert.Equal(3 * Segment + 10, expected);
    }

    [Fact]
    public async Task Nothing_of_the_content_can_be_seen_and_the_same_content_under_another_name_looks_different()
    {
        using var storage = await CreateAsync();
        var content = new byte[300 * KiB];
        "Geheim"u8.CopyTo(content);
        await WriteAsync(storage, "packs/01/x.pack", content);
        await WriteAsync(storage, "packs/01/y.pack", content);
        var (one, other) = (await File.ReadAllBytesAsync(PathOf("packs/01/x.pack")), await File.ReadAllBytesAsync(PathOf("packs/01/y.pack")));
        Assert.Equal(-1, one.AsSpan().IndexOf("Geheim"u8));
        Assert.Equal(-1, one.AsSpan(EncryptedFile.HeaderLength).IndexOf(new byte[8]));
        Assert.NotEqual(one[EncryptedFile.HeaderLength..200], other[EncryptedFile.HeaderLength..200]);
        // Nor does the readable salt tell that a file somebody else has is among them.
        Assert.Equal(-1, one.AsSpan().IndexOf(SHA256.HashData(content)));
    }

    // ---- Somebody has changed it --------------------------------------------------------------------------------------------------

    public static TheoryData<string> Changes() => [
        "the mark at the start", "the length", "the salt", "the first segment", "a segment in the middle", "a tag", "the tag at the end", "a cut at a segment", "a cut within a segment", "only the head", "half of the head",
        "nothing left", "a segment more", "two segments exchanged", "another file in its place", "readable content"
    ];

    [Theory, MemberData(nameof(Changes))]
    public async Task Every_change_at_the_target_is_noticed_and_never_looks_like_a_missing_file_or_a_bad_line(string change)
    {
        using var storage = await CreateAsync();
        // Three whole segments and a little: the last one begins at 3 * 65552.
        var content = RepositoryFixture.Random(3 * Segment + 1000, 5);
        await WriteAsync(storage, Pack, content);
        await WriteAsync(storage, "packs/cd/y.pack", RepositoryFixture.Random(content.Length, 6));
        const int stored = Segment + 16, head = 48;
        var file = await File.ReadAllBytesAsync(PathOf(Pack));
        byte[] Flipped(Index place) { file[place] ^= 1; return file; }
        await File.WriteAllBytesAsync(PathOf(Pack), change switch
        {
            "the mark at the start" => Flipped(3),
            "the length" => Flipped(9),
            "the salt" => Flipped(20),
            "the first segment" => Flipped(head + 5),
            "a segment in the middle" => Flipped(head + stored + 100),
            "a tag" => Flipped(head + stored + Segment + 3),
            "the tag at the end" => Flipped(^1),
            "a cut at a segment" => file[..(head + 3 * stored)],
            "a cut within a segment" => file[..(head + stored + 77)],
            "only the head" => file[..head],
            "half of the head" => file[..20],
            "nothing left" => [],
            "a segment more" => [.. file, .. file[^1016..]],
            "two segments exchanged" => [.. file[..head], .. file[(head + stored)..(head + 2 * stored)], .. file[head..(head + stored)], .. file[(head + 2 * stored)..]],
            "another file in its place" => await File.ReadAllBytesAsync(PathOf("packs/cd/y.pack")),
            _ => content
        });

        var errors = new List<Exception>
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => storage.HashAsync(Pack, default)),
            await Assert.ThrowsAsync<InvalidDataException>(() => storage.ReadThroughAsync(Pack, new Collector(), default)),
            await Assert.ThrowsAsync<InvalidDataException>(() => storage.ReadFileAsync(Pack, 10_000 * KiB, default))
        };
        // Everything that belongs to the file is there and nothing but that is read.
        var range = new byte[content.Length];
        if (change == "a segment more") await storage.ReadRangeAsync(Pack, 0, range, default);
        else errors.Add(await Assert.ThrowsAsync<InvalidDataException>(() => storage.ReadRangeAsync(Pack, 0, range, default)));
        Assert.Equal(change == "a segment more", content.AsSpan().SequenceEqual(range));
        Assert.All(errors, error => Assert.False(storage.IsTransient(error)));
        Assert.All(errors, error => Assert.NotNull(error.InnerException));
        Assert.All(errors, error => Assert.Contains("lässt sich nicht entschlüsseln", error.Message));
    }

    [Fact]
    public async Task What_was_not_changed_can_still_be_read()
    {
        using var storage = await CreateAsync();
        var content = RepositoryFixture.Random(3 * Segment, 5);
        await WriteAsync(storage, Pack, content);
        var file = await File.ReadAllBytesAsync(PathOf(Pack));
        file[EncryptedFile.HeaderLength + Segment + 16 + 7] ^= 1;
        await File.WriteAllBytesAsync(PathOf(Pack), file);

        var range = new byte[Segment];
        foreach (var offset in new[] { 0, 2 * Segment })
        {
            await storage.ReadRangeAsync(Pack, offset, range, default);
            Assert.True(content.AsSpan(offset, Segment).SequenceEqual(range));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.ReadRangeAsync(Pack, Segment - 1, new byte[2], default));
    }

    [Fact]
    public async Task With_another_key_nothing_can_be_read()
    {
        using var storage = await CreateAsync();
        await WriteAsync(storage, Pack, RepositoryFixture.Random(100 * KiB, 5));
        using var other = Encrypted(RepositoryKey.Create());
        await Assert.ThrowsAsync<InvalidDataException>(() => other.HashAsync(Pack, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => other.ReadRangeAsync(Pack, 5, new byte[5], default));
        Assert.Null(await other.ReadFileAsync("packs/ab/fehlt.pack", 100, default));
    }

    // ---- Reading only what is needed, writing only once ---------------------------------------------------------------------------

    [Fact]
    public async Task A_part_of_a_pack_costs_only_its_segments()
    {
        using var counting = new CountingStorage(Plain());
        using var storage = new EncryptedRepositoryStorage(counting, _key);
        await WriteAsync(storage, "repository.json", "{}"u8.ToArray());
        await WriteAsync(storage, Pack, RepositoryFixture.Random(32 * 1024 * KiB, 1));
        await storage.ReadRangeAsync(Pack, 20_000 * KiB, new byte[10], default);
        Assert.Equal(48 + Segment + 16, counting.BytesRead);
        await storage.ReadRangeAsync(Pack, 10_000 * KiB, new byte[Segment], default);
        Assert.InRange(counting.BytesRead, 48 + 2 * (Segment + 16), 48 + 3 * (Segment + 16));
    }

    [Fact]
    public async Task The_same_content_is_accepted_and_a_damaged_file_makes_way()
    {
        using var storage = await CreateAsync();
        var content = RepositoryFixture.Random(600 * KiB, 2);
        await WriteAsync(storage, Pack, content);
        var file = new FileInfo(PathOf(Pack));
        var (bytes, time) = (await File.ReadAllBytesAsync(file.FullName), file.LastWriteTimeUtc);
        // An interrupted run writes the same pack once more, perhaps after a restart.
        await WriteAsync(Encrypted(), Pack, content);
        Assert.Equal(time, new FileInfo(file.FullName).LastWriteTimeUtc);
        Assert.Empty(await storage.ListAsync("trash", default));

        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(file.FullName, bytes);
        await WriteAsync(storage, Pack, content, "trash/20261222/alt.damaged");
        Assert.Equal(content, await storage.ReadFileAsync(Pack, content.Length, default));
        Assert.Equal("alt.damaged", Assert.Single(await storage.ListAsync("trash/20261222", default)).Name);
        Assert.Empty(await storage.ListAsync("incoming", default));
    }

    [Fact]
    public async Task Content_that_changed_in_memory_is_not_written()
    {
        using var storage = await CreateAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.WriteAsync(Pack, [new byte[100_000]], ChunkId.Of(new byte[99_999]), "trash/x", default));
        Assert.Empty(await storage.ListAsync("packs/ab", default));
    }

    /// <summary>The pack lies in memory once; what a write needs beside it is a piece, not a second pack.</summary>
    [Fact]
    public async Task Only_what_the_target_takes_next_is_encrypted()
    {
        (await CreateAsync()).Dispose();
        var content = new WatchedContent(RepositoryFixture.Random(8 * 1024 * KiB, 3));
        long most = 0;
        using var target = new CountingStorage(Plain())
        {
            OnWrite = stored =>
            {
                content.BytesRead = 0;
                var piece = new byte[KiB];
                for (long offset = 0; offset < stored.Length; offset += piece.Length)
                {
                    stored.Read(offset, piece.AsSpan(0, (int)Math.Min(piece.Length, stored.Length - offset)));
                    most = Math.Max(most, content.BytesRead - offset);
                }
            }
        };
        using var storage = new EncryptedRepositoryStorage(target, _key);
        await storage.WriteAsync(Pack, content, "trash/x", default);
        Assert.InRange(most, 1, 2 * Segment);
    }

    /// <summary>After a lost connection a target begins again, at the start or somewhere in the middle, and it may want pieces of any length.</summary>
    [Fact]
    public async Task The_same_place_always_gives_the_same_bytes()
    {
        var content = RepositoryFixture.Random(5 * Segment + 123, 4);
        using (var plain = await CreateAsync()) await WriteAsync(plain, Pack, content);
        var expected = await File.ReadAllBytesAsync(PathOf(Pack));
        using var target = new CountingStorage(Plain())
        {
            OnWrite = stored =>
            {
                void Check(int offset, int length)
                {
                    var piece = new byte[length];
                    stored.Read(offset, piece);
                    Assert.True(expected.AsSpan(offset, length).SequenceEqual(piece), $"{offset}+{length}");
                }
                Assert.Equal(expected.Length, stored.Length);
                Check(0, 100_000);
                Check(100_000, 5);
                // The connection is lost here.
                Check(0, 48);
                Check(48, 1);
                Check(200_000, 80_000);
                Check(70_000, 200_000);
                Check(expected.Length - 1, 1);
                Assert.Equal(ChunkId.Of(expected), stored.Hash);
                Check(3, expected.Length - 3);
                Check(0, expected.Length);
                Assert.Equal(ChunkId.Of(expected), stored.Hash);
            }
        };
        using var storage = new EncryptedRepositoryStorage(target, _key);
        await WriteAsync(storage, Pack, content);
    }

    /// <summary>The storage behind it only sees the encrypted bytes, which would be whole and wrong.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(200_000)]
    [InlineData(299_999)]
    public async Task Content_that_changes_while_it_is_written_never_gets_its_name(int place)
    {
        using var storage = await CreateAsync();
        var content = new WatchedContent(RepositoryFixture.Random(300_000, 5));
        // Once it was read as it should be; then the memory changes it.
        content.OnRead = () =>
        {
            if (content.BytesRead <= content.Length) return;
            content.Bytes[place] ^= 1;
            content.OnRead = null;
        };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => storage.WriteAsync(Pack, content, "trash/x", default));
        Assert.Contains("im Arbeitsspeicher", error.Message);
        Assert.Empty(await storage.ListAsync("packs/ab", default));
        Assert.Empty(await storage.ListAsync("incoming", default));
    }

    // ---- The rules every storage keeps ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task On_a_folder_it_keeps_the_rules(bool isEncrypted) => CheckAsync(isEncrypted ? Encrypted() : Plain(), []);

    [Theory, Shares, RealShare]
    public async Task On_a_share_it_keeps_the_rules(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await CheckAsync(new EncryptedRepositoryStorage(share.Storage, _key), ["", "../x", "a//b", "/a", "a/", @"a\..\b", "."]);
    }

    /// <summary>Whichever step of a write loses its connection: the file is complete at the end, and there is exactly one.</summary>
    [Theory, MemberData(nameof(SmbRepositoryStorageTests.Faults), MemberType = typeof(SmbRepositoryStorageTests))]
    public async Task On_a_share_a_write_survives_a_lost_connection_at_every_step(bool isReal, SmbFault fault)
    {
        await using var share = new SmbTestShare(isReal);
        using var storage = new EncryptedRepositoryStorage(share.Storage, _key);
        await WriteAsync(storage, "repository.json", "{}"u8.ToArray());
        var step = 1;
        for (var hit = true; hit; step++)
        {
            var content = RepositoryFixture.Random(700 * KiB + step, step);
            var path = $"packs/{step:x2}/x.pack";
            hit = false;
            share.CountFromHere();
            share.Fault = (_, number) =>
            {
                if (number != step) return SmbFault.None;
                hit = true;
                return fault;
            };
            await WriteAsync(storage, path, content, $"trash/{step}/alt");
            Assert.Equal((content.Length, ChunkId.Of(content)), await storage.HashAsync(path, default));
            share.Fault = (_, _) => SmbFault.None;
            share.DoLate();
            Assert.Equal(content, await storage.ReadFileAsync(path, content.Length, default));
            Assert.Equal([new StorageEntry("x.pack", content.Length, false)], await storage.ListAsync($"packs/{step:x2}", default));
            Assert.Empty(await storage.ListAsync("incoming", default));
            Assert.Empty(await storage.ListAsync($"trash/{step}", default));
        }
        Assert.True(step > 12, $"{step} steps");
    }

    private static async Task<string[]> NamesAsync(IRepositoryStorage storage, string folder) => [.. (await storage.ListAsync(folder, default)).Select(entry => entry.Name).Order(StringComparer.Ordinal)];

    private static async Task CheckAsync(IRepositoryStorage storage, string[] wrongPaths)
    {
        Assert.Empty(await storage.ListAsync("packs", default));
        Assert.Null(await storage.ReadFileAsync("snapshots/x.json", 100, default));
        Assert.Null(await storage.HashAsync(Pack, default));
        Assert.False(await storage.ReadThroughAsync(Pack, new Collector(), default));
        Assert.False(await storage.MoveAsync(Pack, "x/y", default));
        await storage.DeleteFileAsync(Pack, default);
        await storage.DeleteFolderAsync("packs/ab", default);

        await WriteAsync(storage, "repository.json", "{}"u8.ToArray());
        Assert.True(await storage.TargetExistsAsync(default));
        var content = RepositoryFixture.Random(700 * KiB, 1);
        await WriteAsync(storage, Pack, content);
        await WriteAsync(storage, "packs/cd/leer", []);
        Assert.Equal([new StorageEntry("x.pack", content.Length, false)], await storage.ListAsync("packs/ab", default));
        Assert.Equal([new StorageEntry("ab", 0, true), new StorageEntry("cd", 0, true)], (await storage.ListAsync("packs", default)).OrderBy(entry => entry.Name));
        Assert.Equal(["incoming", "packs", "repository.json"], await NamesAsync(storage, ""));
        Assert.Empty(await storage.ListAsync("incoming", default));

        Assert.Equal(content, await storage.ReadFileAsync(Pack, content.Length, default));
        Assert.Empty((await storage.ReadFileAsync("packs/cd/leer", 0, default))!);
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.ReadFileAsync(Pack, content.Length - 1, default));
        Assert.Equal((content.Length, ChunkId.Of(content)), await storage.HashAsync(Pack, default));
        Assert.Equal((0L, ChunkId.Of([])), await storage.HashAsync("packs/cd/leer", default));
        var collector = new Collector();
        Assert.True(await storage.ReadThroughAsync(Pack, collector, default));
        Assert.Equal(content.Length, collector.Length);
        Assert.Equal(content, collector.Content.ToArray());
        var range = new byte[300 * KiB];
        await storage.ReadRangeAsync(Pack, 400 * KiB, range, default);
        Assert.Equal(content[(400 * KiB)..], range);
        await Assert.ThrowsAsync<EndOfStreamException>(() => storage.ReadRangeAsync(Pack, 400 * KiB + 1, range, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.ReadRangeAsync("packs/ab/y.pack", 0, range, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.ReadRangeAsync("packs/ef/y.pack", 0, range, default));

        // A file can be fetched back from the trash, and the next one with its name is another one.
        Assert.True(await storage.MoveAsync(Pack, "trash/20261222/x.pack", default));
        Assert.Equal(content, await storage.ReadFileAsync("trash/20261222/x.pack", content.Length, default));
        var next = RepositoryFixture.Random(300 * KiB, 2);
        await WriteAsync(storage, Pack, next);
        await storage.ReadRangeAsync(Pack, 0, range, default);
        Assert.Equal(next, range);
        await storage.DeleteFileAsync(Pack, default);
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.ReadRangeAsync(Pack, 0, range, default));
        Assert.True(await storage.MoveAsync("trash/20261222/x.pack", Pack, default));
        Assert.Equal((content.Length, ChunkId.Of(content)), await storage.HashAsync(Pack, default));

        await storage.DeleteFolderAsync("trash/20261222", default);
        Assert.Empty(await storage.ListAsync("trash", default));
        foreach (var path in wrongPaths) await Assert.ThrowsAsync<ArgumentException>(() => storage.HashAsync(path, default));
        Assert.True((await storage.GetSpaceAsync(default))!.Value.FreeBytes > 0);
    }

    private sealed class Collector : IFileReader
    {
        public long Length { get; private set; }
        public MemoryStream Content { get; } = new();
        public void Start(long length) => (Length, Content.Position) = (length, 0);
        public void Add(ReadOnlySpan<byte> piece) => Content.Write(piece);
    }

    private sealed class WatchedContent(byte[] bytes) : FileContent
    {
        public byte[] Bytes => bytes;
        public long BytesRead { get; set; }
        public Action? OnRead { get; set; }
        public override long Length => bytes.Length;
        public override ChunkId Hash { get; } = ChunkId.Of(bytes);
        public override void Read(long offset, Span<byte> target)
        {
            BytesRead += target.Length;
            OnRead?.Invoke();
            bytes.AsSpan((int)offset, target.Length).CopyTo(target);
        }
    }

    private sealed class CountingStorage(IRepositoryStorage inner) : IRepositoryStorage
    {
        public Action<FileContent>? OnWrite { get; init; }
        public long BytesRead { get; private set; }
        public string Location => inner.Location;
        public long ConnectionLosses => inner.ConnectionLosses;
        public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => inner.TargetExistsAsync(cancellationToken);
        public Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken) => inner.ListAsync(folder, cancellationToken);
        public Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken) => inner.ReadFileAsync(path, maximumLength, cancellationToken);
        public Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            BytesRead += buffer.Length;
            return inner.ReadRangeAsync(path, offset, buffer, cancellationToken);
        }
        public Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken) => inner.HashAsync(path, cancellationToken);
        public Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken) => inner.ReadThroughAsync(path, reader, cancellationToken);
        public Task WriteAsync(string path, FileContent content, string replacedTo, CancellationToken cancellationToken)
        {
            OnWrite?.Invoke(content);
            return inner.WriteAsync(path, content, replacedTo, cancellationToken);
        }
        public Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken) => inner.MoveAsync(from, to, cancellationToken);
        public Task DeleteFileAsync(string path, CancellationToken cancellationToken) => inner.DeleteFileAsync(path, cancellationToken);
        public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken) => inner.DeleteFolderAsync(folder, cancellationToken);
        public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken) => inner.GetSpaceAsync(cancellationToken);
        public bool IsTransient(Exception exception) => inner.IsTransient(exception);
        public bool IsUnreadable(Exception exception) => inner.IsUnreadable(exception);
        public void Dispose() => inner.Dispose();
    }
}
