using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;

namespace MatBu.Tests.ProxmoxReceiver;

public sealed class ProxmoxFormatTests
{
    private const int MiB = 1024 * 1024;

    [Fact]
    public void The_checksum_is_the_one_every_program_uses()
    {
        Assert.Equal(0xCBF43926u, Crc32.Of("123456789"u8));
        Assert.Equal(0u, Crc32.Of([]));
        // Any length and any cut give the same.
        var data = RepositoryFixture.Random(1000, 1);
        foreach (var cut in new[] { 0, 1, 7, 8, 9, 500, 999, 1000 }) Assert.Equal(Crc32.Of(data), Crc32.Append(Crc32.Append(0, data.AsSpan(0, cut)), data.AsSpan(cut)));
        // The blobs of the test client are made with a slow checksum of its own.
        Assert.Equal(data, ProxmoxTestClient.Unpack(ProxmoxTestClient.Blob(data, compress: false)));
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(255), InlineData(70_000), InlineData(4 * MiB)]
    public void A_compressed_frame_is_measured_without_unpacking_it(int length)
    {
        foreach (var plain in new[] { new byte[length], RepositoryFixture.Random(length, 3) })
        {
            var frame = new ZstdSharp.Compressor(1).Wrap(plain).ToArray();
            Assert.True(ZstdFrame.TryMeasure(frame, out var measured, out var content));
            Assert.Equal((frame.Length, (long)length), (measured, content));
            // A second frame behind it does not belong to the first one.
            Assert.True(ZstdFrame.TryMeasure([.. frame, .. frame], out measured, out _));
            Assert.Equal(frame.Length, measured);
            for (var cut = 0; cut < frame.Length; cut += Math.Max(1, frame.Length / 20)) Assert.False(ZstdFrame.TryMeasure(frame.AsSpan(0, cut), out _, out _));
        }
        Assert.False(ZstdFrame.TryMeasure(RepositoryFixture.Random(100, 9), out _, out _));
    }

    private static StoredChunk Accept(byte[] plain, byte[] blob, int? size = null, ChunkId? id = null)
    {
        var (encoding, checksum) = ProxmoxBlob.ReadHeader(blob);
        return ProxmoxBlob.ToChunk(id ?? ChunkId.Of(plain), encoding, checksum, size ?? plain.Length, blob.AsMemory(ProxmoxBlob.HeaderLength));
    }

