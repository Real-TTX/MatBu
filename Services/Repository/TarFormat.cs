using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MatBu.Services.Repository;

/// <summary>
/// An entry of a tar archive. MatBu reads and writes the format itself, because the one of .NET turns extended attributes into text and so destroys every
/// binary one (access lists, capabilities).
/// </summary>
public sealed record TarItem
{
    public const char File = '0', HardLink = '1', SymbolicLink = '2', CharacterDevice = '3', BlockDevice = '4', Folder = '5', Pipe = '6';

    public string Name { get; init; } = "";
    /// <summary>False when the name in the archive is not UTF-8.</summary>
    public bool IsNameText { get; init; } = true;
    public char Type { get; init; } = File;
    public long Size { get; init; }
    /// <summary>Nanoseconds since 1970.</summary>
    public long Modified { get; init; }
    public int Mode { get; init; }
    public long UserId { get; init; }
    public long GroupId { get; init; }
    public string Link { get; init; } = "";
    public uint Major { get; init; }
    public uint Minor { get; init; }
    public Dictionary<string, byte[]>? Attributes { get; init; }
    /// <summary>GNU's form for files with holes: the data is not the content.</summary>
    public bool IsSparse { get; init; }

    public bool HasData => Type is not (HardLink or SymbolicLink or CharacterDevice or BlockDevice or Folder or Pipe);
}

internal static class TarFormat
{
    public const int BlockLength = 512;
    public const string AttributePrefix = "SCHILY.xattr.";
    public const long LargestOctalSize = 0x1_FFFF_FFFF;
    public const long LargestOctalId = 0x1F_FFFF;

    /// <summary>A key ends at the first "=", so one within a name is written like GNU tar does it.</summary>
    public static string EncodeAttribute(string name) => AttributePrefix + name.Replace("%", "%25").Replace("=", "%3D");
    public static string DecodeAttribute(string key) => key[AttributePrefix.Length..].Replace("%3D", "=").Replace("%25", "%");

    public static long PaddingAfter(long length) => (BlockLength - length % BlockLength) % BlockLength;
}

/// <summary>Reads an archive from a stream, entry by entry: ustar, GNU (long names, large numbers) and PAX (times, attributes).</summary>
public sealed class TarItemReader(Stream input)
{
    private const int LongestHeader = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly byte[] _block = new byte[TarFormat.BlockLength];
    private readonly byte[] _skipped = new byte[64 * 1024];
    private Dictionary<string, byte[]> _global = [];
    private long _rest, _padding;
    private bool _isEnd;

    /// <summary>Bytes of the archive read so far: after <see cref="ReadNextAsync"/> the place where the data of the entry begins.</summary>
    public long Position { get; private set; }

    /// <summary>Null at the end mark. An archive that just stops is an <see cref="InvalidDataException"/>: whatever should have followed is missing.</summary>
    public async Task<TarItem?> ReadNextAsync(CancellationToken cancellationToken)
    {
        if (_isEnd) return null;
        await SkipAsync(_rest + _padding, cancellationToken);
        _rest = _padding = 0;
        var pax = new Dictionary<string, byte[]>(_global);
        byte[]? longName = null, longLink = null;
        while (true)
        {
            await FillAsync(_block, cancellationToken);
            if (_block.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                _isEnd = true;
                return null;
            }
            VerifyChecksum();
            var type = (char)_block[156];
            var size = Number(124, 12);
            if (size < 0) throw Damaged();
            switch (type)
            {
                case 'x' or 'g':
                    var records = ParsePax(await ReadSmallAsync(size, cancellationToken));
                    if (type == 'g') foreach (var (key, value) in records) _global[key] = value;
                    foreach (var (key, value) in records) pax[key] = value;
                    continue;
                case 'L':
                    longName = TrimZeros(await ReadSmallAsync(size, cancellationToken));
                    continue;
                case 'K':
                    longLink = TrimZeros(await ReadSmallAsync(size, cancellationToken));
                    continue;
                default:
                    var item = CreateItem(type, size, pax, longName, longLink);
                    // GNU: the list of the holes goes on in more headers before the data.
                    for (var isLonger = type == 'S' && _block[482] != 0; isLonger; isLonger = _block[504] != 0) await FillAsync(_block, cancellationToken);
                    _rest = item.HasData ? item.Size : 0;
                    _padding = TarFormat.PaddingAfter(_rest);
                    return item;
            }
        }
    }

