namespace MatBu.Services.Repository;

/// <summary>
/// Metadata blocks that were seen lately, on this computer: the manifest of the last version is needed at every run and must not come over the line (or from
/// a sleeping NAS) every time. A block in the cache is checked like any other, so a damaged file only costs a new read.
/// </summary>
public sealed class MetadataCache(string folder, long limitBytes = 512L * 1024 * 1024)
{
    private readonly Lock _gate = new();
    private long _size = -1;

    public StoredChunk? TryGet(ChunkId id)
    {
        var path = PathOf(id);
        try
        {
            var bytes = File.ReadAllBytes(path);
            var header = PackFormat.ReadRecordHeader(bytes);
            if (header.Id != id || bytes.Length != PackFormat.RecordHeaderLength + header.StoredLength) throw new InvalidDataException();
            var chunk = new StoredChunk(id, ChunkKind.Metadata, header.Encoding, header.RawLength, bytes.AsMemory(PackFormat.RecordHeaderLength));
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            return chunk;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (InvalidDataException)
        {
            Remove(id);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Add(StoredChunk chunk)
    {
        var path = PathOf(chunk.Id);
        try
        {
            if (File.Exists(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var partial = $"{path}.{Guid.NewGuid():N}.tmp";
            var header = new byte[PackFormat.RecordHeaderLength];
            PackFormat.WriteRecordHeader(header, chunk);
            using (var output = File.Create(partial, 4096))
            {
                output.Write(header);
                output.Write(chunk.Data.Span);
            }
            File.Move(partial, path, overwrite: true);
            Grow(header.Length + chunk.Data.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a cache that cannot be written is only slower */ }
    }

    public void Remove(ChunkId id)
    {
        try { File.Delete(PathOf(id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Grow(long bytes)
    {
        lock (_gate)
        {
            if (_size < 0) _size = Files().Sum(file => file.Length);
            else _size += bytes;
            if (_size <= limitBytes) return;
            // Down to 80 %, so that this does not happen again with the next block.
            foreach (var file in Files().OrderBy(file => file.LastAccessTimeUtc))
            {
                if (_size <= limitBytes / 5 * 4) break;
                var length = file.Length;
                try
                {
                    file.Delete();
                    _size -= length;
                }
                catch (IOException) { }
            }
        }
    }

    private IReadOnlyList<FileInfo> Files() =>
        Directory.Exists(folder) ? [.. new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)] : [];

    private string PathOf(ChunkId id)
    {
        var name = id.ToString();
        return Path.Combine(folder, name[..2], name);
    }
}
