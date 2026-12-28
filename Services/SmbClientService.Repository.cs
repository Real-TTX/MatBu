using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using MatBu.Services.Repository;
using SMBLibrary;
using SMBLibrary.Client;
using SmbFileAttributes = SMBLibrary.FileAttributes;

namespace MatBu.Services;

/// <summary>
/// The folders of a repository on a share that are known to exist, so a pack does not cost a question per level of its path. Forgotten after a lost
/// connection and as soon as the server does not find one of them.
/// </summary>
internal sealed class SmbFolderCache(string root)
{
    private readonly ConcurrentDictionary<string, bool> _known = new(StringComparer.OrdinalIgnoreCase);
    private long _losses;

    /// <summary>The folder of the repository, from the share on.</summary>
    public string Root => root;
    public bool Contains(string path) => _known.ContainsKey(path);
    public void Add(string path) => _known[path] = true;
    public void Forget() => _known.Clear();

    public void ForgetAfterLoss(long losses)
    {
        if (Interlocked.Exchange(ref _losses, losses) != losses) _known.Clear();
    }
}

/// <summary>What a repository on a share needs (<see cref="SmbRepositoryStorage"/>). "location" is the folder of the repository, paths in it are written with "/".</summary>
public sealed partial class SmbClientService
{
    /// <summary>How often a connection to this share broke or could not be made since the start, whoever used it.</summary>
    internal long ConnectionLosses(SmbLocation location) => _sessions.LossesOf(location.Server, location.ShareName);

    internal Task<bool> FolderExistsAsync(string location, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share => share.FolderExists(share.FullPath("")), cancellationToken);

    /// <summary>The content of a folder, complete or not at all; empty when there is none.</summary>
    internal Task<IReadOnlyList<StorageEntry>> ListFolderAsync(string location, string folder, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share => share.List(share.FullPath(folder)), cancellationToken);

    /// <summary>A complete file; null when it does not exist. Continues after a lost connection.</summary>
    internal Task<byte[]?> ReadFileAsync(string location, string path, int maximumLength, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        byte[]? content = null;
        var done = 0;
        return RunAsync(location, credential, share =>
        {
            using var file = share.TryOpenForReading(share.FullPath(path));
            if (file is null) return null;
            var length = file.Length;
            if (length > maximumLength) throw new InvalidDataException($"Die Datei '{path}' ist unerwartet groß.");
            if (content?.Length != length)
            {
                content = new byte[length];
                done = 0;
            }
            while (done < content.Length) done += file.Read(done, content.AsMemory(done), path, cancellationToken);
            return content;
        }, cancellationToken, () => done);
    }

    /// <summary>Fills the whole buffer. <see cref="FileNotFoundException"/> without the file, <see cref="EndOfStreamException"/> when it is too short.</summary>
    internal async Task ReadRangeAsync(string location, string path, long offset, Memory<byte> buffer, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var done = 0;
        await RunAsync(location, credential, share =>
        {
            using var file = share.TryOpenForReading(share.FullPath(path)) ?? throw new FileNotFoundException($"Die Datei '{path}' gibt es auf der Freigabe nicht.", path);
            while (done < buffer.Length) done += file.Read(offset + done, buffer[done..], path, cancellationToken);
            return true;
        }, cancellationToken, () => done);
    }

    /// <summary>Hands over a file from its start to its end, read over the connection; false when it does not exist. Continues after a lost connection.</summary>
    internal Task<bool> ReadThroughAsync(string location, string path, IFileReader reader, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        long known = -1, position = 0;
        return RunAsync(location, credential, share =>
        {
            using var file = share.TryOpenForReading(share.FullPath(path));
            if (file is null) return false;
            var length = file.Length;
            // For the first time, or not the file from before the connection was lost.
            if (length != known)
            {
                (known, position) = (length, 0);
                reader.Start(length);
            }
            while (position < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = file.Read(position, (int)Math.Min(file.ReadSlice, length - position));
                reader.Add(data);
                position += data.Length;
            }
            return true;
        }, cancellationToken, () => position);
    }

