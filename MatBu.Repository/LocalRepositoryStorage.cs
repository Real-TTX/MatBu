using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace MatBu.Services.Repository;

/// <summary>A repository in a folder of this computer (also a NAS share that is mounted there).</summary>
public sealed class LocalRepositoryStorage(string target, string folder = LocalRepositoryStorage.RepositoryFolder) : IRepositoryStorage
{
    public const string RepositoryFolder = "MatBu/repository";
    private const string Incoming = "incoming";
    private const int ReadLength = 1024 * 1024;
    /// <summary>
    /// What the disk has not got yet lies in memory that counts for the container and cannot be taken back. With little memory a pack is flushed in parts, with 1 GB and more in one.
    /// </summary>
    private static readonly long MostUnwritten = Math.Max(4 * 1024 * 1024, MemoryShare.Available / 16);
    private readonly string _target = Path.GetFullPath(target);
    private readonly string _root = Path.GetFullPath(Path.Combine(target, folder.Replace('/', Path.DirectorySeparatorChar)));

    public string Location => _root;
    public long ConnectionLosses => 0;

    public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => Task.FromResult(Directory.Exists(_target));

    public Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken) => Task.Run<IReadOnlyList<StorageEntry>>(() =>
    {
        var directory = new DirectoryInfo(Resolve(folder, allowRoot: true));
        if (!directory.Exists) return [];
        var entries = new List<StorageEntry>();
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(entry is FileInfo file ? new StorageEntry(file.Name, file.Length, false) : new StorageEntry(entry.Name, 0, true));
        }
        return entries;
    }, cancellationToken);

    public async Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken)
    {
        var full = Resolve(path);
        try
        {
            await using var stream = OpenForReading(full);
            if (stream.Length > maximumLength) throw new InvalidDataException($"Die Datei '{path}' ist unerwartet groß.");
            var content = new byte[stream.Length];
            await stream.ReadExactlyAsync(content, cancellationToken);
            return content;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public async Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        SafeFileHandle handle;
        try { handle = File.OpenHandle(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (DirectoryNotFoundException ex) { throw new FileNotFoundException(ex.Message, path, ex); }
        using (handle)
        {
            while (buffer.Length > 0)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken);
                if (read == 0) throw new EndOfStreamException($"Die Datei '{path}' ist kürzer als erwartet.");
                offset += read;
                buffer = buffer[read..];
            }
        }
    }

    public async Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken)
    {
        using var hash = new FileHash();
        return await ReadThroughAsync(path, hash, cancellationToken) ? (hash.Length, hash.Finish()) : null;
    }

    public async Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken)
    {
        FileStream stream;
        try { stream = OpenForReading(Resolve(path), bufferSize: 0); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        await using (stream)
        {
            PosixFile.DropFromCache(stream.SafeFileHandle);
            var buffer = ArrayPool<byte>.Shared.Rent(ReadLength);
            try
            {
                reader.Start(stream.Length);
                while (await stream.ReadAsync(buffer.AsMemory(0, ReadLength), cancellationToken) is var read and > 0) reader.Add(buffer.AsSpan(0, read));
                return true;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    public async Task WriteAsync(string path, FileContent content, string replacedTo, CancellationToken cancellationToken)
    {
        var final = Resolve(path);
        // Only what lies directly in the repository may create its folder. A share that is no longer mounted leaves the empty folder below it, and what were
        // written there would count as saved although the target does not have it.
        if (path.Contains('/') && !File.Exists(Path.Combine(_root, "repository.json"))) throw new IOException($"Das Repository in '{_root}' ist nicht da. Ist der Datenträger oder die Freigabe eingehängt?");
        if (await HasContentAsync(path, content, cancellationToken)) return;

        var partialPath = $"{Incoming}/{Guid.NewGuid():N}.partial";
        var partial = Resolve(partialPath);
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        try
        {
            await using (var output = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.Read,
                BufferSize = 0,
                Options = FileOptions.Asynchronous
            }))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(FileContent.PieceLength);
                long flushed = 0;
                try
                {
                    for (long position = 0; position < content.Length; position += FileContent.PieceLength)
                    {
                        var piece = buffer.AsMemory(0, (int)Math.Min(FileContent.PieceLength, content.Length - position));
                        content.Read(position, piece.Span);
                        await output.WriteAsync(piece, cancellationToken);
                        if (output.Position - flushed < MostUnwritten) continue;
                        output.Flush(flushToDisk: true);
                        flushed = output.Position;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                output.Flush(flushToDisk: true);
            }

            var written = await HashAsync(partialPath, cancellationToken);
            if (written is null || written.Value.Hash != content.Hash)
                throw new IOException($"Die Datei '{path}' kam nicht so am Ziel an, wie sie geschrieben wurde.");
            var folder = Path.GetDirectoryName(final)!;
            Directory.CreateDirectory(folder);
            // Something else has this name: damaged, or just written by someone else. It goes only now that its replacement is complete.
            if (File.Exists(final))
            {
                if (await HasContentAsync(path, content, cancellationToken))
                {
                    File.Delete(partial);
                    return;
                }
                await MoveAsync(path, replacedTo, cancellationToken);
            }
            File.Move(partial, final, overwrite: false);
            PosixFile.FlushFolder(folder);
        }
        catch
        {
            try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>A file that cannot be read does not have it: it is replaced like a damaged one.</summary>
    private async Task<bool> HasContentAsync(string path, FileContent content, CancellationToken cancellationToken)
    {
        if (!File.Exists(Resolve(path))) return false;
        try { return await HashAsync(path, cancellationToken) is { } present && present.Length == content.Length && present.Hash == content.Hash; }
        catch (IOException) { return false; }
    }

    public Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        var source = Resolve(from);
        var destination = Resolve(to);
        if (!File.Exists(source)) return Task.FromResult(false);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) destination += "." + Guid.NewGuid().ToString("N")[..8];
        File.Move(source, destination, overwrite: false);
        PosixFile.FlushFolder(Path.GetDirectoryName(destination)!);
        return Task.FromResult(true);
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        try { File.Delete(Resolve(path)); }
        catch (DirectoryNotFoundException) { }
        return Task.CompletedTask;
    }

    public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken)
    {
        try { Directory.Delete(Resolve(folder), recursive: false); }
        catch (IOException) { }
        return Task.CompletedTask;
    }

    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken) => Task.FromResult(FolderSpace.Of(_root));

    // A mounted share that hangs or comes back answers with these; a full disk, a missing right or a read-only file system stays as it is.
    public bool IsTransient(Exception exception)
    {
        if (exception is not IOException || exception is RepositoryException or FileNotFoundException or DirectoryNotFoundException or EndOfStreamException) return false;
        var code = exception.HResult & 0xFFFF;
        if (OperatingSystem.IsWindows()) return code is not (0x27 or 0x70 or 0x13 or 0x05);
        return exception.HResult is not (28 or 122 or 30 or 13 or 1);
    }

    public bool IsUnreadable(Exception exception) => false;

    public void Dispose() { }

    private static FileStream OpenForReading(string path, int bufferSize = ReadLength) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
        BufferSize = bufferSize,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    });

    private string Resolve(string path, bool allowRoot = false)
    {
        if (path.Length == 0 && allowRoot) return _root;
        if (path.Length == 0 || path.Split('/').Any(segment => segment is "" or "." or ".." || segment.Contains('\\')))
            throw new ArgumentException($"Ungültiger Pfad im Repository: '{path}'.", nameof(path));
        return Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
    }
}