    /// <summary>The data of the current entry; 0 at its end.</summary>
    public async Task<int> ReadDataAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_rest == 0) return 0;
        var read = await input.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _rest)], cancellationToken);
        if (read == 0) throw Incomplete();
        _rest -= read;
        Position += read;
        return read;
    }

    private TarItem CreateItem(char type, long size, Dictionary<string, byte[]> pax, byte[]? longName, byte[]? longLink)
    {
        var isUstar = _block.AsSpan(257, 6).SequenceEqual("ustar\0"u8);
        // For a file with holes "path" is a made-up name.
        var givenName = pax.GetValueOrDefault("GNU.sparse.name") ?? pax.GetValueOrDefault("path") ?? longName;
        var name = givenName ?? Field(0, 100).ToArray();
        if (isUstar && givenName is null && Field(345, 155) is { Length: > 0 } prefix) name = [.. prefix, (byte)'/', .. name];
        var isText = TryText(name, out var text);
        TryText(pax.GetValueOrDefault("linkpath") ?? longLink ?? Field(157, 100).ToArray(), out var link);
        if (type is '\0' or '7') type = TarItem.File;
        // How archives from before 1988 mark a folder.
        if (type == TarItem.File && text.EndsWith('/')) type = TarItem.Folder;
        var attributes = pax.Where(record => record.Key.StartsWith(TarFormat.AttributePrefix, StringComparison.Ordinal)).ToDictionary(record => TarFormat.DecodeAttribute(record.Key), record => record.Value);
        return new TarItem
        {
            Name = text,
            IsNameText = isText,
            Type = type,
            Size = PaxNumber("size") ?? size,
            Modified = pax.TryGetValue("mtime", out var time) ? ParseTime(Encoding.ASCII.GetString(time)) : FileTimes.FromSeconds(Number(136, 12), 0),
            Mode = (int)Number(100, 8) & 0xFFF,
            UserId = PaxNumber("uid") ?? Number(108, 8),
            GroupId = PaxNumber("gid") ?? Number(116, 8),
            Link = link,
            Major = type is TarItem.CharacterDevice or TarItem.BlockDevice ? (uint)Number(329, 8) : 0,
            Minor = type is TarItem.CharacterDevice or TarItem.BlockDevice ? (uint)Number(337, 8) : 0,
            Attributes = attributes.Count == 0 ? null : attributes,
            IsSparse = type == 'S' || pax.Keys.Any(key => key.StartsWith("GNU.sparse.", StringComparison.Ordinal))
        };

        long? PaxNumber(string key) => !pax.TryGetValue(key, out var value) ? null : long.TryParse(Encoding.ASCII.GetString(value), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : throw Damaged();
    }

    private static bool TryText(byte[] bytes, out string text)
    {
        try
        {
            text = Strict.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.UTF8.GetString(bytes);
            return false;
        }
    }

    private ReadOnlySpan<byte> Field(int offset, int length)
    {
        var field = _block.AsSpan(offset, length);
        var end = field.IndexOf((byte)0);
        return end < 0 ? field : field[..end];
    }

    /// <summary>Octal digits, or (GNU, for large values) a binary number whose first bit is set.</summary>
    private long Number(int offset, int length)
    {
        var field = _block.AsSpan(offset, length);
        if ((field[0] & 0x80) != 0)
        {
            // Two's complement: FF... is negative (a time before 1970).
            var value = (field[0] & 0x40) != 0 ? -1L : 0;
            value = value << 6 | (uint)(field[0] & 0x3F);
            foreach (var part in field[1..]) value = value << 8 | part;
            return value;
        }
        long result = 0;
        foreach (var digit in field)
        {
            if (digit is (byte)' ' && result == 0) continue;
            if (digit is 0 or (byte)' ') break;
            if (digit is < (byte)'0' or > (byte)'7') throw Damaged();
            result = result << 3 | (uint)(digit - '0');
        }
        return result;
    }

    private void VerifyChecksum()
    {
        long unsigned = 0, signed = 0;
        for (var index = 0; index < _block.Length; index++)
        {
            var value = index is >= 148 and < 156 ? (byte)' ' : _block[index];
            unsigned += value;
            signed += (sbyte)value;
        }
        var expected = Number(148, 8);
        if (expected != unsigned && expected != signed) throw Damaged();
    }

    private static Dictionary<string, byte[]> ParsePax(byte[] bytes)
    {
        var records = new Dictionary<string, byte[]>();
        for (var start = 0; start < bytes.Length;)
        {
            var rest = bytes.AsSpan(start);
            var space = rest.IndexOf((byte)' ');
            if (space <= 0 || !int.TryParse(rest[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= space + 1 || length > rest.Length || rest[length - 1] != '\n') throw Damaged();
            var record = rest[(space + 1)..(length - 1)];
            var equals = record.IndexOf((byte)'=');
            if (equals < 0) throw Damaged();
            records[Encoding.UTF8.GetString(record[..equals])] = record[(equals + 1)..].ToArray();
            start += length;
        }
        return records;
    }

    private static long ParseTime(string text)
    {
        var point = text.IndexOf('.');
        var fraction = point < 0 ? "" : text[(point + 1)..];
        if (!long.TryParse(point < 0 ? text : text[..point], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)) throw Damaged();
        var nanoseconds = 0L;
        if (fraction.Length > 0 && !long.TryParse(fraction.PadRight(9, '0')[..9], NumberStyles.None, CultureInfo.InvariantCulture, out nanoseconds)) throw Damaged();
        return FileTimes.FromSeconds(seconds, text.StartsWith('-') ? -nanoseconds : nanoseconds);
    }

    private static byte[] TrimZeros(byte[] bytes) => bytes.AsSpan().TrimEnd((byte)0).ToArray();

    private async Task<byte[]> ReadSmallAsync(long size, CancellationToken cancellationToken)
    {
        if (size > LongestHeader) throw Damaged();
        var bytes = new byte[size];
        await FillAsync(bytes, cancellationToken);
        await SkipAsync(TarFormat.PaddingAfter(size), cancellationToken);
        return bytes;
    }

    private async Task FillAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        if (await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken) < buffer.Length) throw Incomplete();
        Position += buffer.Length;
    }

    private async Task SkipAsync(long length, CancellationToken cancellationToken)
    {
        if (length > 0 && input.CanSeek)
        {
            if (input.Position + length > input.Length) throw Incomplete();
            input.Position += length;
            Position += length;
            return;
        }
        while (length > 0)
        {
            var read = await input.ReadAsync(_skipped.AsMemory(0, (int)Math.Min(length, _skipped.Length)), cancellationToken);
            if (read == 0) throw Incomplete();
            length -= read;
            Position += read;
        }
    }

    private static InvalidDataException Damaged() => new("Das Archiv ist beschädigt.");
    private static InvalidDataException Incomplete() => new("Das Archiv ist unvollständig.");
}

