using System.Reflection;
using MatBu.Services;
using SMBLibrary;
using SMBLibrary.Client;
using SmbFileAttributes = SMBLibrary.FileAttributes;

namespace MatBu.Tests.Engine;

/// <summary>
/// A share as target. With MATBU_TEST_SMB (the CI) it is a real one; without it the client works on a local folder that answers like a share, so
/// the rules of the engine are tested on every computer.
/// </summary>
internal sealed class SmbRepository : RepositoryUnderTest
{
    private readonly SmbClientService _client;
    private readonly IDisposable? _connection;

    public SmbRepository(SmbClientService client, string folder)
    {
        _client = client;
        var configured = Environment.GetEnvironmentVariable("MATBU_TEST_SMB");
        if (string.IsNullOrWhiteSpace(configured))
        {
            Location = @"\\share.test\backup\Ablage";
            _connection = FolderShare.Attach(client, "share.test", "backup", Directory.CreateDirectory(folder).FullName);
            return;
        }
        var parts = configured.Split('|');
        Location = $@"{parts[0]}\{Guid.NewGuid():N}";
        Credential = (parts[1], parts[2]);
    }

    public override string Location { get; }
    public override (string Username, string Password)? Credential { get; }

    public override void Dispose() => _connection?.Dispose();

    public override async Task WriteAsync(string relativePath, byte[] content)
    {
        var local = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(local, content);
            await _client.UploadRelativeFileAsync(Location, local, relativePath, Credential, default);
        }
        finally { File.Delete(local); }
    }

    public override Task DeleteAsync(string relativePath) => _client.DeleteRelativeFileAsync(Location, relativePath, Credential, default);

    public override async Task<byte[]?> ReadAsync(string relativePath)
    {
        if (!await _client.RelativeFileExistsAsync(Location, relativePath, Credential, default)) return null;
        var local = Path.GetTempFileName();
        try
        {
            await _client.DownloadRelativeFileAsync(Location, relativePath, local, Credential, default);
            return await File.ReadAllBytesAsync(local);
        }
        finally { File.Delete(local); }
    }

    public override Task<IReadOnlyList<(string Name, bool IsDirectory)>> ListAsync(string relativeFolder) => _client.ListRelativeEntriesAsync(Location, relativeFolder, Credential, default);
}