    [Fact]
    public void A_block_is_kept_as_it_was_delivered()
    {
        var plain = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("MatBu ", 5000)));
        foreach (var compress in new[] { true, false })
        {
            var blob = ProxmoxTestClient.Blob(plain, compress);
            var chunk = Accept(plain, blob);
            Assert.Equal((ChunkId.Of(plain), plain.Length, ChunkKind.Data, compress ? ChunkEncoding.Zstd : ChunkEncoding.Raw), (chunk.Id, chunk.RawLength, chunk.Kind, chunk.Encoding));
            Assert.Equal(blob[12..], chunk.Data.ToArray());
            Assert.Equal(plain, ChunkCodec.Decode(chunk));
            Assert.Equal(blob[..12], ProxmoxBlob.CreateHeader(chunk.Encoding, chunk.Data.Span));
        }
    }

    [Fact]
    public void Nothing_wrong_becomes_a_block()
    {
        var plain = RepositoryFixture.Random(5000, 4);
        var packed = ProxmoxTestClient.Blob(new byte[5000]);
        // Content that is not what it is called.
        Assert.Throws<ReceiverException>(() => Accept(plain, ProxmoxTestClient.Blob(plain), id: ChunkId.Of("x"u8)));
        // Another length than announced, both ways and in both forms.
        foreach (var size in new[] { 4999, 5001 })
            foreach (var compress in new[] { true, false }) Assert.Throws<ReceiverException>(() => Accept(plain, ProxmoxTestClient.Blob(plain, compress), size));
        // A bit that fell over on the way.
        foreach (var position in new[] { 9, 20, 3000 })
        {
            var blob = ProxmoxTestClient.Blob(plain, compress: false);
            blob[position] ^= 1;
            Assert.Throws<ReceiverException>(() => Accept(plain, blob));
        }
        // Two frames: together they have the right content, but a reader that stops after the first one would lose the second.
        byte[] twice = [.. new ZstdSharp.Compressor(1).Wrap(plain.AsSpan(0, 2500)), .. new ZstdSharp.Compressor(1).Wrap(plain.AsSpan(2500))];
        byte[] two = [.. Convert.FromHexString("31b958426fb6a37f"), .. BitConverter.GetBytes(Crc32.Of(twice)), .. twice];
        Assert.Throws<ReceiverException>(() => Accept(plain, two));
        // Something behind the frame.
        byte[] more = [.. packed.AsSpan(12), 0];
        Assert.Throws<ReceiverException>(() => Accept(new byte[5000], [.. packed.AsSpan(0, 8), .. BitConverter.GetBytes(Crc32.Of(more)), .. more]));
        Assert.Throws<ReceiverException>(() => ProxmoxBlob.ReadHeader(new byte[12]));
        foreach (var magic in new[] { "7b6785be222d4cf0", "e6591bbf0bbfd80b" })
            Assert.Contains("Verschlüsselte Proxmox-Sicherungen", Assert.Throws<ReceiverException>(() => ProxmoxBlob.ReadHeader([.. Convert.FromHexString(magic), 0, 0, 0, 0])).Message);
    }

    [Fact]
    public void A_small_file_that_unpacks_to_gigabytes_is_refused()
    {
        var bomb = ProxmoxTestClient.Blob(new byte[20 * MiB]);
        Assert.True(bomb.Length < 100_000);
        Assert.Throws<ReceiverException>(() => ProxmoxBlob.Unpack(bomb, 16 * MiB));
        Assert.Equal(20 * MiB, ProxmoxBlob.Unpack(bomb, 20 * MiB).Length);
        // One whose head says less than what comes out.
        var plain = new byte[300];
        var frame = new ZstdSharp.Compressor(1).Wrap(new byte[100_000]).ToArray();
        byte[] blob = [.. Convert.FromHexString("31b958426fb6a37f"), .. BitConverter.GetBytes(Crc32.Of(frame)), .. frame];
        Assert.Throws<ReceiverException>(() => Accept(plain, blob));
    }

    [Fact]
    public void An_index_has_every_byte_where_the_client_looks_for_it()
    {
        var blocks = Enumerable.Range(0, 3).Select(index => new ChunkRef(ChunkId.Of([(byte)index]), index == 2 ? 512 : ProxmoxIndex.FixedBlockLength)).ToArray();
        var archive = new ProxmoxArchive
        {
            Name = "a.fidx", Form = ProxmoxIndex.Fixed, Size = 2L * ProxmoxIndex.FixedBlockLength + 512, ChunkSize = ProxmoxIndex.FixedBlockLength,
            Uuid = "00112233445566778899aabbccddeeff", Created = 1_700_000_000, Checksum = new string('c', 64)
        };
        var head = ProxmoxIndex.CreateHeader(archive);
        Assert.Equal(4096, head.Length);
        Assert.Equal("2f7f41ed91fd0fcd" + archive.Uuid, Convert.ToHexStringLower(head.AsSpan(0, 24)));
        Assert.Equal(archive.Created, BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(24)));
        Assert.Equal(archive.Checksum, Convert.ToHexStringLower(head.AsSpan(32, 32)));
        Assert.Equal((archive.Size, (long)ProxmoxIndex.FixedBlockLength), (BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(64)), BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(72))));
        Assert.All(head[80..], value => Assert.Equal(0, value));
        long offset = 0;
        Assert.Equal(string.Concat(blocks.Select(block => block.Id.ToString())), Convert.ToHexStringLower(ProxmoxIndex.CreateEntries(true, blocks, ref offset)));

        head = ProxmoxIndex.CreateHeader(archive with { Form = ProxmoxIndex.Dynamic, ChunkSize = 0 });
        Assert.Equal("1c914ea519bab3cd" + archive.Uuid, Convert.ToHexStringLower(head.AsSpan(0, 24)));
        Assert.Equal(archive.Checksum, Convert.ToHexStringLower(head.AsSpan(32, 32)));
        Assert.All(head[64..], value => Assert.Equal(0, value));
        offset = 100;
        var entries = ProxmoxIndex.CreateEntries(false, blocks, ref offset);
        Assert.Equal(3 * 40, entries.Length);
        Assert.Equal(100 + archive.Size, offset);
        Assert.Equal(100 + ProxmoxIndex.FixedBlockLength, BinaryPrimitives.ReadInt64LittleEndian(entries));
        Assert.Equal(blocks[2].Id.ToString(), Convert.ToHexStringLower(entries.AsSpan(88, 32)));
        Assert.Matches("^[0-9a-f]{32}$", ProxmoxIndex.NewUuid());
    }

    [Theory]
    [InlineData("PBSAPIToken=a@pbs!b:secret", "a@pbs!b", "secret")]
    [InlineData("PBSAPIToken a@pbs!b:se%2Fcret", "a@pbs!b", "se/cret")]
    [InlineData("pbsapitoken a@pbs!b:x:y", "a@pbs!b", "x:y")]
    public void Both_spellings_of_the_token_are_read(string header, string id, string secret) => Assert.Equal((id, secret), ProxmoxApi.ReadToken(header));

    [Theory]
    [InlineData(""), InlineData("PBSAPIToken"), InlineData("PBSAPIToken="), InlineData("PBSAPIToken=abc"), InlineData("PBSAPIToken=:x"), InlineData("PBSAPIToken=x:"), InlineData("Basic a:b"), InlineData("PBSAPITokenx a:b")]
    public void Everything_else_is_no_token(string header) => Assert.Null(ProxmoxApi.ReadToken(header));
}