/// <summary>Writes an archive in the PAX format, which every tar since 2001 reads. What does not fit into the old header goes into a second one before it.</summary>
public sealed class TarItemWriter(Stream output)
{
    private long _rest, _padding;
    private int _number;

    public async Task WriteAsync(TarItem item, CancellationToken cancellationToken)
    {
        if (_rest > 0) throw new InvalidOperationException("The data of the last entry is not complete.");
        await PadAsync(cancellationToken);
        var pax = new ArrayBufferWriter<byte>();
        var name = Encoding.UTF8.GetBytes(item.Name);
        var link = Encoding.UTF8.GetBytes(item.Link);
        if (!FitsField(name)) AddRecord(pax, "path", name);
        if (!FitsField(link)) AddRecord(pax, "linkpath", link);
        var size = item.HasData ? item.Size : 0;
        if (size > TarFormat.LargestOctalSize) AddRecord(pax, "size", size.ToString(CultureInfo.InvariantCulture));
        if (item.UserId is < 0 or > TarFormat.LargestOctalId) AddRecord(pax, "uid", item.UserId.ToString(CultureInfo.InvariantCulture));
        if (item.GroupId is < 0 or > TarFormat.LargestOctalId) AddRecord(pax, "gid", item.GroupId.ToString(CultureInfo.InvariantCulture));
        var (seconds, nanoseconds) = FileTimes.ToSeconds(item.Modified);
        if (nanoseconds != 0 || seconds is < 0 or > TarFormat.LargestOctalSize) AddRecord(pax, "mtime", FormatTime(item.Modified));
        foreach (var (key, value) in item.Attributes ?? []) AddRecord(pax, TarFormat.EncodeAttribute(key), value);

        if (pax.WrittenCount > 0)
        {
            await output.WriteAsync(Header(Encoding.ASCII.GetBytes($"PaxHeaders/{++_number}"), [], 'x', pax.WrittenCount, 0x1A4, 0, 0, 0, 0, 0), cancellationToken);
            await output.WriteAsync(pax.WrittenMemory, cancellationToken);
            _padding = TarFormat.PaddingAfter(pax.WrittenCount);
            await PadAsync(cancellationToken);
        }
        await output.WriteAsync(Header(name, link, item.Type, size, item.Mode & 0xFFF, item.UserId, item.GroupId, seconds, item.Major, item.Minor), cancellationToken);
        _rest = size;
        _padding = TarFormat.PaddingAfter(size);
    }