    /// <summary>
    /// Writes "incoming/&lt;guid&gt;.partial", flushes, reads it back, compares it and gives it its name, by the rule of <see cref="IRepositoryStorage.WriteAsync"/>.
    /// Afterwards <paramref name="unfinished"/> names the partial files that may still be there, whether it succeeded or not; the caller removes them.
    /// </summary>
    internal Task PublishAsync(string location, string path, IReadOnlyList<ReadOnlyMemory<byte>> content, ChunkId hash, string replacedTo, List<string> unfinished,
        SmbFolderCache folders, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var publication = new Publication(path, content, hash, replacedTo, unfinished, folders);
        return RunAsync(location, credential, share =>
        {
            publication.Run(share, cancellationToken);
            return true;
        }, cancellationToken, () => publication.Reached);
    }

    /// <summary>Gives a file a new name and creates the folder of it; false when there is no such file. If the name is taken, the file gets a similar one.</summary>
    internal Task<bool> MoveFileAsync(string location, string from, string to, SmbFolderCache folders, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        string? sentTo = null;
        return RunAsync(location, credential, share => share.Move(share.FullPath(from), share.FullPath(to), folders, ref sentTo), cancellationToken);
    }

    /// <summary>Deletes a file and reports an error if the server did not confirm it; a missing one is fine.</summary>
    internal Task DeleteFileAsync(string location, string path, (string Username, string Password)? credential, CancellationToken cancellationToken, int repeats = int.MaxValue) =>
        RunAsync(location, credential, share => { share.DeleteConfirmed(share.FullPath(path)); return true; }, cancellationToken, repeats: repeats);

    /// <summary>Deletes a folder if it is empty; every other one stays as it is.</summary>
    internal Task DeleteEmptyFolderAsync(string location, string folder, SmbFolderCache folders, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share =>
        {
            folders.Forget();
            share.DeleteEmptyFolder(share.FullPath(folder));
            return true;
        }, cancellationToken);

    /// <summary>Free and total space where the folder lies (or will lie); null when the server does not say, or says nonsense.</summary>
    internal Task<StorageSpace?> GetSpaceAsync(string location, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share => share.GetSpace(), cancellationToken, repeats: 1);

    /// <summary>
    /// One file on its way to its final name. <see cref="Run"/> starts again on a new connection after an error; what an earlier try achieved is looked up at the
    /// server, never assumed. Two things make that safe: a byte of a partial file is only ever written with the one value it is to have (whoever has to start again
    /// takes a new file), so a request of the lost connection that the server carries out late does no harm; and the complete file is read back on the same
    /// connection that then renames it.
    /// </summary>
    private sealed class Publication(string path, IReadOnlyList<ReadOnlyMemory<byte>> content, ChunkId hash, string replacedTo, List<string> unfinished, SmbFolderCache folders)
    {
        private const int MaximumRenames = 4;
        private readonly long _length = content.Sum(part => (long)part.Length);
        private readonly bool _isInRoot = !path.Contains('/');
        private string? _partial;
        private long _written;
        // Where the piece "_part" starts: the content is read from the start to the end, so nothing has to be searched.
        private int _part;
        private long _partStart;

        /// <summary>The most that was ever confirmed: a file that has to be written again does not count as progress.</summary>
        public long Reached { get; private set; }

