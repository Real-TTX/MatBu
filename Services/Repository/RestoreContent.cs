namespace MatBu.Services.Repository;

/// <summary>
/// What every target needs to write only what is different, whatever its files look like: names that are safe, the comparison of a file that is there with the
/// blocks it should have, and its content in pieces that may be written in any order.
/// </summary>
public static class RestoreContent
{
    private static readonly char[] InvalidOnWindows = [.. Path.GetInvalidFileNameChars().Union("\\/:*?\"<>|")];
    private static readonly string[] DevicesOfWindows = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. Enumerable.Range(0, 10).SelectMany(number => new[] { "COM" + number, "LPT" + number })];
    // The longest block of nothing but zeros, as files with holes consist of.
    private static readonly ChunkId ZeroBlock = ChunkId.Of(new byte[FastCdc.Maximum]);

    private const string PartialStart = ".matbu-";
    public const string PartialEnding = ".partial";

    /// <summary>The name of a file until it is complete: short, so it fits wherever the real one does, and one that nobody else gives, so what was left over can be removed.</summary>
    public static string NewPartialName() => $"{PartialStart}{Guid.NewGuid():N}{PartialEnding}";

    public static bool IsPartialName(string name) =>
        name.Length == PartialStart.Length + 32 + PartialEnding.Length && name.StartsWith(PartialStart, StringComparison.Ordinal) && name.EndsWith(PartialEnding, StringComparison.Ordinal)
        && name.AsSpan(PartialStart.Length, 32).IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>Reads exactly this many bytes at this place of the file that is there.</summary>
    public delegate ValueTask ReadPiece(long offset, Memory<byte> buffer, CancellationToken cancellationToken);
    public delegate ValueTask WritePiece(long offset, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>
    /// Refuses a path that could lead out of the folder things are restored to ("..", an absolute path), whatever wrote it into the version, and on Windows (and shares,
    /// <paramref name="forWindows"/>) one the system would understand as something else.
    /// </summary>
    public static void EnsureSafe(string path, bool forWindows)
    {
        foreach (var name in path.Split('/'))
        {
            if (name is "" or "." or ".." || name.Contains('\0')) throw new InvalidDataException("Der Pfad ist unzulässig und wurde nicht wiederhergestellt");
            if (forWindows && (name.IndexOfAny(InvalidOnWindows) >= 0 || name[^1] is '.' or ' ' || DevicesOfWindows.Contains(name.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Den Namen „{name}“ erlaubt das Ziel nicht");
        }
    }

    /// <summary>The progress of a file that is written and then read back to be compared. Both take a similar time, so each is one half of the way.</summary>
    public static (Action<long>? Writing, Action<long>? ReadingBack) InHalves(long size, Action<long>? advanced) =>
        advanced is null ? (null, null) : (position => advanced(position / 2), position => advanced((size + position) / 2));

    /// <summary>Whether a file of the right size already has exactly the content of the entry. Stops at the first difference.</summary>
    public static async Task<bool> IsSameAsync(ManifestEntry entry, RepositoryReader reader, ReadPiece read, Action<long>? advanced, CancellationToken cancellationToken)
    {
        long offset = 0;
        var buffer = Array.Empty<byte>();
        await foreach (var chunk in reader.ContentAsync(entry, cancellationToken))
        {
            if (offset + chunk.Length > entry.Size) return false;
            if (buffer.Length < chunk.Length) buffer = new byte[Math.Max(chunk.Length, Math.Min(entry.Size, FastCdc.Normal))];
            await read(offset, buffer.AsMemory(0, chunk.Length), cancellationToken);
            if (ChunkId.Of(buffer.AsSpan(0, chunk.Length)) != chunk.Id) return false;
            offset += chunk.Length;
            advanced?.Invoke(offset);
        }
        return offset == entry.Size;
    }

    /// <summary>
    /// The whole content of the entry through <paramref name="write"/>: from the file that is already there where a block of it is right (<paramref name="old"/>, null = there
    /// is none), everything else from the repository. Blocks of zeros are left out; the caller sets the length at the end, which leaves holes. Every block
    /// is compared with its name before it is written.
    /// </summary>
    public static async Task WriteAsync(ManifestEntry entry, RepositoryReader reader, (ReadPiece Read, long Length)? old, WritePiece write, Action<long>? advanced, CancellationToken cancellationToken)
    {
        long offset = 0;
        await foreach (var (place, chunk, content) in reader.ReadPlacesAsync(WantedAsync(), cancellationToken))
        {
            var piece = content ?? throw RepositoryReader.Damaged(chunk.Id);
            if (piece.Length != chunk.Length) throw new InvalidDataException("Ein Block hat eine andere Länge als in der Version angegeben");
            await WriteUnlessZeroAsync(place, piece);
            advanced?.Invoke(place + chunk.Length);
        }
        if (offset != entry.Size) throw new InvalidDataException("Die Größe der Datei passt nicht zu ihren Blöcken");

        async IAsyncEnumerable<(long, ChunkRef)> WantedAsync()
        {
            var buffer = Array.Empty<byte>();
            await foreach (var chunk in reader.ContentAsync(entry, cancellationToken))
            {
                var place = offset;
                offset += chunk.Length;
                if (offset > entry.Size) break;
                if (chunk.Length == FastCdc.Maximum && chunk.Id == ZeroBlock) continue;
                if (old is { } existing && offset <= existing.Length)
                {
                    if (buffer.Length < chunk.Length) buffer = new byte[Math.Max(chunk.Length, Math.Min(entry.Size, FastCdc.Normal))];
                    var piece = buffer.AsMemory(0, chunk.Length);
                    await existing.Read(place, piece, cancellationToken);
                    if (ChunkId.Of(piece.Span) == chunk.Id)
                    {
                        await WriteUnlessZeroAsync(place, piece);
                        advanced?.Invoke(offset);
                        continue;
                    }
                }
                yield return (place, chunk);
            }
        }

        ValueTask WriteUnlessZeroAsync(long place, ReadOnlyMemory<byte> content) =>
            content.Span.IndexOfAnyExcept((byte)0) < 0 ? ValueTask.CompletedTask : write(place, content, cancellationToken);
    }
}