/// <summary>
/// A folder that answers the file operations of SMBLibrary's client the way a share does: only what <see cref="SmbClientService"/> uses. It gets
/// into the client as an open connection of its pool (by reflection: the app itself has no use for a way to do that).
/// </summary>
internal sealed class FolderShare(string root) : ISMBFileStore
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed record Handle(string Path, FileStream? Stream, bool DeleteOnClose);

    /// <summary>Keeps an open connection to the folder in the pool of the client until the returned object is disposed.</summary>
    public static IDisposable Attach(SmbClientService client, string server, string share, string root)
    {
        var assembly = typeof(SmbClientService).Assembly;
        var keyType = assembly.GetType("MatBu.Services.SmbSessionKey", throwOnError: true)!;
        var sessionType = assembly.GetType("MatBu.Services.SmbSession", throwOnError: true)!;
        var pool = typeof(SmbClientService).GetField("_sessions", Any)!.GetValue(client)!;
        var key = Activator.CreateInstance(keyType, server, share, "", "", "", true)!;
        var returnSession = pool.GetType().GetMethod("Return", Any)!;
        // The pool closes a connection after five idle seconds; a new one follows before that, or the client would look for a real server.
        Offer();
        return new Timer(_ => Offer(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        void Offer()
        {
            var connection = new SMB2Client();
            typeof(SMB2Client).GetField("m_isConnected", Any)!.SetValue(connection, true);
            var session = sessionType.GetConstructors(Any).Single(constructor => constructor.GetParameters().Length == 3).Invoke([key, connection, new FolderShare(root)]);
            try { returnSession.Invoke(pool, [session]); } catch (TargetInvocationException) { }
        }
    }

    public uint MaxReadSize => 65536;
    public uint MaxWriteSize => 65536;
    public NTStatus Disconnect() => NTStatus.STATUS_SUCCESS;

    private string PathOf(string path) => Path.Combine(root, path.Trim('\\').Replace('\\', Path.DirectorySeparatorChar));

    public NTStatus CreateFile(out object? handle, out FileStatus fileStatus, string path, AccessMask desiredAccess, SmbFileAttributes fileAttributes, ShareAccess shareAccess,
        CreateDisposition createDisposition, CreateOptions createOptions, SecurityContext? securityContext)
    {
        handle = null;
        fileStatus = FileStatus.FILE_DOES_NOT_EXIST;
        var full = PathOf(path);
        var deleteOnClose = createOptions.HasFlag(CreateOptions.FILE_DELETE_ON_CLOSE);
        if (createOptions.HasFlag(CreateOptions.FILE_DIRECTORY_FILE))
        {
            if (File.Exists(full)) return NTStatus.STATUS_OBJECT_NAME_COLLISION;
            if (!Directory.Exists(full))
            {
                if (createDisposition == CreateDisposition.FILE_OPEN) return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                if (!Directory.Exists(Path.GetDirectoryName(full))) return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
                Directory.CreateDirectory(full);
            }
            handle = new Handle(full, null, deleteOnClose);
            return NTStatus.STATUS_SUCCESS;
        }

        if (!Directory.Exists(Path.GetDirectoryName(full))) return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
        if (Directory.Exists(full)) return NTStatus.STATUS_FILE_IS_A_DIRECTORY;
        if (createDisposition == CreateDisposition.FILE_OPEN && !File.Exists(full)) return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
        var writes = desiredAccess.HasFlag(AccessMask.GENERIC_WRITE);
        var opens = writes || desiredAccess.HasFlag(AccessMask.GENERIC_READ);
        handle = new Handle(full, opens ? new FileStream(full, FileMode.OpenOrCreate, writes ? FileAccess.ReadWrite : FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null, deleteOnClose);
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus CloseFile(object handle)
    {
        var file = (Handle)handle;
        file.Stream?.Dispose();
        if (!file.DeleteOnClose) return NTStatus.STATUS_SUCCESS;
        if (Directory.Exists(file.Path)) Directory.Delete(file.Path); else File.Delete(file.Path);
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
    {
        var stream = ((Handle)handle).Stream!;
        stream.Position = offset;
        var buffer = new byte[maxCount];
        var read = stream.ReadAtLeast(buffer, maxCount, throwOnEndOfStream: false);
        data = buffer[..read];
        return read == 0 && maxCount > 0 ? NTStatus.STATUS_END_OF_FILE : NTStatus.STATUS_SUCCESS;
    }

    public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
    {
        var stream = ((Handle)handle).Stream!;
        stream.Position = offset;
        stream.Write(data);
        numberOfBytesWritten = data.Length;
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus FlushFileBuffers(object handle) { ((Handle)handle).Stream?.Flush(); return NTStatus.STATUS_SUCCESS; }

    public NTStatus GetFileInformation(out FileInformation? result, object handle, FileInformationClass informationClass)
    {
        result = informationClass == FileInformationClass.FileStandardInformation ? new FileStandardInformation { EndOfFile = ((Handle)handle).Stream!.Length } : null;
        return result is null ? NTStatus.STATUS_NOT_SUPPORTED : NTStatus.STATUS_SUCCESS;
    }

    public NTStatus SetFileInformation(object handle, FileInformation information)
    {
        var file = (Handle)handle;
        switch (information)
        {
            case FileEndOfFileInformation end: file.Stream!.SetLength(end.EndOfFile); return NTStatus.STATUS_SUCCESS;
            case FileRenameInformationType2 rename when !rename.ReplaceIfExists && File.Exists(PathOf(rename.FileName)): return NTStatus.STATUS_OBJECT_NAME_COLLISION;
            case FileRenameInformationType2 rename: File.Move(file.Path, PathOf(rename.FileName), overwrite: true); return NTStatus.STATUS_SUCCESS;
            default: return NTStatus.STATUS_NOT_SUPPORTED;
        }
    }

    public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass)
    {
        result = [.. new[] { ".", ".." }.Concat(Directory.EnumerateFileSystemEntries(((Handle)handle).Path)).Select(entry => new FileDirectoryInformation
        {
            FileName = Path.GetFileName(entry),
            FileAttributes = entry is "." or ".." || Directory.Exists(entry) ? SmbFileAttributes.Directory : SmbFileAttributes.Normal,
            EndOfFile = File.Exists(entry) ? new FileInfo(entry).Length : 0
        })];
        return NTStatus.STATUS_NO_MORE_FILES;
    }

    public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => NTStatus.STATUS_NOT_SUPPORTED;
    public NTStatus UnlockFile(object handle, long byteOffset, long length) => NTStatus.STATUS_NOT_SUPPORTED;
    public NTStatus GetFileSystemInformation(out FileSystemInformation? result, FileSystemInformationClass informationClass) { result = null; return NTStatus.STATUS_NOT_SUPPORTED; }
    public NTStatus SetFileSystemInformation(FileSystemInformation information) => NTStatus.STATUS_NOT_SUPPORTED;
    public NTStatus GetSecurityInformation(out SecurityDescriptor? result, object handle, SecurityInformation securityInformation) { result = null; return NTStatus.STATUS_NOT_SUPPORTED; }
    public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => NTStatus.STATUS_NOT_SUPPORTED;
    public NTStatus NotifyChange(out object? ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) { ioRequest = null; return NTStatus.STATUS_NOT_SUPPORTED; }
    public NTStatus Cancel(object ioRequest) => NTStatus.STATUS_NOT_SUPPORTED;
    public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[]? output, int maxOutputLength) { output = null; return NTStatus.STATUS_NOT_SUPPORTED; }
}