    /// <summary>Exactly as many bytes as the entry announced have to come.</summary>
    public async Task WriteDataAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.Length > _rest) throw new InvalidOperationException("More data than announced.");
        await output.WriteAsync(data, cancellationToken);
        _rest -= data.Length;
    }

    /// <summary>What is still missing of the data as zeros, so the archive stays readable after an error.</summary>
    public async Task<long> FillAsync(CancellationToken cancellationToken)
    {
        var missing = _rest;
        var zeros = new byte[Math.Min(missing, 1024 * 1024)];
        while (_rest > 0) await WriteDataAsync(zeros.AsMemory(0, (int)Math.Min(_rest, zeros.Length)), cancellationToken);
        return missing;
    }

    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        if (_rest > 0) throw new InvalidOperationException("The data of the last entry is not complete.");
        await PadAsync(cancellationToken);
        await output.WriteAsync(new byte[2 * TarFormat.BlockLength], cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private async Task PadAsync(CancellationToken cancellationToken)
    {
        if (_padding > 0) await output.WriteAsync(new byte[_padding], cancellationToken);
        _padding = 0;
    }

    private static bool FitsField(byte[] value) => value.Length <= 100 && System.Text.Ascii.IsValid(value);

    private static byte[] Header(byte[] name, byte[] link, char type, long size, int mode, long user, long group, long seconds, uint major, uint minor)
    {
        var header = new byte[TarFormat.BlockLength];
        WriteName(0, name);
        WriteNumber(100, 8, mode);
        WriteNumber(108, 8, user is >= 0 and <= TarFormat.LargestOctalId ? user : 0);
        WriteNumber(116, 8, group is >= 0 and <= TarFormat.LargestOctalId ? group : 0);
        WriteNumber(124, 12, size <= TarFormat.LargestOctalSize ? size : 0);
        WriteNumber(136, 12, seconds is >= 0 and <= TarFormat.LargestOctalSize ? seconds : 0);
        header.AsSpan(148, 8).Fill((byte)' ');
        header[156] = (byte)type;
        WriteName(157, link);
        "ustar\000"u8.CopyTo(header.AsSpan(257));
        WriteNumber(329, 8, major & TarFormat.LargestOctalId);
        WriteNumber(337, 8, minor & TarFormat.LargestOctalId);
        long sum = 0;
        foreach (var value in header) sum += value;
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header.AsSpan(148));
        return header;

        // Readable for programs that do not know PAX; the real name stands in the header before.
        void WriteName(int offset, byte[] value)
        {
            for (var index = 0; index < Math.Min(100, value.Length); index++) header[offset + index] = value[index] < 0x80 ? value[index] : (byte)'_';
        }

        void WriteNumber(int offset, int length, long value) => Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(length - 1, '0')).CopyTo(header.AsSpan(offset));
    }

    private static string FormatTime(long nanoseconds)
    {
        var value = UInt128.CreateChecked(Int128.Abs(nanoseconds));
        return $"{(nanoseconds < 0 ? "-" : "")}{value / 1_000_000_000}.{(ulong)(value % 1_000_000_000):D9}".TrimEnd('0').TrimEnd('.');
    }

    private static void AddRecord(ArrayBufferWriter<byte> pax, string key, string value) => AddRecord(pax, key, Encoding.ASCII.GetBytes(value));

    /// <summary>"length key=value\n", where the length counts its own digits.</summary>
    private static void AddRecord(ArrayBufferWriter<byte> pax, string key, byte[] value)
    {
        var name = Encoding.UTF8.GetBytes(key);
        var content = name.Length + value.Length + 3;
        var length = content + 1;
        while (length != content + length.ToString(CultureInfo.InvariantCulture).Length) length = content + length.ToString(CultureInfo.InvariantCulture).Length;
        pax.Write(Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture)));
        pax.Write(" "u8);
        pax.Write(name);
        pax.Write("="u8);
        pax.Write(value);
        pax.Write("\n"u8);
    }
}
