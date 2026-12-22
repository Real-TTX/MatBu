using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;

namespace MatBu.Tests.ProxmoxReceiver;

/// <summary>An answer other than 200 of the receiver.</summary>
internal sealed class RefusedException(HttpStatusCode status, string text) : Exception($"{(int)status}: {text}")
{
    public HttpStatusCode Status => status;
    public string Text => text;
}

/// <summary>
/// Plays proxmox-backup-client: TLS, an HTTP/1.1 request with "Upgrade", then HTTP/2 on the same connection. Blocks, indexes and small files are made here from
/// scratch, so a mistake in the receiver's own code does not hide itself.
/// </summary>
internal sealed class ProxmoxTestClient : IAsyncDisposable
{
    public const int BlockLength = 4 * 1024 * 1024;
    private readonly SslStream _stream;
    private readonly HttpClient _http;
    private readonly List<object> _files = [];
    private readonly string _type, _id;
    private readonly long _time;

    private ProxmoxTestClient(SslStream stream, string type, string id, long time)
    {
        (_stream, _type, _id, _time) = (stream, type, id, time);
        var used = 0;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = (_, _) => Interlocked.Increment(ref used) == 1 ? ValueTask.FromResult<Stream>(stream) : throw new IOException("The connection is gone."),
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan
        }) { BaseAddress = new Uri("http://localhost:8007"), DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact, Timeout = TimeSpan.FromSeconds(60) };
    }

    public static async Task<SslStream> ConnectAsync(int port, string fingerprint)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, port);
        var stream = new SslStream(new NetworkStream(socket, ownsSocket: true), false, (_, certificate, _, _) =>
            string.Join(':', SHA256.HashData(certificate!.GetRawCertData()).Select(value => value.ToString("x2"))) == fingerprint);
        await stream.AuthenticateAsClientAsync("matbu");
        return stream;
    }

    /// <summary>Opens a session as the real client does, with its double slash; an answer other than 101 is a <see cref="RefusedException"/>.</summary>
    public static Task<ProxmoxTestClient> OpenAsync(ReceiverFixture fixture, string kind, string type, string id, long time, string? token = null, string store = "store1", string more = "") =>
        OpenAsync(fixture.Receiver.Port, fixture.Receiver.Fingerprint, kind, type, id, time, token ?? ReceiverFixture.Token, store, more);

    public static async Task<ProxmoxTestClient> OpenAsync(int port, string fingerprint, string kind, string type, string id, long time, string token, string store, string more = "")
    {
        var stream = await ConnectAsync(port, fingerprint);
        var protocol = kind == "backup" ? "proxmox-backup-protocol-v1" : "proxmox-backup-reader-protocol-v1";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET //api2/json/{kind}?backup-id={id}&backup-time={time}&backup-type={type}&debug=false&store={store}{more} HTTP/1.1\r\nhost: localhost\r\n" +
            $"authorization: PBSAPIToken {token}\r\nupgrade: {protocol}\r\nconnection: upgrade\r\n\r\n"));
        var head = new List<byte>();
        var one = new byte[1];
        while (!(head.Count >= 4 && head[^4..].SequenceEqual("\r\n\r\n"u8.ToArray())))
        {
            if (await stream.ReadAsync(one) == 0) throw new IOException("The connection was closed.");
            head.Add(one[0]);
        }
        var lines = Encoding.UTF8.GetString([.. head]).Split("\r\n");
        var status = int.Parse(lines[0].Split(' ')[1]);
        if (status == 101)
        {
            Assert.Contains(lines, line => line.Equals($"upgrade: {protocol}", StringComparison.OrdinalIgnoreCase));
            return new ProxmoxTestClient(stream, type, id, time);
        }
        var length = int.Parse(lines.First(line => line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1]);
        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        await stream.DisposeAsync();
        throw new RefusedException((HttpStatusCode)status, Encoding.UTF8.GetString(body));
    }

    // ---- Requests -----------------------------------------------------------------------------------------------------------------

    public async Task<byte[]> SendAsync(HttpMethod method, string path, byte[]? body = null, string contentType = "application/octet-stream")
    {
        using var request = new HttpRequestMessage(method, path) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        if (body is not null) request.Content = new ByteArrayContent(body) { Headers = { ContentType = new(contentType) } };
        using var response = await _http.SendAsync(request);
        var answer = await response.Content.ReadAsByteArrayAsync();
        return response.StatusCode == HttpStatusCode.OK ? answer : throw new RefusedException(response.StatusCode, Encoding.UTF8.GetString(answer));
    }

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body = null) =>
        JsonSerializer.Deserialize<JsonElement>(await SendAsync(method, path, body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body), "application/json")).GetProperty("data");

    // ---- Formats ------------------------------------------------------------------------------------------------------------------

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        // The slow way, bit by bit, on purpose: it shares nothing with the table of the receiver.
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    public static byte[] Blob(byte[] plain, bool compress = true, byte[]? magic = null)
    {
        var data = compress ? new ZstdSharp.Compressor(1).Wrap(plain).ToArray() : plain;
        var blob = new byte[12 + data.Length];
        (magic ?? Convert.FromHexString(compress ? "31b958426fb6a37f" : "42ab3807be8370a1")).CopyTo(blob, 0);
        // Long random blocks need no slow checksum; the fast one is compared with it in the tests of the formats.
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), data.Length > 100_000 ? Crc32.Of(data) : Checksum(data));
        data.CopyTo(blob, 12);
        return blob;
    }

    public static byte[] Unpack(byte[] blob)
    {
        Assert.Equal(Crc32.Of(blob.AsSpan(12)), BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(8)));
        var data = blob.AsSpan(12);
        return Convert.ToHexStringLower(blob.AsSpan(0, 8)) switch
        {
            "42ab3807be8370a1" => data.ToArray(),
            "31b958426fb6a37f" => new ZstdSharp.Decompressor().Unwrap(data).ToArray(),
            var other => throw new InvalidDataException(other)
        };
    }

    public static string Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>The entries of an index file: end and digest of every block.</summary>
    public static List<(long End, string Digest)> ReadIndex(byte[] file)
    {
        var isFixed = Convert.ToHexStringLower(file.AsSpan(0, 8)) == "2f7f41ed91fd0fcd";
        if (!isFixed) Assert.Equal("1c914ea519bab3cd", Convert.ToHexStringLower(file.AsSpan(0, 8)));
        Assert.Equal(Hex(file[4096..]), Convert.ToHexStringLower(file.AsSpan(32, 32)));
        var size = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(64));
        var result = new List<(long, string)>();
        for (var position = 4096; position < file.Length; position += isFixed ? 32 : 40)
            result.Add(isFixed ? (Math.Min(size, (result.Count + 1L) * BlockLength), Convert.ToHexStringLower(file.AsSpan(position, 32)))
                : (BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(position)), Convert.ToHexStringLower(file.AsSpan(position + 8, 32))));
        return result;
    }

    // ---- Backup -------------------------------------------------------------------------------------------------------------------

    public Task<byte[]> PreviousAsync(string name) => SendAsync(HttpMethod.Get, $"/previous?archive-name={name}");
    public async Task<long?> PreviousTimeAsync() => await CallAsync(HttpMethod.Get, "/previous_backup_time") is { ValueKind: JsonValueKind.Number } time ? time.GetInt64() : null;
    public async Task<long> CreateFixedAsync(string name, long? size, string? reuse = null) =>
        (await CallAsync(HttpMethod.Post, $"/fixed_index?archive-name={name}{(size is null ? "" : $"&size={size}")}{(reuse is null ? "" : $"&reuse-csum={reuse}")}")).GetInt64();
    public async Task<long> CreateDynamicAsync(string name) => (await CallAsync(HttpMethod.Post, $"/dynamic_index?archive-name={name}")).GetInt64();

    public Task SendBlockAsync(string form, long writer, byte[] plain, byte[]? blob = null, string? digest = null, int? size = null)
    {
        blob ??= Blob(plain, compress: false);
        return SendAsync(HttpMethod.Post, $"/{form}_chunk?wid={writer}&digest={digest ?? Hex(plain)}&size={size ?? plain.Length}&encoded-size={blob.Length}", blob);
    }

    /// <summary>Sends a block in two halves with a pause between them; never the second one if the pause does not end.</summary>
    public async Task SendSlowlyAsync(long writer, byte[] plain, Task pause)
    {
        var blob = Blob(plain, compress: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/fixed_chunk?wid={writer}&digest={Hex(plain)}&size={plain.Length}&encoded-size={blob.Length}")
        {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = new SlowContent(blob, pause)
        };
        using var response = await _http.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK) throw new RefusedException(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed class SlowContent(byte[] content, Task pause) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = content.Length;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(content.AsMemory(0, content.Length / 2));
            await stream.FlushAsync();
            await pause;
            await stream.WriteAsync(content.AsMemory(content.Length / 2));
        }
    }

    public Task AppendAsync(string form, long writer, params (string Digest, long Offset)[] blocks) => CallAsync(HttpMethod.Put, $"/{form}_index", new Dictionary<string, object>
    {
        ["wid"] = writer, ["digest-list"] = blocks.Select(block => block.Digest).ToArray(), ["offset-list"] = blocks.Select(block => block.Offset).ToArray()
    });

    public Task CloseAsync(string form, long writer, long count, long size, string checksum) =>
        CallAsync(HttpMethod.Post, $"/{form}_close?wid={writer}&chunk-count={count}&size={size}&csum={checksum}");

    public async Task SendFileAsync(string name, byte[] content)
    {
        var blob = Blob(content);
        await SendAsync(HttpMethod.Post, $"/blob?file-name={name}&encoded-size={blob.Length}", blob);
        AddFile(name, blob.Length, Hex(blob));
    }

    public void AddFile(string name, long size, string checksum, string mode = "none") =>
        _files.Add(new Dictionary<string, object> { ["filename"] = name, ["crypt-mode"] = mode, ["size"] = size, ["csum"] = checksum });

    /// <summary>A disk as QEMU sends it: only blocks that are not known, and with a reused index only what differs from it. Returns the bytes sent.</summary>
    public async Task<long> SendDiskAsync(string name, byte[] disk, byte[]? previousIndex = null, bool reuse = false)
    {
        var known = previousIndex is null ? [] : ReadIndex(previousIndex);
        var knownDigests = known.Select(block => block.Digest).ToHashSet();
        var writer = await CreateFixedAsync(name, disk.Length, reuse ? Convert.ToHexStringLower(previousIndex!.AsSpan(32, 32)) : null);
        var digests = new List<string>();
        var sent = new List<Task>();
        var appended = new List<(string, long)>();
        long bytes = 0;
        for (long offset = 0; offset < disk.Length; offset += BlockLength)
        {
            var block = disk[(int)offset..(int)Math.Min(disk.Length, offset + BlockLength)];
            var digest = Hex(block);
            digests.Add(digest);
            if (reuse && known[digests.Count - 1].Digest == digest) continue;
            appended.Add((digest, offset));
            if (!knownDigests.Add(digest)) continue;
            bytes += block.Length;
            sent.Add(SendBlockAsync("fixed", writer, block));
        }
        await Task.WhenAll(sent);
        // In lists of 128, in an order that is not that of the disk.
        foreach (var part in Enumerable.Reverse(appended).Chunk(128)) await AppendAsync("fixed", writer, part);
        var checksum = Convert.ToHexStringLower(SHA256.HashData([.. digests.SelectMany(Convert.FromHexString)]));
        await CloseAsync("fixed", writer, appended.Count, reuse ? bytes : disk.Length, checksum);
        AddFile(name, disk.Length, checksum);
        return bytes;
    }

    /// <summary>An archive of files as the client sends it; <paramref name="blocks"/> are its pieces.</summary>
    public async Task<long> SendArchiveAsync(string name, IReadOnlyList<byte[]> blocks, byte[]? previousIndex = null)
    {
        var known = previousIndex is null ? [] : ReadIndex(previousIndex).Select(block => block.Digest).ToHashSet();
        var writer = await CreateDynamicAsync(name);
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long offset = 0, bytes = 0;
        var open = new List<(string, long)>();
        foreach (var block in blocks)
        {
            var digest = Hex(block);
            if (known.Add(digest))
            {
                await SendBlockAsync("dynamic", writer, block, Blob(block));
                bytes += block.Length;
            }
            open.Add((digest, offset));
            offset += block.Length;
            checksum.AppendData(BitConverter.GetBytes(offset));
            checksum.AppendData(Convert.FromHexString(digest));
            if (open.Count < 128) continue;
            await AppendAsync("dynamic", writer, [.. open]);
            open.Clear();
        }
        if (open.Count > 0) await AppendAsync("dynamic", writer, [.. open]);
        var hex = Convert.ToHexStringLower(checksum.GetHashAndReset());
        await CloseAsync("dynamic", writer, blocks.Count, offset, hex);
        AddFile(name, offset, hex);
        return bytes;
    }

    public byte[] Manifest() => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
    {
        ["backup-type"] = _type, ["backup-id"] = _id, ["backup-time"] = _time, ["files"] = _files, ["signature"] = null, ["unprotected"] = new { }
    });

    public async Task SendManifestAsync(byte[]? manifest = null)
    {
        var blob = Blob(manifest ?? Manifest());
        await SendAsync(HttpMethod.Post, $"/blob?file-name=index.json.blob&encoded-size={blob.Length}", blob);
    }

    public Task CommitAsync() => CallAsync(HttpMethod.Post, "/finish");

    public async Task FinishAsync()
    {
        await SendManifestAsync();
        await CommitAsync();
    }

    // ---- Restore ------------------------------------------------------------------------------------------------------------------

    public Task<byte[]> DownloadAsync(string name) => SendAsync(HttpMethod.Get, $"/download?file-name={name}");
    public async Task<byte[]> BlockAsync(string digest) => Unpack(await SendAsync(HttpMethod.Get, $"/chunk?digest={digest}"));

    /// <summary>Everything an index names, checked block by block.</summary>
    public async Task<byte[]> RestoreAsync(string name)
    {
        var index = ReadIndex(await DownloadAsync(name));
        var result = new byte[index.Count == 0 ? 0 : index[^1].End];
        await Parallel.ForEachAsync(Enumerable.Range(0, index.Count), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (position, _) =>
        {
            var block = await BlockAsync(index[position].Digest);
            Assert.Equal(index[position].Digest, Hex(block));
            var start = position == 0 ? 0 : index[position - 1].End;
            Assert.Equal(index[position].End - start, block.Length);
            block.CopyTo(result, start);
        });
        return result;
    }

    /// <summary>Cuts the line without a word.</summary>
    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _stream.DisposeAsync();
    }
}
