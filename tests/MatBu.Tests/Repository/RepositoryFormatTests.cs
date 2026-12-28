using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>The parts of the format that must never change (docs/REPOSITORY-FORMAT.md): a failing test here means existing repositories would no longer fit.</summary>
public sealed class RepositoryFormatTests
{
    /// <summary>Pseudo-random bytes anyone can compute: SHA-256 over a counter.</summary>
    private static byte[] TestData(int length, int seed = 0)
    {
        var data = new byte[length];
        Span<byte> input = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(input[4..], seed);
        Span<byte> block = stackalloc byte[32];
        for (var offset = 0; offset < length; offset += 32)
        {
            BinaryPrimitives.WriteInt32LittleEndian(input, offset / 32);
            SHA256.HashData(input, block);
            block[..Math.Min(32, length - offset)].CopyTo(data.AsSpan(offset));
        }
        return data;
    }

    private static List<int> Cuts(byte[] data) => [.. RepositoryFixture.Cut(data).Select(part => part.Length)];

    [Fact]
    public void The_cuts_of_fastcdc_1_are_frozen() =>
        Assert.Equal("1162123,1232755,1068343,1086883,1113723,1066217,1074118,1054192,1206820,1107596,871906,774691,1474764,312631,606836,1101618,462000", string.Join(",", Cuts(TestData(16 * 1024 * 1024))));

    [Fact]
    public void A_block_is_never_smaller_or_larger_than_allowed_except_the_last()
    {
        var cuts = Cuts(TestData(40 * 1024 * 1024, seed: 1));
        Assert.All(cuts.SkipLast(1), cut => Assert.InRange(cut, FastCdc.Minimum, FastCdc.Maximum));
        Assert.InRange(cuts.Average(), 700_000, 1_900_000);
        Assert.Equal([FastCdc.Maximum, FastCdc.Maximum, 100], Cuts(new byte[2 * FastCdc.Maximum + 100]));
        Assert.Equal([FastCdc.Minimum], Cuts(TestData(FastCdc.Minimum)));
    }

    [Fact]
    public void Bytes_inserted_at_the_start_change_only_the_first_blocks()
    {
        var data = TestData(32 * 1024 * 1024, seed: 2);
        var before = RepositoryFixture.Cut(data).Select(part => ChunkId.Of(part.Span)).ToHashSet();
        var after = RepositoryFixture.Cut([.. "inserted"u8, .. data]).Select(part => ChunkId.Of(part.Span)).ToList();
        Assert.True(after.Count(id => !before.Contains(id)) <= 2);
    }

    [Fact]
    public void Without_the_end_of_the_file_a_cut_waits_for_more_data()
    {
        var data = TestData(16 * 1024 * 1024);
        var first = Cuts(data)[0];
        Assert.Equal(0, FastCdc.FindCut(data.AsSpan(0, first - 1), isEnd: false));
        Assert.Equal(first, FastCdc.FindCut(data.AsSpan(0, first), isEnd: false));
        Assert.Equal(first, FastCdc.FindCut(data, isEnd: false));
    }

    [Fact]
    public void A_block_comes_back_as_it_was_and_a_damaged_one_never()
    {
        var text = new byte[300_000];
        var compressed = ChunkCodec.Encode(ChunkKind.Data, text);
        Assert.Equal(ChunkEncoding.Zstd, compressed.Encoding);
        Assert.True(compressed.Data.Length < 1000);
        Assert.Equal(text, ChunkCodec.Decode(compressed).ToArray());

        var noise = ChunkCodec.Encode(ChunkKind.Data, TestData(300_000));
        Assert.Equal(ChunkEncoding.Raw, noise.Encoding);
        Assert.Equal(TestData(300_000), ChunkCodec.Decode(noise).ToArray());

        var damaged = noise.Data.ToArray();
        damaged[1234] ^= 1;
        Assert.Throws<InvalidDataException>(() => ChunkCodec.Decode(noise with { Data = damaged }));
        var broken = compressed.Data.ToArray();
        broken[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => ChunkCodec.Decode(compressed with { Data = broken[..^3] }));
        Assert.Throws<InvalidDataException>(() => ChunkCodec.Decode(compressed with { RawLength = 100 }));
        Assert.Throws<InvalidDataException>(() => ChunkCodec.Decode(compressed with { RawLength = 400_000 }));
        Assert.Throws<InvalidDataException>(() => ChunkCodec.Decode(noise with { Encoding = (ChunkEncoding)2 }));
    }

    /// <summary>The memory a block is compressed into is used again for the next one; it must neither show in the result nor belong to it.</summary>
    [Fact]
    public void A_compressed_block_does_not_depend_on_the_one_before_it()
    {
        var plain = new[] { 3_000_000, 70, 1_500_000, 200_000 }.Select(length => TestData(length / 2, length).Concat(new byte[length - length / 2]).ToArray()).ToList();
        var packed = plain.Select(content => ChunkCodec.Encode(ChunkKind.Data, content)).ToList();
        for (var index = 0; index < plain.Count; index++)
        {
            using var compressor = new ZstdSharp.Compressor(1);
            var expected = compressor.Wrap(plain[index]).ToArray();
            Assert.Equal(expected.Length < plain[index].Length - plain[index].Length / 32 ? expected : plain[index], packed[index].Data.ToArray());
            Assert.Equal(plain[index], ChunkCodec.Decode(packed[index]).ToArray());
        }
        Assert.Contains(packed, chunk => chunk.Encoding == ChunkEncoding.Zstd);
    }

