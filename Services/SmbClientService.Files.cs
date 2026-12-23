using System.Security.Cryptography;
using SMBLibrary;
using SMBLibrary.Client;
using SmbFileAttributes = SMBLibrary.FileAttributes;

namespace MatBu.Services;

/// <summary>
/// Single files on a share, through SMBLibrary. Everything MatBu writes to a share goes through here, by the same rule: the data is written to
/// "&lt;name&gt;.partial" at the offset the server reports as the size of that file, the finished file is read back and compared with its
/// SHA-256, and only then does it get its name. smbclient's "reput" is not used: when it resumes, it writes the remaining bytes to the start
/// of the file and still reports success.
/// </summary>
public sealed partial class SmbClientService
{
    private const string PartialSuffix = ".partial";
    internal const string PreviousSuffix = ".matbu-previous";
    // Well below the negotiated maximum: one request must not use up the 16 credits SMBLibrary asks for (64 KiB each).
    private const int MaxSlice = 256 * 1024;
    private const long FlushInterval = 64L * 1024 * 1024;
    private readonly SmbSessionPool _sessions = new();

    /// <summary>The waits before an operation is repeated on a new connection; tests shorten them.</summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [.. new[] { 1, 2, 5, 10, 20 }.Select(seconds => TimeSpan.FromSeconds(seconds))];
    internal SmbSessionPool Sessions => _sessions;

    public void Dispose() => _sessions.Dispose();

    /// <summary>Whether a Full backup goes straight to an SMB target without a copy in the transfer cache of the Primary (Settings → Transfer).</summary>
    public bool IsStreamingEnabled => (transferSettings?.Read() ?? TransferSettings.FromEnvironmentDefaults()).SmbStreamingEnabled;

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes a complete local file to the share. Continues a ".partial" of an earlier attempt; if the finished file does not have the
    /// expected SHA-256 (the ".partial" belonged to other content), it is written once more from the start.
    /// </summary>
    public async Task UploadFileAsync(
        string location,
        string localFile,
        string remoteName,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken,
        string? expectedSha256 = null)
    {
        if (!File.Exists(localFile)) throw new FileNotFoundException("Die lokale SMB-Quelldatei wurde nicht gefunden.", localFile);
        EnsureFileName(remoteName);
        var length = new FileInfo(localFile).Length;
        var sha256 = ArchiveIntegrity.IsSha256(expectedSha256) ? expectedSha256! : await ArchiveIntegrity.ComputeSha256Async(localFile, cancellationToken);
        for (var pass = 0; ; pass++)
        {
            await SyncPartialFileAsync(location, localFile, remoteName, credential, cancellationToken);
            try
            {
                await FinalizePartialFileAsync(location, remoteName, length, sha256, credential, cancellationToken);
                return;
            }
            catch (InvalidDataException ex) when (pass == 0)
            {
                logger.LogWarning(ex, "SMB file {Name} did not match its checksum; it is written again from the start", remoteName);
            }
        }
    }

