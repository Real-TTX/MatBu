using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MatBu.Services.Repository;

public enum EntryType { File, Folder, SymbolicLink, HardLink, Pipe, Device }

/// <summary>A file, folder or link of a version. Times are nanoseconds since 1970 (UTC); what a source does not know stays null.</summary>
public sealed record ManifestEntry
{
    /// <summary>The folder it lies in, with "/", without a leading one; empty for the top.</summary>
    public string Folder { get; init; } = "";
    public string Name { get; init; } = "";
    public EntryType Type { get; init; }
    public long Size { get; init; }
    public long Modified { get; init; }
    /// <summary>The time of the last change of the entry itself (Linux ctime, SMB ChangeTime); 0 = unknown.</summary>
    public long Changed { get; init; }
    /// <summary>Inode or file id; 0 = unknown.</summary>
    public ulong FileId { get; init; }
    /// <summary>Permission bits (Linux).</summary>
    public int? Mode { get; init; }
    public long? UserId { get; init; }
    public long? GroupId { get; init; }
    /// <summary>DOS attributes (Windows, SMB).</summary>
    public int? Attributes { get; init; }
    /// <summary>The target of a symbolic link, or the path (in this version) of the file a hard link belongs to.</summary>
    public string? Link { get; init; }
    /// <summary>Major and minor number of a device.</summary>
    public long? Device { get; init; }
    public IReadOnlyDictionary<string, byte[]>? ExtendedAttributes { get; init; }
    public string? Warning { get; init; }
    /// <summary>The blocks of a file, in order; for very long files they lie in <see cref="Lists"/> instead.</summary>
    public IReadOnlyList<ChunkRef> Content { get; init; } = [];
    public IReadOnlyList<ChunkId> Lists { get; init; } = [];

    public string Path => Folder.Length == 0 ? Name : Folder + "/" + Name;
    public bool HasContent => Content.Count > 0 || Lists.Count > 0;

    public int CompareTo(string folder, string name)
    {
        var result = ManifestOrder.CompareFolders(Folder, folder);
        return result != 0 ? result : string.CompareOrdinal(Name, name);
    }
}

/// <summary>
/// The order of a manifest: folder by folder (a folder before those inside it), and by name within a folder. All entries of one folder stand together, so
/// a folder can be listed without reading what lies below it, and a scan that lists one folder after the other delivers exactly this order.
/// </summary>
public static class ManifestOrder
{
    public static int CompareFolders(string left, string right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var index = 0; index < length; index++)
        {
            if (left[index] == right[index]) continue;
            // "/" ends a name and therefore comes before every other character: "a/b" < "a-b".
            if (left[index] == '/') return -1;
            if (right[index] == '/') return 1;
            return left[index].CompareTo(right[index]);
        }
        return left.Length.CompareTo(right.Length);
    }

    public static int Compare(ManifestEntry left, ManifestEntry right) => left.CompareTo(right.Folder, right.Name);

    /// <summary>Whether <paramref name="folder"/> is <paramref name="parent"/> or lies below it.</summary>
    public static bool IsWithin(string folder, string parent) =>
        parent.Length == 0 || folder.StartsWith(parent, StringComparison.Ordinal) && (folder.Length == parent.Length || folder[parent.Length] == '/');

    public static (string Folder, string Name) Split(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? ("", path) : (path[..slash], path[(slash + 1)..]);
    }
}

/// <summary>Up to 4,096 blocks of a long file or disk as one metadata block: "MBLIST01", then 32 bytes name and 4 bytes length per block.</summary>
public static class ChunkList
{
    public const int MaximumCount = 4096;
    private const int EntryLength = ChunkId.Size + 4;
    private static ReadOnlySpan<byte> Magic => "MBLIST01"u8;

    public static byte[] Encode(IReadOnlyList<ChunkRef> chunks)
    {
        if (chunks.Count > MaximumCount) throw new ArgumentException("A list holds at most 4096 blocks.", nameof(chunks));
        var bytes = new byte[Magic.Length + chunks.Count * EntryLength];
        Magic.CopyTo(bytes);
        for (var index = 0; index < chunks.Count; index++)
        {
            var row = bytes.AsSpan(Magic.Length + index * EntryLength);
            chunks[index].Id.CopyTo(row);
            BinaryPrimitives.WriteUInt32LittleEndian(row[ChunkId.Size..], (uint)chunks[index].Length);
        }
        return bytes;
    }

    public static ChunkRef[] Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Magic.Length || !bytes[..Magic.Length].SequenceEqual(Magic) || (bytes.Length - Magic.Length) % EntryLength != 0)
            throw new InvalidDataException("Eine Blockliste ist beschädigt.");
        var chunks = new ChunkRef[(bytes.Length - Magic.Length) / EntryLength];
        for (var index = 0; index < chunks.Length; index++)
        {
            var row = bytes.Slice(Magic.Length + index * EntryLength, EntryLength);
            chunks[index] = new ChunkRef(new ChunkId(row[..ChunkId.Size]), (int)BinaryPrimitives.ReadUInt32LittleEndian(row[ChunkId.Size..]));
        }
        return chunks;
    }
}