    [Fact]
    public void The_head_of_a_record_is_checked_before_its_lengths_are_used()
    {
        var chunk = ChunkCodec.Encode(ChunkKind.Metadata, new byte[5000]);
        var header = new byte[PackFormat.RecordHeaderLength];
        PackFormat.WriteRecordHeader(header, chunk);
        Assert.Equal((chunk.Id, ChunkKind.Metadata, ChunkEncoding.Zstd, 5000, chunk.Data.Length), PackFormat.ReadRecordHeader(header));

        var huge = (byte[])header.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(huge.AsSpan(8), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => PackFormat.ReadRecordHeader(huge));
        var foreign = (byte[])header.Clone();
        foreign[4] = 16;
        Assert.Throws<InvalidDataException>(() => PackFormat.ReadRecordHeader(foreign));
        Assert.Throws<InvalidDataException>(() => PackFormat.ReadRecordHeader(new byte[48]));
    }

    [Fact]
    public void A_table_that_does_not_fit_its_file_is_refused()
    {
        var entries = new[] { new PackEntry(ChunkId.Of("a"u8), 16, 1, 1, ChunkEncoding.Raw), new PackEntry(ChunkId.Of("b"u8), 65, 1, 1, ChunkEncoding.Raw) };
        var bytes = PackFormat.CreateTable(entries, tableOffset: 114);
        var trailer = bytes.AsSpan(^PackFormat.TrailerLength..);
        var (offset, length, count) = PackFormat.ReadTrailer(trailer, 114 + bytes.Length);
        Assert.Equal((114L, 104, 2), (offset, length, count));
        Assert.Equal(entries, PackFormat.ReadTable(bytes.AsSpan(0, length), trailer));
        Assert.Throws<InvalidDataException>(() => PackFormat.ReadTrailer(bytes.AsSpan(^PackFormat.TrailerLength..), 113 + bytes.Length));
        bytes[3] ^= 1;
        Assert.Throws<InvalidDataException>(() => PackFormat.ReadTable(bytes.AsSpan(0, 104), bytes.AsSpan(^PackFormat.TrailerLength..)));
    }

    [Fact]
    public void An_entry_of_the_manifest_keeps_every_field()
    {
        var entry = new ManifestEntry
        {
            Folder = "Büro/ä \"x\"", Name = "Zeile\n1 €.txt", Type = EntryType.File, Size = long.MaxValue, Modified = -5, Changed = 7, FileId = ulong.MaxValue,
            Mode = 0x1ED, UserId = 1000, GroupId = 100, Attributes = 32, Link = "../a", Device = 5, Warning = "geändert",
            ExtendedAttributes = new Dictionary<string, byte[]> { ["user.b"] = [1, 2], ["user.a"] = [] },
            Content = [new ChunkRef(ChunkId.Of("1"u8), 1), new ChunkRef(ChunkId.Of("2"u8), 2)], Lists = [ChunkId.Of("3"u8)]
        };
        var output = new ArrayBufferWriter<byte>();
        ManifestCodec.Write(output, entry);
        ManifestCodec.Write(output, new ManifestEntry { Name = "leer", Type = EntryType.Folder });
        var read = ManifestCodec.Read(output.WrittenSpan);
        Assert.Equal(2, read.Count);
        Assert.Equal(entry with { Content = [], Lists = [], ExtendedAttributes = null }, read[0] with { Content = [], Lists = [], ExtendedAttributes = null });
        Assert.Equal(entry.Content, read[0].Content);
        Assert.Equal(entry.Lists, read[0].Lists);
        Assert.Equal(entry.ExtendedAttributes.OrderBy(pair => pair.Key), read[0].ExtendedAttributes!.OrderBy(pair => pair.Key));

        List<ChunkId> content = [], lists = [];
        ManifestCodec.ReadReferences(output.WrittenSpan, content, lists);
        Assert.Equal(entry.Content.Select(chunk => chunk.Id), content);
        Assert.Equal(entry.Lists, lists);
        Assert.Throws<InvalidDataException>(() => ManifestCodec.Read(output.WrittenSpan[..^4]));
    }

    [Fact]
    public void Entries_of_a_folder_stand_together_and_before_those_of_the_folders_inside_it()
    {
        string[] folders = ["", "a", "a/b", "a/b/c", "a/z", "a b", "a-b", "ab", "b"];
        var shuffled = folders.OrderBy(folder => ChunkId.Of(System.Text.Encoding.UTF8.GetBytes(folder))).ToArray();
        Assert.Equal(folders, shuffled.Order(Comparer<string>.Create(ManifestOrder.CompareFolders)));
        Assert.True(ManifestOrder.IsWithin("a/b/c", "a"));
        Assert.False(ManifestOrder.IsWithin("a-b", "a"));
    }

    [Fact]
    public async Task An_unchanged_area_of_the_manifest_is_the_same_block_again()
    {
        async Task<List<ManifestRef>> WriteAsync(int changed)
        {
            var writer = new ManifestWriter((_, _) => Task.CompletedTask);
            for (var index = 0; index < 20_000; index++)
                await writer.AddAsync(new ManifestEntry { Folder = "ordner", Name = $"{index:D6}.txt", Size = index, Modified = index == changed ? 1 : 0, Content = [new ChunkRef(ChunkId.Of(BitConverter.GetBytes(index)), 4)] }, CancellationToken.None);
            await writer.FinishAsync(CancellationToken.None);
            return [.. writer.Finished];
        }

        var before = await WriteAsync(-1);
        var after = await WriteAsync(10_000);
        Assert.True(before.Count >= 4);
        Assert.Single(after.Select(part => part.Id).Except(before.Select(part => part.Id)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            var writer = new ManifestWriter((_, _) => Task.CompletedTask);
            await writer.AddAsync(new ManifestEntry { Name = "b" }, CancellationToken.None);
            await writer.AddAsync(new ManifestEntry { Name = "a" }, CancellationToken.None);
        });
    }
}