    /// <summary>Appends what the local file has beyond the current size of "&lt;name&gt;.partial" and returns the size on the share.</summary>
    public Task<long> SyncPartialFileAsync(
        string location,
        string localFile,
        string remoteName,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(localFile)) throw new FileNotFoundException("Die lokale SMB-Quelldatei wurde nicht gefunden.", localFile);
        EnsureFileName(remoteName);
        long written = 0;
        return RunAsync(location, credential, share =>
        {
            using var input = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
            var available = input.Length;
            share.EnsureDirectories();
            using var output = share.OpenForWriting(share.PathOf(remoteName + PartialSuffix));
            var position = output.Length;
            if (position > available)
            {
                // Longer than its source: a checkpoint of other content.
                output.Truncate();
                position = 0;
            }
            input.Position = position;
            var buffer = new byte[share.WriteSlice];
            var flushedAt = position;
            while (position < available)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, available - position);
                input.ReadExactly(buffer, 0, count);
                output.Write(position, count == buffer.Length ? buffer : buffer[..count]);
                position += count;
                written = position;
                if (position - flushedAt < FlushInterval) continue;
                output.Flush();
                flushedAt = position;
            }
            output.Flush();
            return EnsureLength(output.Length, available, remoteName);
        }, cancellationToken, () => written);
    }

    /// <summary>
    /// Writes one received block at <paramref name="offset"/> of "&lt;name&gt;.partial". After a lost connection part of the block may already
    /// be there; only the rest is written. The file never has a gap: a block beyond its current size is refused.
    /// </summary>
    public Task<long> WriteRemoteChunkAsync(string location, string remoteName, long offset, byte[] data, int length, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share =>
        {
            if (offset == 0) share.EnsureDirectories();
            using var output = share.OpenForWriting(share.PathOf(remoteName + PartialSuffix));
            var position = output.Length;
            if (position < offset || position > offset + length)
                throw new SmbOperationException($"SMB-Checkpoint stimmt nicht (erwartet {offset}, auf der Freigabe {position}).", isTransient: false);
            while (position < offset + length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var from = (int)(position - offset);
                var count = Math.Min(share.WriteSlice, length - from);
                output.Write(position, data[from..(from + count)]);
                position += count;
            }
            output.Flush();
            return EnsureLength(output.Length, offset + length, remoteName);
        }, cancellationToken);

    /// <summary>
    /// Reads "&lt;name&gt;.partial" back, compares size and SHA-256 and gives it its final name. Content that does not match is deleted and
    /// reported as <see cref="InvalidDataException"/>, so nothing damaged is ever published or resumed.
    /// </summary>
    public async Task FinalizePartialFileAsync(
        string location,
        string remoteName,
        long expectedLength,
        string expectedSha256,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        EnsureFileName(remoteName);
        if (!ArchiveIntegrity.IsSha256(expectedSha256)) throw new InvalidDataException("Die erwartete SHA-256-Prüfsumme der SMB-Datei fehlt.");
        using var hash = new RemoteHash();
        await RunAsync(location, credential, share =>
        {
            var partialPath = share.PathOf(remoteName + PartialSuffix);
            var finalPath = share.PathOf(remoteName);
            string? problem;
            using (var partial = share.TryOpenForReading(partialPath))
            {
                if (partial is null)
                {
                    // The answer to the rename was lost with the connection: the file already has its name.
                    using var published = share.TryOpenForReading(finalPath);
                    if (published is not null && Compare(published, expectedLength, expectedSha256, new RemoteHash(), cancellationToken) is null) return true;
                    throw new SmbOperationException($"SMB-Abschluss: '{remoteName}{PartialSuffix}' fehlt auf der Freigabe.", isTransient: false);
                }
                problem = Compare(partial, expectedLength, expectedSha256, hash, cancellationToken);
            }
            if (problem is not null)
            {
                share.Delete(partialPath);
                throw new InvalidDataException($"Die SMB-Datei '{remoteName}' wurde verworfen: {problem}");
            }
            share.Replace(partialPath, finalPath);
            return true;
        }, cancellationToken, () => hash.Position);
    }

    public async Task UploadRelativeFileAsync(
        string location,
        string localFile,
        string relativePath,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken,
        string? expectedSha256 = null)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        await UploadFileAsync(AppendDirectory(location, directory), localFile, fileName, credential, cancellationToken, expectedSha256);
    }

    public Task EnsureDirectoryAsync(string location, string? relativeDirectory, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(AppendDirectory(location, relativeDirectory), credential, share => { share.EnsureDirectories(); return true; }, cancellationToken);

    public Task DeleteRemoteFileAsync(string location, string remoteName, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share => { share.Delete(share.PathOf(remoteName)); return true; }, cancellationToken);

    public Task DeleteUploadPartialAsync(string location, string remoteName, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        DeleteRemoteFileAsync(location, remoteName + PartialSuffix, credential, cancellationToken);

    public Task DeleteRelativeFileAsync(string location, string relativePath, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        return DeleteRemoteFileAsync(AppendDirectory(location, directory), fileName, credential, cancellationToken);
    }

    /// <summary>
    /// The same for a file that MatBu replaces. What <see cref="SmbShare.Replace"/> kept of the file before it goes first: it must not come back in the place of this one.
    /// </summary>
    public Task DeleteReplacedFileAsync(string location, string relativePath, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        return RunAsync(AppendDirectory(location, directory), credential, share =>
        {
            share.Delete(share.PathOf(fileName) + PreviousSuffix);
            share.Delete(share.PathOf(fileName));
            return true;
        }, cancellationToken);
    }

    /// <summary>Deletes a folder with the files in it; a folder inside it stays, and so does the folder itself then. A missing folder is fine.</summary>
    public Task DeleteRelativeDirectoryAsync(string location, string relativeDirectory, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(AppendDirectory(location, NormalizeRelativePath(relativeDirectory, allowEmpty: false)), credential, share =>
        {
            foreach (var (name, _) in share.List().Where(entry => !entry.IsDirectory)) share.Delete(share.PathOf(name));
            share.DeleteDirectory();
            return true;
        }, cancellationToken);

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>The files and folders directly in a folder of the share; none when it does not exist.</summary>
    public Task<IReadOnlyList<(string Name, bool IsDirectory)>> ListRelativeEntriesAsync(string location, string relativeDirectory, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(AppendDirectory(location, relativeDirectory), credential, share => share.List(), cancellationToken);

    /// <summary>The size of a file on the share; 0 when it does not exist.</summary>
    public Task<long> GetRemoteFileSizeAsync(string location, string remoteName, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share =>
        {
            using var file = share.TryOpenForReading(share.PathOf(remoteName));
            return file?.Length ?? 0L;
        }, cancellationToken);

    /// <summary>The SHA-256 of the first <paramref name="length"/> bytes of a file on the share, or null when it is shorter or missing.</summary>
    public async Task<string?> ComputeRemoteSha256Async(string location, string remoteName, long length, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        using var hash = new RemoteHash();
        return await RunAsync(location, credential, share =>
        {
            using var file = share.TryOpenForReading(share.PathOf(remoteName));
            if (file is null || file.Length < length) return null;
            hash.Continue(file, length, cancellationToken);
            return hash.Finish();
        }, cancellationToken, () => hash.Position);
    }

    public async Task VerifyRemoteSha256Async(string location, string remoteName, string expectedSha256, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        using var hash = new RemoteHash();
        await RunAsync(location, credential, share =>
        {
            using var file = share.TryOpenForReading(share.PathOf(remoteName))
                ?? throw new SmbOperationException($"SMB-Datei '{remoteName}' fehlt beim Prüfen.", isTransient: false);
            var problem = Compare(file, file.Length, expectedSha256, hash, cancellationToken);
            return problem is null ? true : throw new InvalidDataException($"Die SMB-Datei '{remoteName}' ist beschädigt: {problem}");
        }, cancellationToken, () => hash.Position);
    }

    public Task<bool> RelativeFileExistsAsync(string location, string relativePath, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        return RunAsync(AppendDirectory(location, directory), credential, share =>
        {
            using var file = share.TryOpenForReading(share.PathOf(fileName));
            return file is not null;
        }, cancellationToken);
    }

    /// <summary>
    /// The same for a file that MatBu replaces. On a server that cannot replace, a run that ended in between (<see cref="SmbShare.Replace"/>) leaves only the previous
    /// file under its other name; it gets its name back here.
    /// </summary>
    public Task<bool> ReplacedFileExistsAsync(string location, string relativePath, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        return RunAsync(AppendDirectory(location, directory), credential, share =>
        {
            var path = share.PathOf(fileName);
            using (var file = share.TryOpenForReading(path))
                if (file is not null) return true;
            return share.TryRename(path + PreviousSuffix, path);
        }, cancellationToken);
    }

    /// <summary>Whether the file exists with exactly this content. A damaged file counts as missing, so it is written again.</summary>
    public async Task<bool> RelativeFileMatchesAsync(string location, string relativePath, long length, string sha256, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        using var hash = new RemoteHash();
        return await RunAsync(AppendDirectory(location, directory), credential, share =>
        {
            using var file = share.TryOpenForReading(share.PathOf(fileName));
            return file is not null && Compare(file, length, sha256, hash, cancellationToken) is null;
        }, cancellationToken, () => hash.Position);
    }

    /// <summary>
    /// Copies a file from the share to a local file, always from the start: a local remainder of an earlier run may belong to an older state of
    /// the remote file. A connection lost during the copy is continued.
    /// </summary>
    public async Task DownloadFileAsync(string location, string remoteName, string localFile, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        EnsureFileName(remoteName);
        var directory = Path.GetDirectoryName(localFile);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        await using var output = new FileStream(localFile, FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        await RunAsync(location, credential, share =>
        {
            using var input = share.TryOpenForReading(share.PathOf(remoteName))
                ?? throw new SmbOperationException($"SMB-Datei '{remoteName}' wurde nicht gefunden.", isTransient: false);
            var length = input.Length;
            if (output.Position > length) throw new SmbOperationException($"SMB-Datei '{remoteName}' wurde während des Lesens kürzer.", isTransient: false);
            while (output.Position < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(input.Read(output.Position, (int)Math.Min(share.ReadSlice, length - output.Position)));
            }
            return true;
        }, cancellationToken, () => output.Position);
        await output.FlushAsync(cancellationToken);
    }

    public Task DownloadRelativeFileAsync(string location, string relativePath, string localFile, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var (directory, fileName) = SplitRelativeFile(relativePath);
        return DownloadFileAsync(AppendDirectory(location, directory), fileName, localFile, credential, cancellationToken);
    }

    // ---- Plumbing -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs an operation on a connection of the pool, off the calling thread (SMBLibrary is synchronous). A lost connection is opened again and
    /// the operation repeated, so every operation must be able to run twice; <paramref name="progress"/> renews the attempts while it moves on.
    /// </summary>
    private Task<T> RunAsync<T>(string location, (string Username, string Password)? credential, Func<SmbShare, T> action, CancellationToken cancellationToken, Func<long>? progress = null, int repeats = int.MaxValue) => Task.Run(async () =>
    {
        var target = SmbPath.Parse(location);
        var (username, domain) = credential is null ? ("", null) : SplitUsername(credential.Value.Username);
        var key = new SmbSessionKey(target.Server, target.ShareName, domain ?? "", username, credential?.Password ?? "", credential is null);
        var attempt = 0;
        long reached = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return RunOnce(key, target, credential is not null, action); }
            catch (SmbOperationException ex) when (ex.IsTransient)
            {
                var position = progress?.Invoke() ?? 0;
                if (position > reached)
                {
                    reached = position;
                    attempt = 0;
                }
                if (attempt >= Math.Min(repeats, RetryDelays.Count)) throw;
                logger.LogWarning("SMB operation on {Share} is repeated in {Delay}: {Message}", target.Share, RetryDelays[attempt], ex.Message);
                await Task.Delay(RetryDelays[attempt], cancellationToken);
                attempt++;
            }
        }
    }, cancellationToken);

    private T RunOnce<T>(SmbSessionKey key, SmbLocation target, bool hasCredential, Func<SmbShare, T> action)
    {
        SmbSession session;
        try { session = _sessions.Rent(key); }
        catch (SmbOperationException ex) when (!ex.IsTransient)
        {
            throw new SmbOperationException(DescribeFailure(target, "Verbindung", ex.Message, hasCredential), isTransient: false, ex);
        }
        catch (Exception ex) when (ex is not SmbOperationException)
        {
            throw new SmbOperationException($"SMB-Server '{target.Server}' ist nicht erreichbar: {ex.Message}", isTransient: true, ex);
        }

        var healthy = true;
        try { return action(new SmbShare(session.Store, target, hasCredential)); }
        catch (SmbOperationException ex)
        {
            healthy = !ex.IsTransient;
            throw;
        }
        catch (Exception ex) when (ex is not (IOException or InvalidDataException or OperationCanceledException or UnauthorizedAccessException or ArgumentException))
        {
            // SMBLibrary reports a broken connection as plain exceptions.
            healthy = false;
            throw new SmbOperationException($"SMB-Verbindung zu '{target.Server}' unterbrochen: {ex.Message}", isTransient: true, ex);
        }
        finally
        {
            if (healthy) _sessions.Return(session);
            else _sessions.Discard(session);
        }
    }

    private static void EnsureFileName(string remoteName)
    {
        if (string.IsNullOrWhiteSpace(remoteName) || remoteName.IndexOfAny(['/', '\\', '\r', '\n']) >= 0)
            throw new ArgumentException("Der SMB-Dateiname ist ungültig.", nameof(remoteName));
    }

    private static long EnsureLength(long actual, long expected, string remoteName) => actual == expected
        ? actual
        : throw new SmbOperationException($"SMB-Datei '{remoteName}' hat nach dem Schreiben {actual} statt {expected} Bytes.", isTransient: true);

    /// <summary>Null when the file has the expected size and SHA-256, else what is wrong.</summary>
    private static string? Compare(SmbFile file, long expectedLength, string expectedSha256, RemoteHash hash, CancellationToken cancellationToken)
    {
        var length = file.Length;
        if (length != expectedLength) return $"{length} statt {expectedLength} Bytes.";
        hash.Continue(file, length, cancellationToken);
        var actual = hash.Finish();
        return actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase) ? null : $"SHA-256 erwartet {expectedSha256.ToLowerInvariant()}, erhalten {actual}.";
    }

    /// <summary>The hash of a remote file so far, so a check of hundreds of gigabytes continues after a lost connection.</summary>
    private sealed class RemoteHash : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Position { get; private set; }

        public void Continue(SmbFile file, long length, CancellationToken cancellationToken)
        {
            while (Position < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = file.Read(Position, (int)Math.Min(file.ReadSlice, length - Position));
                _hash.AppendData(data);
                Position += data.Length;
            }
        }

        public string Finish() => Convert.ToHexStringLower(_hash.GetCurrentHash());
        public void Dispose() => _hash.Dispose();
    }

    /// <summary>A connected share and the folder of the location in it.</summary>
    private sealed partial class SmbShare(ISMBFileStore store, SmbLocation location, bool hasCredential)
    {
        public ISMBFileStore Store => store;
        public int WriteSlice => (int)Math.Min(store.MaxWriteSize == 0 ? 65536u : store.MaxWriteSize, MaxSlice);
        public int ReadSlice => (int)Math.Min(store.MaxReadSize == 0 ? 65536u : store.MaxReadSize, MaxSlice);

        public string PathOf(string name) =>
            string.IsNullOrWhiteSpace(location.Directory) ? name : location.Directory.Replace('/', '\\').Trim('\\') + "\\" + name;

        public SmbOperationException Failure(string operation, NTStatus status) =>
            new(DescribeFailure(location, operation, "NT_" + status, hasCredential), SmbStatus.IsTransient(status))
            {
                IsFull = status == NTStatus.STATUS_DISK_FULL,
                IsUnreadable = SmbStatus.IsUnreadable(status),
                IsLocked = status is NTStatus.STATUS_SHARING_VIOLATION or NTStatus.STATUS_FILE_LOCK_CONFLICT or NTStatus.STATUS_DELETE_PENDING
            };

        public SmbFile? TryOpenForReading(string path)
        {
            var status = Open(path, AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, out var file);
            return file ?? (SmbStatus.IsNotFound(status) ? null : throw Failure("Lesen", status));
        }

        public SmbFile OpenForWriting(string path)
        {
            var status = Open(path, AccessMask.GENERIC_READ | AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN_IF, out var file);
            return file ?? throw Failure("Schreiben", status);
        }

        // Shared for everything: the server may still hold the handle of a connection that was lost, and MatBu itself runs only one transfer per file.
        private NTStatus Open(string path, AccessMask access, CreateDisposition disposition, out SmbFile? file, CreateOptions options = 0)
        {
            var status = store.CreateFile(out var handle, out _, path, access, SmbFileAttributes.Normal, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete, disposition,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT | options, null);
            file = status == NTStatus.STATUS_SUCCESS ? new SmbFile(this, handle) : null;
            return status;
        }

        public void EnsureDirectories()
        {
            if (string.IsNullOrWhiteSpace(location.Directory)) return;
            var current = "";
            foreach (var segment in location.Directory.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = current.Length == 0 ? segment : current + "\\" + segment;
                var status = store.CreateFile(out var handle, out _, current, AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, SmbFileAttributes.Directory, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
                    CreateDisposition.FILE_OPEN_IF, CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
                if (status == NTStatus.STATUS_SUCCESS) store.CloseFile(handle);
                else if (status != NTStatus.STATUS_OBJECT_NAME_COLLISION) throw Failure($"Anlegen des Ordners '{current}'", status);
            }
        }

        /// <summary>What lies directly in the folder of the location; nothing when it does not exist.</summary>
        public IReadOnlyList<(string Name, bool IsDirectory)> List()
        {
            var status = OpenDirectory(AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, 0, out var handle);
            if (SmbStatus.IsNotFound(status)) return [];
            if (status != NTStatus.STATUS_SUCCESS) throw Failure("Auflisten", status);
            try
            {
                status = store.QueryDirectory(out var entries, handle, "*", FileInformationClass.FileDirectoryInformation);
                if (status is not (NTStatus.STATUS_SUCCESS or NTStatus.STATUS_NO_MORE_FILES)) throw Failure("Auflisten", status);
                return entries.OfType<FileDirectoryInformation>().Where(entry => entry.FileName is not ("." or ".."))
                    .Select(entry => (entry.FileName, entry.FileAttributes.HasFlag(SmbFileAttributes.Directory))).ToList();
            }
            finally { store.CloseFile(handle); }
        }

        /// <summary>Deletes the folder of the location when it is empty.</summary>
        public void DeleteDirectory()
        {
            var status = OpenDirectory(AccessMask.DELETE | AccessMask.SYNCHRONIZE, CreateOptions.FILE_DELETE_ON_CLOSE, out var handle);
            if (status == NTStatus.STATUS_SUCCESS) store.CloseFile(handle);
            else if (!SmbStatus.IsNotFound(status) && status != NTStatus.STATUS_DIRECTORY_NOT_EMPTY) throw Failure("Löschen des Ordners", status);
        }

        private NTStatus OpenDirectory(AccessMask access, CreateOptions options, out object handle) =>
            store.CreateFile(out handle, out _, PathOf("").TrimEnd('\\'), access, SmbFileAttributes.Directory, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete, CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT | options, null);

        public void Delete(string path)
        {
            var status = Open(path, AccessMask.DELETE | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, out var file, CreateOptions.FILE_DELETE_ON_CLOSE);
            if (SmbStatus.IsNotFound(status)) return;
            if (file is null) throw Failure("Löschen", status);
            file.Dispose(); // FILE_DELETE_ON_CLOSE
        }

        /// <summary>Gives a finished file its name and replaces a previous one. A server that cannot replace keeps the previous file until the new one is in place.</summary>
        /// <param name="flushes">False: the caller can do without a name that survives a power failure of the server, and saves the wait for its disk.</param>
        public void Replace(string from, string to, bool flushes = true)
        {
            var status = Rename(from, to, flushes);
            if (status is NTStatus.STATUS_OBJECT_NAME_COLLISION or NTStatus.STATUS_ACCESS_DENIED)
            {
                var previous = to + PreviousSuffix;
                Delete(previous);
                var moved = Rename(to, previous);
                if (moved != NTStatus.STATUS_SUCCESS) throw Failure("Abschluss (vorherige Datei beiseitelegen)", moved);
                status = Rename(from, to, flushes);
                if (status == NTStatus.STATUS_SUCCESS) Delete(previous);
                else Rename(previous, to);
            }
            if (status != NTStatus.STATUS_SUCCESS) throw Failure("Abschluss (Umbenennen)", status);
        }

        /// <summary>False when there is no such file.</summary>
        public bool TryRename(string from, string to)
        {
            var status = Rename(from, to);
            return status == NTStatus.STATUS_SUCCESS || (SmbStatus.IsNotFound(status) ? false : throw Failure("Umbenennen", status));
        }

        private NTStatus Rename(string from, string to, bool flushes = true)
        {
            const AccessMask renames = AccessMask.DELETE | AccessMask.SYNCHRONIZE;
            // Only a file open for writing can be flushed. Where that is not allowed, or another program is reading the file, renaming still may be.
            var status = Open(from, renames | AccessMask.GENERIC_WRITE, CreateDisposition.FILE_OPEN, out var file);
            if (status is NTStatus.STATUS_ACCESS_DENIED or NTStatus.STATUS_SHARING_VIOLATION) status = Open(from, renames, CreateDisposition.FILE_OPEN, out file);
            using (file)
            {
                if (file is null) return status;
                status = store.SetFileInformation(file.Handle, new FileRenameInformationType2 { ReplaceIfExists = true, RootDirectory = 0, FileName = to });
                // The new name has to survive a power failure of the server as well. A refusal is no error: the content was flushed before.
                if (status == NTStatus.STATUS_SUCCESS && flushes) file.TryFlush();
                return status;
            }
        }
    }

    private sealed partial class SmbFile(SmbShare share, object handle) : IDisposable
    {
        public object Handle => handle;
        public int ReadSlice => share.ReadSlice;

        public long Length
        {
            get
            {
                var status = share.Store.GetFileInformation(out var info, handle, FileInformationClass.FileStandardInformation);
                return status == NTStatus.STATUS_SUCCESS && info is FileStandardInformation standard ? standard.EndOfFile : throw share.Failure("Lesen der Dateigröße", status);
            }
        }

        /// <summary>At least one byte; the end of the file before the expected length is an error.</summary>
        public byte[] Read(long offset, int count)
        {
            var status = share.Store.ReadFile(out var data, handle, offset, count);
            if (status != NTStatus.STATUS_SUCCESS) throw share.Failure("Lesen", status);
            return data is { Length: > 0 } ? data : throw share.Failure("Lesen", NTStatus.STATUS_END_OF_FILE);
        }

        public void Write(long offset, byte[] data)
        {
            var sent = 0;
            while (sent < data.Length)
            {
                var status = share.Store.WriteFile(out var written, handle, offset + sent, sent == 0 ? data : data[sent..]);
                if (status != NTStatus.STATUS_SUCCESS) throw share.Failure("Schreiben", status);
                if (written <= 0) throw new SmbOperationException("SMB-Schreiben ohne Fortschritt.", isTransient: true);
                sent += written;
            }
        }

        public void Truncate()
        {
            var status = share.Store.SetFileInformation(handle, new FileEndOfFileInformation { EndOfFile = 0 });
            if (status != NTStatus.STATUS_SUCCESS) throw share.Failure("Zurücksetzen", status);
        }

        // Not every server supports a flush; what counts is the check after reading the file back.
        public void Flush()
        {
            var status = share.Store.FlushFileBuffers(handle);
            if (status == NTStatus.STATUS_DISK_FULL || SmbStatus.IsTransient(status)) throw share.Failure("Schreiben", status);
        }

        public void Dispose()
        {
            try { share.Store.CloseFile(handle); } catch { }
        }
    }
}