        public void Run(SmbShare share, CancellationToken cancellationToken)
        {
            var final = share.FullPath(path);
            // Asked every time: the answer to the rename may have been lost with the connection.
            if (IsThere(share, final, cancellationToken)) return;

            using var partial = OpenPartial(share);
            Write(share, partial, cancellationToken);
            if (!partial.TryFlush()) throw StartAgain($"Der SMB-Server hat nicht bestätigt, dass '{path}' auf seinem Datenträger liegt.");
            Verify(partial, cancellationToken);

            for (var rename = 1; ; rename++)
            {
                share.EnsureFolder(FolderOf(final), folders, _isInRoot);
                var status = partial.Rename(final);
                if (status == NTStatus.STATUS_SUCCESS) break;
                if (status == NTStatus.STATUS_OBJECT_NAME_COLLISION)
                {
                    if (IsThere(share, final, cancellationToken)) return;
                    // Damaged: it goes only now, when its replacement is ready.
                    string? sentTo = null;
                    share.Move(final, share.FullPath(replacedTo), folders, ref sentTo);
                }
                else if (SmbStatus.IsNotFound(status)) folders.Forget();
                else throw share.Failure("Abschluss (Umbenennen)", status);
                if (rename == MaximumRenames) throw share.Failure("Abschluss (Umbenennen)", status);
            }
            unfinished.Remove(_partial!);
            // The name, too, should survive a power failure of the server. The content is safe already, so a refusal is no error.
            partial.TryFlush();
        }

        private SmbFile OpenPartial(SmbShare share)
        {
            while (true)
            {
                if (_partial is null)
                {
                    foreach (var useless in unfinished.ToArray())
                    {
                        share.DeleteConfirmed(share.FullPath(useless));
                        unfinished.Remove(useless);
                    }
                    _partial = $"incoming/{Guid.NewGuid():N}.partial";
                    _written = 0;
                    unfinished.Add(_partial);
                }
                // Only the first files of a repository may create its folder. If it is gone later, a disk is missing at the server, and nothing may be written beside it.
                var file = share.OpenPartial(share.FullPath(_partial), folders, _isInRoot);
                if (_written == 0 || file.Length >= _written) return file;
                // A server that was restarted may have lost what it had confirmed but not yet flushed.
                file.Dispose();
                _partial = null;
            }
        }

        private SmbOperationException StartAgain(string message)
        {
            _partial = null;
            return new SmbOperationException(message, isTransient: true);
        }

        private void Write(SmbShare share, SmbFile partial, CancellationToken cancellationToken)
        {
            var buffer = new byte[Math.Min(share.WriteSlice, _length)];
            while (_written < _length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, _length - _written);
                var slice = count == buffer.Length ? buffer : new byte[count];
                CopyContent(_written, slice);
                partial.Write(_written, slice);
                _written += count;
                Reached = Math.Max(Reached, _written);
            }
        }

        private void CopyContent(long offset, Span<byte> target)
        {
            if (offset < _partStart) (_part, _partStart) = (0, 0);
            while (target.Length > 0)
            {
                var part = content[_part].Span;
                var from = offset - _partStart;
                if (from >= part.Length)
                {
                    _partStart += part.Length;
                    _part++;
                    continue;
                }
                var count = Math.Min(target.Length, part.Length - (int)from);
                part.Slice((int)from, count).CopyTo(target);
                target = target[count..];
                offset += count;
            }
        }