/// <summary>One line of JSON per entry, with short names because there are millions of them (docs/REPOSITORY-FORMAT.md).</summary>
public static class ManifestCodec
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };
    private const string TypeLetters = "fdlhpk";

    public static void Write(IBufferWriter<byte> output, ManifestEntry entry)
    {
        using (var json = new Utf8JsonWriter(output, WriterOptions))
        {
            json.WriteStartObject();
            json.WriteString("d"u8, entry.Folder);
            json.WriteString("n"u8, entry.Name);
            json.WriteString("t"u8, TypeLetters.AsSpan((int)entry.Type, 1));
            if (entry.Size != 0) json.WriteNumber("s"u8, entry.Size);
            json.WriteNumber("m"u8, entry.Modified);
            if (entry.Changed != 0) json.WriteNumber("c"u8, entry.Changed);
            if (entry.FileId != 0) json.WriteNumber("i"u8, entry.FileId);
            if (entry.Mode is { } mode) json.WriteNumber("o"u8, mode);
            if (entry.UserId is { } user) json.WriteNumber("u"u8, user);
            if (entry.GroupId is { } group) json.WriteNumber("g"u8, group);
            if (entry.Attributes is { } attributes) json.WriteNumber("a"u8, attributes);
            if (entry.Link is { } link) json.WriteString("l"u8, link);
            if (entry.Device is { } device) json.WriteNumber("k"u8, device);
            if (entry.Warning is { } warning) json.WriteString("w"u8, warning);
            if (entry.ExtendedAttributes is { Count: > 0 } extended)
            {
                json.WriteStartObject("x"u8);
                foreach (var (name, value) in extended.OrderBy(pair => pair.Key, StringComparer.Ordinal)) json.WriteBase64String(name, value);
                json.WriteEndObject();
            }
            if (entry.Content.Count > 0)
            {
                json.WriteStartArray("b"u8);
                Span<char> hex = stackalloc char[ChunkId.Size * 2];
                Span<byte> hash = stackalloc byte[ChunkId.Size];
                foreach (var chunk in entry.Content)
                {
                    chunk.Id.CopyTo(hash);
                    Convert.TryToHexStringLower(hash, hex, out _);
                    json.WriteStringValue(hex);
                    json.WriteNumberValue(chunk.Length);
                }
                json.WriteEndArray();
            }
            if (entry.Lists.Count > 0)
            {
                json.WriteStartArray("bl"u8);
                foreach (var list in entry.Lists) json.WriteStringValue(list.ToString());
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        output.Write("\n"u8);
    }

    public static List<ManifestEntry> Read(ReadOnlySpan<byte> chunk)
    {
        var entries = new List<ManifestEntry>();
        foreach (var range in Lines(chunk)) entries.Add(ReadEntry(chunk[range]));
        return entries;
    }

    private static List<Range> Lines(ReadOnlySpan<byte> chunk)
    {
        var lines = new List<Range>();
        var start = 0;
        while (start < chunk.Length)
        {
            var length = chunk[start..].IndexOf((byte)'\n');
            if (length < 0) throw new InvalidDataException("Ein Teil des Inhaltsverzeichnisses ist unvollständig.");
            lines.Add(start..(start + length));
            start += length + 1;
        }
        return lines;
    }

    private static ManifestEntry ReadEntry(ReadOnlySpan<byte> line)
    {
        string folder = "", name = "";
        string? link = null, warning = null;
        var type = EntryType.File;
        long size = 0, modified = 0, changed = 0;
        ulong fileId = 0;
        int? mode = null, attributes = null;
        long? user = null, group = null, device = null;
        Dictionary<string, byte[]>? extended = null;
        List<ChunkRef>? content = null;
        List<ChunkId>? lists = null;

        var json = new Utf8JsonReader(line);
        try
        {
            json.Read();
            while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
            {
                // The names are at most two characters; anything unknown comes from a newer version and is skipped.
                var key = json.ValueSpan.Length switch { 1 => json.ValueSpan[0], 2 when json.ValueTextEquals("bl"u8) => (byte)'L', _ => (byte)0 };
                json.Read();
                switch (key)
                {
                    case (byte)'d': folder = json.GetString()!; break;
                    case (byte)'n': name = json.GetString()!; break;
                    case (byte)'t':
                        var letter = TypeLetters.IndexOf(json.GetString()!, StringComparison.Ordinal);
                        if (letter < 0) throw new InvalidDataException("Unbekannte Art eines Eintrags.");
                        type = (EntryType)letter;
                        break;
                    case (byte)'s': size = json.GetInt64(); break;
                    case (byte)'m': modified = json.GetInt64(); break;
                    case (byte)'c': changed = json.GetInt64(); break;
                    case (byte)'i': fileId = json.GetUInt64(); break;
                    case (byte)'o': mode = json.GetInt32(); break;
                    case (byte)'u': user = json.GetInt64(); break;
                    case (byte)'g': group = json.GetInt64(); break;
                    case (byte)'a': attributes = json.GetInt32(); break;
                    case (byte)'l': link = json.GetString(); break;
                    case (byte)'k': device = json.GetInt64(); break;
                    case (byte)'w': warning = json.GetString(); break;
                    case (byte)'x':
                        extended = [];
                        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
                        {
                            var attribute = json.GetString()!;
                            json.Read();
                            extended[attribute] = json.GetBytesFromBase64();
                        }
                        break;
                    case (byte)'b':
                        content = [];
                        while (json.Read() && json.TokenType == JsonTokenType.String)
                        {
                            var id = ReadId(ref json);
                            json.Read();
                            content.Add(new ChunkRef(id, json.GetInt32()));
                        }
                        break;
                    case (byte)'L':
                        lists = [];
                        while (json.Read() && json.TokenType == JsonTokenType.String) lists.Add(ReadId(ref json));
                        break;
                    default: json.Skip(); break;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { throw new InvalidDataException("Ein Eintrag des Inhaltsverzeichnisses ist beschädigt.", ex); }

        return new ManifestEntry
        {
            Folder = folder, Name = name, Type = type, Size = size, Modified = modified, Changed = changed, FileId = fileId, Mode = mode, UserId = user, GroupId = group,
            Attributes = attributes, Link = link, Device = device, Warning = warning, ExtendedAttributes = extended, Content = content ?? [], Lists = lists ?? []
        };
    }

    /// <summary>Only the blocks an area of the manifest names; the fast way for checks and cleanup, which walk through millions of entries.</summary>
    public static void ReadReferences(ReadOnlySpan<byte> chunk, List<ChunkId> content, List<ChunkId> lists)
    {
        foreach (var range in Lines(chunk))
        {
            var json = new Utf8JsonReader(chunk[range]);
            try
            {
                json.Read();
                while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
                {
                    var isContent = json.ValueTextEquals("b"u8);
                    var isList = !isContent && json.ValueTextEquals("bl"u8);
                    json.Read();
                    if (isContent)
                        while (json.Read() && json.TokenType == JsonTokenType.String)
                        {
                            content.Add(ReadId(ref json));
                            json.Read();
                        }
                    else if (isList)
                        while (json.Read() && json.TokenType == JsonTokenType.String) lists.Add(ReadId(ref json));
                    else json.Skip();
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw new InvalidDataException("Ein Eintrag des Inhaltsverzeichnisses ist beschädigt.", ex); }
        }
    }

    private static ChunkId ReadId(ref Utf8JsonReader json)
    {
        Span<byte> hash = stackalloc byte[ChunkId.Size];
        if (json.HasValueSequence || Convert.FromHexString(json.ValueSpan, hash, out _, out var written) != OperationStatus.Done || written != ChunkId.Size)
            throw new InvalidDataException("Ein Eintrag des Inhaltsverzeichnisses nennt einen ungültigen Block.");
        return new ChunkId(hash);
    }
}

/// <summary>
/// Cuts the manifest into metadata blocks. Like the content of files it is cut where the entries say so (about every 1,000th path), so an area in which
/// nothing changed becomes the same block again and is neither sent nor stored a second time.
/// </summary>
public sealed class ManifestWriter(Func<StoredChunk, CancellationToken, Task> store)
{
    private const int MinimumLength = 64 * 1024;
    private const int MaximumLength = 1024 * 1024;
    private readonly ArrayBufferWriter<byte> _open = new(128 * 1024);
    private readonly List<ManifestRef> _finished = [];
    private (string Folder, string Name)? _first;
    private ManifestEntry? _last;

    public IReadOnlyList<ManifestRef> Finished => _finished;
    /// <summary>The last entry that lies in a finished block; a later run may continue after it.</summary>
    public (string Folder, string Name)? FinishedUpTo { get; private set; }

    /// <summary>Continues with the finished blocks of an interrupted run.</summary>
    public void Continue(IReadOnlyList<ManifestRef> finished) => _finished.AddRange(finished);

    public async Task AddAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        if (_last is { } last && ManifestOrder.Compare(last, entry) >= 0)
            throw new InvalidOperationException($"The entries are not in order: '{entry.Path}' after '{last.Path}'.");
        _first ??= (entry.Folder, entry.Name);
        _last = entry;
        ManifestCodec.Write(_open, entry);
        if (_open.WrittenCount >= MaximumLength || _open.WrittenCount >= MinimumLength && IsCut(entry)) await CloseAsync(cancellationToken);
    }

    public Task FinishAsync(CancellationToken cancellationToken) => CloseAsync(cancellationToken);

    private async Task CloseAsync(CancellationToken cancellationToken)
    {
        if (_first is not { } first) return;
        var content = _open.WrittenSpan.ToArray();
        _open.ResetWrittenCount();
        _first = null;
        var chunk = ChunkCodec.Encode(ChunkKind.Metadata, content);
        await store(chunk, cancellationToken);
        _finished.Add(new ManifestRef { Folder = first.Folder, Name = first.Name, Id = chunk.Id, Length = content.Length });
        FinishedUpTo = (_last!.Folder, _last.Name);
    }

    private static bool IsCut(ManifestEntry entry)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(entry.Path), hash);
        return hash[0] == 0 && (hash[1] & 0b1100_0000) == 0;
    }
}