public sealed class MemoryBudgetTests
{
    [Fact]
    public async Task Nobody_gets_more_than_there_is_and_sessions_take_turns()
    {
        var budget = new MemoryBudget(10);
        object first = new(), second = new();
        var held = await budget.AcquireAsync(first, "a", 10, 10, 10, default);
        var a1 = budget.AcquireAsync(first, "a", 10, 10, 10, default);
        var a2 = budget.AcquireAsync(first, "a", 10, 10, 10, default);
        var b1 = budget.AcquireAsync(second, "a", 10, 10, 10, default);
        Assert.Equal(10, budget.Used);
        held.Dispose();
        held.Dispose();
        var next = await a1;
        Assert.False(b1.IsCompleted);
        next.Dispose();
        // The second session came last but has had nothing yet.
        next = await b1;
        Assert.False(a2.IsCompleted);
        next.Dispose();
        (await a2).Dispose();
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public async Task One_repository_that_hangs_leaves_room_for_the_others()
    {
        var budget = new MemoryBudget(10);
        await budget.AcquireAsync(new object(), "hangs", 5, 5, 5, default);
        var waiting = budget.AcquireAsync(new object(), "hangs", 5, 5, 5, default);
        Assert.False(waiting.IsCompleted);
        (await budget.AcquireAsync(new object(), "works", 5, 5, 5, default).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        // Larger than its share: it gets through, alone.
        (await budget.AcquireAsync(new object(), "works", 100, 5, 5, default).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.False(waiting.IsCompleted);
    }

    [Fact]
    public async Task One_session_that_hangs_leaves_room_for_the_others_of_its_repository()
    {
        var budget = new MemoryBudget(16);
        var dead = new object();
        await budget.AcquireAsync(dead, "a", 6, 6, 8, default);
        var more = budget.AcquireAsync(dead, "a", 1, 6, 8, default);
        Assert.False(more.IsCompleted);
        var other = await budget.AcquireAsync(new object(), "a", 2, 6, 8, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(8, budget.Used);
        other.Dispose();
        Assert.False(more.IsCompleted);
    }

    [Fact]
    public async Task Who_gives_up_waiting_blocks_nobody()
    {
        var budget = new MemoryBudget(10);
        var held = await budget.AcquireAsync(new object(), "a", 6, 10, 10, default);
        using var cancel = new CancellationTokenSource();
        var large = budget.AcquireAsync(new object(), "a", 10, 10, 10, cancel.Token);
        var small = budget.AcquireAsync(new object(), "a", 4, 10, 10, default);
        Assert.False(small.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => large);
        (await small.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        held.Dispose();
        Assert.Equal(0, budget.Used);
    }
}

public sealed class ProxmoxCertificateTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mbpve-").FullName;

    [Fact]
    public void A_certificate_is_made_once_and_keeps_its_fingerprint()
    {
        var path = Path.Combine(_folder, "pbs", "receiver.pem");
        var now = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
        using var first = ProxmoxCertificate.LoadOrCreate(path, now);
        using var second = ProxmoxCertificate.LoadOrCreate(path, now.AddYears(3));
        Assert.Matches("^([0-9a-f]{2}:){31}[0-9a-f]{2}$", ProxmoxCertificate.Fingerprint(first));
        Assert.Equal(ProxmoxCertificate.Fingerprint(first), ProxmoxCertificate.Fingerprint(second));
        Assert.Equal(string.Join(':', SHA256.HashData(first.RawData).Select(value => value.ToString("x2"))), ProxmoxCertificate.Fingerprint(first));
        Assert.True(second.HasPrivateKey);
        Assert.InRange(first.NotAfter.ToUniversalTime(), now.AddYears(20).UtcDateTime.AddDays(-2), now.AddYears(20).UtcDateTime.AddDays(2));
        // A clock that runs a little behind at the Proxmox host must not refuse it.
        Assert.True(first.NotBefore.ToUniversalTime() < now.UtcDateTime);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void A_damaged_certificate_is_not_silently_replaced()
    {
        // Every Proxmox host has its fingerprint stored: a new one would make all backups fail with a message nobody understands.
        var path = Path.Combine(_folder, "receiver.pem");
        File.WriteAllText(path, "-----BEGIN CERTIFICATE-----\nunsinn");
        Assert.Throws<InvalidDataException>(() => ProxmoxCertificate.LoadOrCreate(path, DateTimeOffset.UtcNow));
        Assert.StartsWith("-----BEGIN", File.ReadAllText(path));
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