        private void Verify(SmbFile partial, CancellationToken cancellationToken)
        {
            if (HasContent(partial, cancellationToken)) return;
            using var own = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var part in content) own.AppendData(part.Span);
            if (new ChunkId(own.GetHashAndReset()) != hash) throw new InvalidDataException($"Der Inhalt von '{path}' hat sich im Arbeitsspeicher dieses Computers verändert.");
            throw StartAgain($"Die Datei '{path}' kam nicht so auf der Freigabe an, wie sie geschrieben wurde.");
        }

        private bool IsThere(SmbShare share, string file, CancellationToken cancellationToken)
        {
            using var present = share.TryOpenForReading(file);
            if (present is null) return false;
            try { return HasContent(present, cancellationToken); }
            // It opens but cannot be read (a bad sector): not the right content, and a reason to write it again.
            catch (SmbOperationException ex) when (!ex.IsTransient) { return false; }
        }

        private bool HasContent(SmbFile file, CancellationToken cancellationToken)
        {
            if (file.Length != _length) return false;
            using var read = new RemoteHash();
            read.Continue(file, _length, cancellationToken);
            return read.Finish() == hash.ToString();
        }
    }

    private static string FolderOf(string path) => path.LastIndexOf('\\') is var end and > 0 ? path[..end] : "";

    private sealed partial class SmbShare
    {
        /// <summary>The path from the share on; "" is the folder of the location itself.</summary>
        public string FullPath(string path)
        {
            var folder = (location.Directory ?? "").Replace('/', '\\').Trim('\\');
            return path.Length == 0 ? folder : folder.Length == 0 ? path.Replace('/', '\\') : folder + "\\" + path.Replace('/', '\\');
        }

        private NTStatus OpenFolder(string path, AccessMask access, CreateDisposition disposition, out object? handle) =>
            store.CreateFile(out handle, out _, path, access | AccessMask.SYNCHRONIZE, SmbFileAttributes.Directory, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete, disposition,
                CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);

        private void Close(object? handle)
        {
            try { store.CloseFile(handle); } catch { }
        }

        public bool FolderExists(string path)
        {
            var status = OpenFolder(path, AccessMask.GENERIC_READ, CreateDisposition.FILE_OPEN, out var handle);
            if (SmbStatus.IsNotFound(status)) return false;
            if (status != NTStatus.STATUS_SUCCESS) throw Failure("Zugriff", status);
            Close(handle);
            return true;
        }

        public IReadOnlyList<StorageEntry> List(string path)
        {
            var status = OpenFolder(path, AccessMask.GENERIC_READ, CreateDisposition.FILE_OPEN, out var handle);
            if (SmbStatus.IsNotFound(status)) return [];
            if (status != NTStatus.STATUS_SUCCESS) throw Failure("Ordnerauflistung", status);
            try
            {
                status = store.QueryDirectory(out var found, handle, "*", FileInformationClass.FileDirectoryInformation);
                // SMBLibrary asks until the server has no more names. Any other end means that names are missing, and whatever is not in the list counts as lost.
                if (status != NTStatus.STATUS_NO_MORE_FILES && !(status == NTStatus.STATUS_NO_SUCH_FILE && found.Count == 0)) throw Failure("Ordnerauflistung", status);
                var entries = new List<StorageEntry>(found.Count);
                foreach (var entry in found.Cast<FileDirectoryInformation>())
                {
                    if (entry.FileName is "." or "..") continue;
                    var isFolder = entry.FileAttributes.HasFlag(SmbFileAttributes.Directory);
                    entries.Add(new StorageEntry(entry.FileName, isFolder ? 0 : entry.EndOfFile, isFolder));
                }
                return entries;
            }
            finally { Close(handle); }
        }

        /// <summary>Creates a folder and whatever lies above it. The folder of the repository itself is only created if <paramref name="mayCreateRoot"/> says so.</summary>
        public void EnsureFolder(string path, SmbFolderCache folders, bool mayCreateRoot)
        {
            if (path.Length == 0 || folders.Contains(path)) return;
            if (path == folders.Root && !mayCreateRoot)
            {
                // Perhaps the server has just been started and its disk comes a little later.
                if (!FolderExists(path)) throw new SmbOperationException($"Der Ordner '{path}' ist auf der Freigabe nicht mehr da. Ist der Datenträger am Server eingehängt?", isTransient: true);
            }
            else
            {
                var parent = FolderOf(path);
                if (path.StartsWith(folders.Root + "\\", StringComparison.Ordinal)) EnsureFolder(parent, folders, mayCreateRoot);
                var status = Create();
                if (SmbStatus.IsNotFound(status) && parent.Length > 0)
                {
                    EnsureFolder(parent, folders, mayCreateRoot);
                    status = Create();
                }
                if (status is not (NTStatus.STATUS_SUCCESS or NTStatus.STATUS_OBJECT_NAME_COLLISION)) throw Failure($"Anlegen des Ordners '{path}'", status);
            }
            folders.Add(path);

            NTStatus Create()
            {
                var status = OpenFolder(path, AccessMask.GENERIC_READ, CreateDisposition.FILE_OPEN_IF, out var handle);
                if (status == NTStatus.STATUS_SUCCESS) Close(handle);
                return status;
            }
        }

        /// <summary>Opened for everything at once: writing, reading back and renaming.</summary>
        public SmbFile OpenPartial(string path, SmbFolderCache folders, bool mayCreateRoot)
        {
            const AccessMask Access = AccessMask.GENERIC_READ | AccessMask.GENERIC_WRITE | AccessMask.DELETE | AccessMask.SYNCHRONIZE;
            var status = Open(path, Access, CreateDisposition.FILE_OPEN_IF, out var file);
            if (SmbStatus.IsNotFound(status))
            {
                // Someone has removed the folder since it was last seen.
                folders.Forget();
                EnsureFolder(FolderOf(path), folders, mayCreateRoot);
                status = Open(path, Access, CreateDisposition.FILE_OPEN_IF, out file);
            }
            return file ?? throw Failure("Schreiben", status);
        }

        /// <summary><paramref name="sentTo"/> is the name that was last asked for: it outlives a lost connection and tells whether the rename had happened.</summary>
        public bool Move(string from, string to, SmbFolderCache folders, ref string? sentTo)
        {
            var status = Open(from, AccessMask.DELETE | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, out var file);
            if (SmbStatus.IsNotFound(status))
            {
                if (sentTo is null) return false;
                using var moved = TryOpenForReading(sentTo);
                return moved is not null;
            }
            if (file is null) throw Failure("Verschieben", status);
            using (file)
            {
                var target = to;
                for (var attempt = 1; ; attempt++)
                {
                    EnsureFolder(FolderOf(target), folders, mayCreateRoot: false);
                    sentTo = target;
                    status = file.Rename(target);
                    if (status == NTStatus.STATUS_SUCCESS) return true;
                    if (status == NTStatus.STATUS_OBJECT_NAME_COLLISION) target = $"{to}.{Guid.NewGuid().ToString("N")[..8]}";
                    else if (SmbStatus.IsNotFound(status)) folders.Forget();
                    else throw Failure("Verschieben", status);
                    if (attempt == 4) throw Failure("Verschieben", status);
                }
            }
        }

        public void DeleteConfirmed(string path)
        {
            var status = Open(path, AccessMask.DELETE | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, out var file);
            if (SmbStatus.IsNotFound(status)) return;
            if (file is null) throw Failure("Löschen", status);
            status = DeleteOpened(file.Handle);
            if (status != NTStatus.STATUS_SUCCESS) throw Failure("Löschen", status);
        }

        public void DeleteEmptyFolder(string path)
        {
            var status = OpenFolder(path, AccessMask.DELETE, CreateDisposition.FILE_OPEN, out var handle);
            if (status == NTStatus.STATUS_SUCCESS) status = DeleteOpened(handle!);
            // An empty folder that stays (not found, not empty, open elsewhere, no right) costs nothing; only a lost connection is worth another try.
            if (SmbStatus.IsTransient(status) && status is not (NTStatus.STATUS_SHARING_VIOLATION or NTStatus.STATUS_DELETE_PENDING)) throw Failure("Löschen des Ordners", status);
        }

        // Not "delete on close": that would be one single request, and carried out late (after its connection was given up) it could hit a new file of the same
        // name. This way, too, every server says so when a folder is not empty.
        private NTStatus DeleteOpened(object handle)
        {
            var status = store.SetFileInformation(handle, new FileDispositionInformation { DeletePending = true });
            var closed = store.CloseFile(handle);
            return status == NTStatus.STATUS_SUCCESS ? closed : status;
        }

        public StorageSpace? GetSpace()
        {
            // Asked at the folder itself, because another disk may be mounted below the share. Behind DFS only the share can be asked.
            if (store is SMB2FileStore direct)
                for (var folder = FullPath(""); folder.Length > 0; folder = FolderOf(folder))
                {
                    if (OpenFolder(folder, AccessMask.GENERIC_READ, CreateDisposition.FILE_OPEN, out var handle) != NTStatus.STATUS_SUCCESS) continue;
                    try
                    {
                        if (Ask((FileSystemInformationClass kind, out FileSystemInformation? info) => direct.GetFileSystemInformation(out info, handle, kind)) is { } space) return space;
                        break;
                    }
                    finally { Close(handle); }
                }
            return Ask((FileSystemInformationClass kind, out FileSystemInformation? info) => store.GetFileSystemInformation(out info, kind));
        }

        private delegate NTStatus SpaceQuestion(FileSystemInformationClass kind, out FileSystemInformation? info);

        private StorageSpace? Ask(SpaceQuestion question)
        {
            foreach (var kind in new[] { FileSystemInformationClass.FileFsFullSizeInformation, FileSystemInformationClass.FileFsSizeInformation })
            {
                var status = question(kind, out var info);
                if (SmbStatus.IsTransient(status)) throw Failure("Abfrage des freien Speichers", status);
                var (free, total, sectors, bytes) = info switch
                {
                    FileFsFullSizeInformation full => (full.CallerAvailableAllocationUnits, full.TotalAllocationUnits, full.SectorsPerAllocationUnit, full.BytesPerSector),
                    FileFsSizeInformation size => (size.AvailableAllocationUnits, size.TotalAllocationUnits, size.SectorsPerAllocationUnit, size.BytesPerSector),
                    _ => (0L, 0L, 0u, 0u)
                };
                var unit = (Int128)sectors * bytes;
                if (status == NTStatus.STATUS_SUCCESS && free >= 0 && total > 0 && unit > 0 && total * unit <= long.MaxValue) return new StorageSpace((long)Int128.Min(free * unit, total * unit), (long)(total * unit));
            }
            return null;
        }
    }

    private sealed partial class SmbFile
    {
        /// <summary>Reads at least one byte into the caller's memory; the end of the file is an <see cref="EndOfStreamException"/>.</summary>
        public int Read(long offset, Memory<byte> buffer, string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = share.Store.ReadFile(out var data, handle, offset, Math.Min(ReadSlice, buffer.Length));
            if (status == NTStatus.STATUS_END_OF_FILE || status == NTStatus.STATUS_SUCCESS && data is not { Length: > 0 }) throw new EndOfStreamException($"Die Datei '{path}' ist kürzer als erwartet.");
            if (status != NTStatus.STATUS_SUCCESS) throw share.Failure("Lesen", status);
            data.CopyTo(buffer);
            return data.Length;
        }

        /// <summary>Never replaces a file that already has this name.</summary>
        public NTStatus Rename(string to) =>
            share.Store.SetFileInformation(handle, new FileRenameInformationType2 { ReplaceIfExists = false, RootDirectory = 0, FileName = to });

        /// <summary>
        /// False when the server refused. SMBLibrary hides the answer of the server and reports every failed flush as "no answer in time"; one that comes back
        /// at once was a refusal, not a slow disk.
        /// </summary>
        public bool TryFlush()
        {
            var started = Stopwatch.GetTimestamp();
            var status = share.Store.FlushFileBuffers(handle);
            if (status == NTStatus.STATUS_SUCCESS) return true;
            if (SmbStatus.IsTransient(status) && (status != NTStatus.STATUS_IO_TIMEOUT || Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(3))) throw share.Failure("Schreiben", status);
            return false;
        }
    }
}
