using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;
using SMBLibrary;
using SMBLibrary.Client;
using Xunit.Sdk;
using SmbFileAttributes = SMBLibrary.FileAttributes;

namespace MatBu.Tests.Repository;

/// <summary>Runs a theory once with the share in memory and, where MATBU_TEST_SMB names a real one (the CI), a second time there.</summary>
public sealed class SharesAttribute : DataAttribute
{
    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [[false]];
}

/// <summary>The second run of a theory with <see cref="SharesAttribute"/>: on the share MATBU_TEST_SMB names; skipped without one.</summary>
public sealed class RealShareAttribute : DataAttribute
{
    public RealShareAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MATBU_TEST_SMB"))) Skip = "MATBU_TEST_SMB is not set";
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [[true]];
}

public enum SmbFault
{
    None,
    /// <summary>The connection breaks before the request reaches the server.</summary>
    RequestLost,
    /// <summary>The server does what it was asked, but the connection breaks before its answer arrives.</summary>
    AnswerLost,
    /// <summary>The connection is given up while the server has not even begun; it does what it was asked some operations later, beside the new connection.</summary>
    DoneLate
}

/// <summary>
/// A share of its own for one test, in memory or in a new folder of the real one, with connections that break where the test wants it. Everything between the
/// repository and SMBLibrary is the real code.
/// </summary>
internal sealed class SmbTestShare : IAsyncDisposable
{
    private const int LateBy = 4;
    private readonly bool _isReal;
    private readonly List<(int Due, Action Action)> _late = [];
    private int _operations;

    public SmbTestShare(bool isReal, string folder = @"Ordner ä\tief")
    {
        _isReal = isReal;
        var parts = isReal ? Environment.GetEnvironmentVariable("MATBU_TEST_SMB")!.Split('|') : [@"\\speicher\backup", "probe", "geheim"];
        TestFolder = $@"{parts[0]}\{Guid.NewGuid():N}";
        Location = $@"{TestFolder}\{folder}";
        Credential = (parts[1], parts[2]);
        // The waits between the tries are the only thing that is shorter than in real life.
        Smb = new SmbClientService(NullLogger<SmbClientService>.Instance) { RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(1), 5)] };
        Smb.Sessions.Open = Connect;
        Storage = NewStorage();
    }

    public MemoryShare Memory { get; } = new();
    public SmbClientService Smb { get; }
    public SmbRepositoryStorage Storage { get; }
    public string TestFolder { get; }
    public string Location { get; }
    public (string Username, string Password) Credential { get; }

    /// <summary>What happens to the operation with this name and number (counted from the last <see cref="CountFromHere"/>).</summary>
    public Func<string, int, SmbFault> Fault { get; set; } = (_, _) => SmbFault.None;
    /// <summary>The server does not answer at all.</summary>
    public bool IsDown { get; set; }
    public ConcurrentQueue<string> Operations { get; } = new();
    public ConcurrentQueue<SmbSession> Sessions { get; } = new();

    public SmbRepositoryStorage NewStorage(string? location = null) => new(Smb, location ?? Location, Credential);

    public void CountFromHere()
    {
        _operations = 0;
        Operations.Clear();
    }

    public int Count(string operation) => Operations.Count(name => name == operation);

    /// <summary>The server carries out what is still waiting (<see cref="SmbFault.DoneLate"/>).</summary>
    public void DoLate(bool all = true)
    {
        List<Action> due;
        lock (_late)
        {
            due = [.. _late.Where(item => all || item.Due <= _operations).Select(item => item.Action)];
            _late.RemoveAll(item => all || item.Due <= _operations);
        }
        foreach (var action in due) action();
    }

    private SmbSession Connect(SmbSessionKey key)
    {
        if (IsDown) throw new SmbOperationException("SMB-Server ist nicht erreichbar.", isTransient: true);
        SmbSession session;
        if (_isReal)
        {
            var real = SmbSession.Open(key);
            var store = new BreakableStore(real.Store, Next, Later, real.Abandon);
            session = new SmbSession(key, store, () => !store.IsBroken && !IsDown && real.IsConnected, () => { }, store.Drop);
        }
        else
        {
            var connection = Memory.Connect();
            var store = new BreakableStore(connection, Next, Later, connection.Drop);
            session = new SmbSession(key, store, () => !store.IsBroken && !IsDown, () => { }, store.Drop);
        }
        Sessions.Enqueue(session);
        return session;
    }

    private SmbFault Next(string operation)
    {
        if (IsDown) return SmbFault.RequestLost;
        Operations.Enqueue(operation);
        var number = Interlocked.Increment(ref _operations);
        DoLate(all: false);
        return Fault(operation, number);
    }

    private void Later(Action action) { lock (_late) _late.Add((_operations + LateBy, action)); }

    public async ValueTask DisposeAsync()
    {
        Fault = (_, _) => SmbFault.None;
        IsDown = false;
        DoLate();
        if (_isReal)
        {
            // Through a storage without the rules of a repository: everything below the folder of the test.
            await RemoveAsync(TestFolder);
        }
        Smb.Dispose();
    }

    private async Task RemoveAsync(string folder)
    {
        foreach (var entry in await Smb.ListFolderAsync(folder, "", Credential, default))
            if (entry.IsFolder) await RemoveAsync($@"{folder}\{entry.Name}");
            else await Smb.DeleteRemoteFileAsync(folder, entry.Name, Credential, default);
        await Smb.DeleteEmptyFolderAsync(folder, "", new SmbFolderCache(""), Credential, default);
    }
}

/// <summary>Passes every call on, until a fault breaks the connection; from then on it behaves like SMBLibrary without a connection.</summary>
internal sealed class BreakableStore(ISMBFileStore inner, Func<string, SmbFault> next, Action<Action> later, Action drop) : ISMBFileStore
{
    private volatile bool _isWaiting;
    private volatile bool _isBroken;
    public bool IsBroken { get => _isBroken; private set => _isBroken = value; }

    /// <summary>The server closes what the client had open, but not before it has done what is still waiting.</summary>
    public void Drop()
    {
        IsBroken = true;
        if (!_isWaiting) drop();
    }

    public uint MaxReadSize => inner.MaxReadSize;
    public uint MaxWriteSize => inner.MaxWriteSize;

    private NTStatus Do(string operation, Func<NTStatus> action)
    {
        if (IsBroken) throw new InvalidOperationException("The client is no longer connected");
        switch (next(operation))
        {
            case SmbFault.RequestLost:
                IsBroken = true;
                return NTStatus.STATUS_INVALID_SMB;
            case SmbFault.AnswerLost:
                action();
                IsBroken = true;
                return NTStatus.STATUS_INVALID_SMB;
            case SmbFault.DoneLate:
                IsBroken = true;
                _isWaiting = true;
                later(() =>
                {
                    action();
                    drop();
                });
                return NTStatus.STATUS_INVALID_SMB;
            default:
                var status = action();
                if (!IsBroken) return status;
                // Cut by another thread while it was on its way: what it has opened is closed, too, and the answer does not arrive.
                drop();
                return NTStatus.STATUS_INVALID_SMB;
        }
    }

    public NTStatus CreateFile(out object handle, out FileStatus fileStatus, string path, AccessMask desiredAccess, SmbFileAttributes fileAttributes, ShareAccess shareAccess, CreateDisposition createDisposition, CreateOptions createOptions, SecurityContext securityContext)
    {
        object found = null!;
        FileStatus state = default;
        var status = Do("open", () => inner.CreateFile(out found, out state, path, desiredAccess, fileAttributes, shareAccess, createDisposition, createOptions, securityContext));
        handle = status == NTStatus.STATUS_SUCCESS ? found : null!;
        fileStatus = state;
        return status;
    }

    public NTStatus CloseFile(object handle) => Do("close", () => inner.CloseFile(handle));

    public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
    {
        byte[] read = null!;
        var status = Do("read", () => inner.ReadFile(out read, handle, offset, maxCount));
        data = read;
        return status;
    }

    public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
    {
        var written = 0;
        var status = Do("write", () => inner.WriteFile(out written, handle, offset, data));
        numberOfBytesWritten = written;
        return status;
    }

    public NTStatus FlushFileBuffers(object handle) => Do("flush", () => inner.FlushFileBuffers(handle));

    public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass)
    {
        List<QueryDirectoryFileInformation> found = [];
        var status = Do("list", () => inner.QueryDirectory(out found, handle, fileName, informationClass));
        result = found;
        return status;
    }

    public NTStatus GetFileInformation(out FileInformation result, object handle, FileInformationClass informationClass)
    {
        FileInformation found = null!;
        var status = Do("info", () => inner.GetFileInformation(out found, handle, informationClass));
        result = found;
        return status;
    }

    public NTStatus SetFileInformation(object handle, FileInformation information) =>
        Do(information is FileRenameInformationType2 ? "rename" : "set", () => inner.SetFileInformation(handle, information));

    public NTStatus GetFileSystemInformation(out FileSystemInformation result, FileSystemInformationClass informationClass)
    {
        FileSystemInformation found = null!;
        var status = Do("space", () => inner.GetFileSystemInformation(out found, informationClass));
        result = found;
        return status;
    }

    public NTStatus Disconnect() => IsBroken ? NTStatus.STATUS_INVALID_SMB : inner.Disconnect();
    public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => throw new NotImplementedException();
    public NTStatus UnlockFile(object handle, long byteOffset, long length) => throw new NotImplementedException();
    public NTStatus SetFileSystemInformation(FileSystemInformation information) => throw new NotImplementedException();
    public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation) => throw new NotImplementedException();
    public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => throw new NotImplementedException();
    public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) => throw new NotImplementedException();
    public NTStatus Cancel(object ioRequest) => throw new NotImplementedException();
    public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength) => throw new NotImplementedException();
}

/// <summary>A share in memory with the answers of a Samba server as far as MatBu relies on them. The same tests run against the real one, which keeps this one honest.</summary>
internal sealed class MemoryShare
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.OrdinalIgnoreCase) { [""] = new Node { IsFolder = true } };

    private sealed class Node
    {
        public bool IsFolder;
        public byte[] Content = [];
        public int Length;
        public int Flushed;
        public bool IsDeleted;
        public readonly long Id = Interlocked.Increment(ref _lastId);
        public readonly DateTime Created = DateTime.UtcNow;
        public DateTime Modified = DateTime.UtcNow;
        public DateTime Changed = DateTime.UtcNow;
        public SmbFileAttributes Attributes;
        public (int Length, DateTime Modified, DateTime Changed) WhenClosed;
        public SmbFileAttributes AllAttributes => IsFolder ? Attributes | SmbFileAttributes.Directory : Attributes == 0 ? SmbFileAttributes.Archive : Attributes;
    }

    private static long _lastId;

    private sealed class Handle
    {
        public required Node Node;
        public bool DeleteOnClose;
        public bool HasWritten;
        public bool IsClosed;
    }

    public StorageSpace? Space { get; set; } = new StorageSpace(500L << 30, 1000L << 30);
    /// <summary>So many more bytes fit.</summary>
    public long Room { get; set; } = long.MaxValue;
    public bool RefusesFlush { get; set; }
    /// <summary>A server that does not give a file the name of another one, although it was asked to replace it.</summary>
    public bool CannotReplace { get; set; }
    /// <summary>Another program has this file open, and lets nobody write to it meanwhile.</summary>
    public Func<string, bool> IsReadByOthers { get; set; } = _ => false;
    /// <summary>An older server that names neither file ids nor kinds of links.</summary>
    public bool KnowsOnlySimpleLists { get; set; }
    /// <summary>As Windows does it: while a program has a file open, the folder shows it as it was before.</summary>
    public bool ListsWhatWasClosed { get; set; }
    /// <summary>Changes the bytes on their way to the disk.</summary>
    public Action<string, byte[]>? Damage { get; set; }
    /// <summary>The disk cannot read this file any more.</summary>
    public Func<string, bool> IsUnreadable { get; set; } = _ => false;

    public Connection Connect() => new(this);

    public string[] Files(string part) { lock (_gate) return [.. _nodes.Where(pair => !pair.Value.IsFolder && pair.Key.Contains(part)).Select(pair => pair.Key)]; }

    public byte[] this[string path] { get { lock (_gate) return _nodes[path].Content[.._nodes[path].Length]; } }

    /// <summary>What a power failure does: bytes that were accepted but not flushed are gone, or there are zeros in their place.</summary>
    public void LoseUnflushed(bool leaveZeros)
    {
        lock (_gate)
            foreach (var node in _nodes.Values.Where(node => node.Flushed < node.Length))
                if (leaveZeros) Array.Clear(node.Content, node.Flushed, node.Length - node.Flushed);
                else node.Length = node.Flushed;
    }

    /// <summary>The disk is not mounted at the server: the share is there, but empty.</summary>
    public IDisposable Unmount()
    {
        lock (_gate)
        {
            var all = _nodes.ToList();
            foreach (var (path, _) in all) if (path.Length > 0) _nodes.Remove(path);
            return new Mounting(this, all);
        }
    }

    private sealed class Mounting(MemoryShare share, List<KeyValuePair<string, Node>> nodes) : IDisposable
    {
        public void Dispose()
        {
            lock (share._gate)
            {
                share._nodes.Clear();
                foreach (var (path, node) in nodes) share._nodes[path] = node;
            }
        }
    }

    private static string ParentOf(string path) => path.LastIndexOf('\\') is var end and > 0 ? path[..end] : "";
    private string PathOf(Node node) => _nodes.First(pair => pair.Value == node).Key;
    private IEnumerable<KeyValuePair<string, Node>> In(string folder) => _nodes.Where(pair => pair.Key.Length > 0 && ParentOf(pair.Key).Equals(folder, StringComparison.OrdinalIgnoreCase));

    public sealed class Connection(MemoryShare share) : ISMBFileStore
    {
        private readonly List<Handle> _handles = [];
        public uint MaxReadSize => 1024 * 1024;
        public uint MaxWriteSize => 1024 * 1024;

        /// <summary>The server notices that the client is gone and closes what it had open.</summary>
        public void Drop() { lock (share._gate) foreach (var handle in _handles.ToList()) Close(handle); }

        private NTStatus Close(Handle handle)
        {
            if (handle.IsClosed) return NTStatus.STATUS_FILE_CLOSED;
            handle.IsClosed = true;
            if (handle.HasWritten) handle.Node.WhenClosed = (handle.Node.Length, handle.Node.Modified, handle.Node.Changed);
            _handles.Remove(handle);
            if (handle.DeleteOnClose && !handle.Node.IsDeleted)
            {
                share._nodes.Remove(share.PathOf(handle.Node));
                handle.Node.IsDeleted = true;
            }
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus CreateFile(out object handle, out FileStatus fileStatus, string path, AccessMask desiredAccess, SmbFileAttributes fileAttributes, ShareAccess shareAccess, CreateDisposition createDisposition, CreateOptions createOptions, SecurityContext securityContext)
        {
            lock (share._gate)
            {
                handle = null!;
                fileStatus = FileStatus.FILE_OPENED;
                var wantsFolder = createOptions.HasFlag(CreateOptions.FILE_DIRECTORY_FILE);
                if (!share._nodes.TryGetValue(path, out var node))
                {
                    if (!share._nodes.TryGetValue(ParentOf(path), out var parent) || !parent.IsFolder) return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
                    if (createDisposition == CreateDisposition.FILE_OPEN) return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                    share._nodes[path] = node = new Node { IsFolder = wantsFolder };
                    fileStatus = FileStatus.FILE_CREATED;
                }
                if (node.IsFolder && createOptions.HasFlag(CreateOptions.FILE_NON_DIRECTORY_FILE)) return NTStatus.STATUS_FILE_IS_A_DIRECTORY;
                if (!node.IsFolder && wantsFolder) return NTStatus.STATUS_NOT_A_DIRECTORY;
                if (desiredAccess.HasFlag(AccessMask.GENERIC_WRITE) && share.IsReadByOthers(path)) return NTStatus.STATUS_SHARING_VIOLATION;
                var opened = new Handle { Node = node, DeleteOnClose = createOptions.HasFlag(CreateOptions.FILE_DELETE_ON_CLOSE) };
                _handles.Add(opened);
                handle = opened;
                return NTStatus.STATUS_SUCCESS;
            }
        }

        public NTStatus CloseFile(object handle) { lock (share._gate) return Close((Handle)handle); }

        public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
        {
            lock (share._gate)
            {
                data = null!;
                var node = ((Handle)handle).Node;
                if (((Handle)handle).IsClosed) return NTStatus.STATUS_FILE_CLOSED;
                if (offset >= node.Length) return NTStatus.STATUS_END_OF_FILE;
                if (share.IsUnreadable(share.PathOf(node))) return NTStatus.STATUS_DATA_ERROR;
                data = node.Content.AsSpan((int)offset, Math.Min(maxCount, node.Length - (int)offset)).ToArray();
                return NTStatus.STATUS_SUCCESS;
            }
        }

        public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
        {
            lock (share._gate)
            {
                numberOfBytesWritten = 0;
                var node = ((Handle)handle).Node;
                if (((Handle)handle).IsClosed) return NTStatus.STATUS_FILE_CLOSED;
                if (data.Length > share.Room) return NTStatus.STATUS_DISK_FULL;
                share.Room -= data.Length;
                data = [.. data];
                share.Damage?.Invoke(share.PathOf(node), data);
                var end = (int)offset + data.Length;
                if (node.Content.Length < end) Array.Resize(ref node.Content, Math.Max(end, node.Content.Length * 2));
                data.CopyTo(node.Content, offset);
                ((Handle)handle).HasWritten = true;
                node.Length = Math.Max(node.Length, end);
                node.Modified = node.Changed = DateTime.UtcNow;
                numberOfBytesWritten = data.Length;
                return NTStatus.STATUS_SUCCESS;
            }
        }

        // What SMBLibrary makes of a refusal: "no answer in time", at once.
        public NTStatus FlushFileBuffers(object handle)
        {
            lock (share._gate)
            {
                if (share.RefusesFlush) return NTStatus.STATUS_IO_TIMEOUT;
                ((Handle)handle).Node.Flushed = ((Handle)handle).Node.Length;
                return NTStatus.STATUS_SUCCESS;
            }
        }

        public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass)
        {
            lock (share._gate)
            {
                result = [];
                var hasIds = informationClass == FileInformationClass.FileIdBothDirectoryInformation;
                if (hasIds && share.KnowsOnlySimpleLists) return NTStatus.STATUS_INVALID_INFO_CLASS;
                var self = ((Handle)handle).Node;
                foreach (var (path, node) in share.In(share.PathOf(self)).Prepend(new("..", self)).Prepend(new(".", self)))
                {
                    var name = path[(path.LastIndexOf('\\') + 1)..];
                    var (length, modified, changed) = share.ListsWhatWasClosed && !node.IsFolder ? node.WhenClosed : (node.Length, node.Modified, node.Changed);
                    result.Add(hasIds
                        ? new FileIdBothDirectoryInformation { FileName = name, EndOfFile = length, FileAttributes = node.AllAttributes, LastWriteTime = modified, ChangeTime = changed, CreationTime = node.Created, FileId = (ulong)node.Id }
                        : new FileDirectoryInformation { FileName = name, EndOfFile = length, FileAttributes = node.AllAttributes, LastWriteTime = modified, ChangeTime = changed, CreationTime = node.Created });
                }
                return NTStatus.STATUS_NO_MORE_FILES;
            }
        }

        public NTStatus GetFileInformation(out FileInformation result, object handle, FileInformationClass informationClass)
        {
            lock (share._gate)
            {
                var node = ((Handle)handle).Node;
                result = informationClass == FileInformationClass.FileNetworkOpenInformation
                    ? new FileNetworkOpenInformation { EndOfFile = node.Length, FileAttributes = node.AllAttributes, LastWriteTime = node.Modified, ChangeTime = node.Changed, CreationTime = node.Created }
                    : new FileStandardInformation { EndOfFile = node.Length };
            }
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus SetFileInformation(object handle, FileInformation information)
        {
            lock (share._gate)
            {
                var node = ((Handle)handle).Node;
                if (node.IsDeleted) return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                ((Handle)handle).HasWritten = true;
                switch (information)
                {
                    case FileRenameInformationType2 rename:
                        if (!share._nodes.ContainsKey(ParentOf(rename.FileName))) return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
                        if (share._nodes.TryGetValue(rename.FileName, out var present) && present != node && (!rename.ReplaceIfExists || share.CannotReplace)) return NTStatus.STATUS_OBJECT_NAME_COLLISION;
                        share._nodes.Remove(share.PathOf(node));
                        share._nodes[rename.FileName] = node;
                        return NTStatus.STATUS_SUCCESS;
                    case FileBasicInformation basic:
                        if (basic.LastWriteTime.Time is { } modified) node.Modified = modified;
                        if (basic.FileAttributes != 0) node.Attributes = basic.FileAttributes & ~(SmbFileAttributes.Directory | SmbFileAttributes.Normal);
                        node.Changed = DateTime.UtcNow;
                        return NTStatus.STATUS_SUCCESS;
                    case FileEndOfFileInformation end:
                        node.Length = (int)end.EndOfFile;
                        node.Flushed = Math.Min(node.Flushed, node.Length);
                        return NTStatus.STATUS_SUCCESS;
                    case FileDispositionInformation { DeletePending: true }:
                        if (node.IsFolder && share.In(share.PathOf(node)).Any()) return NTStatus.STATUS_DIRECTORY_NOT_EMPTY;
                        ((Handle)handle).DeleteOnClose = true;
                        return NTStatus.STATUS_SUCCESS;
                    default:
                        return NTStatus.STATUS_NOT_SUPPORTED;
                }
            }
        }

        public NTStatus GetFileSystemInformation(out FileSystemInformation result, FileSystemInformationClass informationClass)
        {
            result = null!;
            if (informationClass == FileSystemInformationClass.FileFsObjectIdInformation && !share.ListsWhatWasClosed)
            {
                var mark = new byte[48];
                BinaryPrimitives.WriteUInt32LittleEndian(mark, 0x536D4261);
                result = new FileFsObjectIdInformation { ExtendedInfo = mark };
                return NTStatus.STATUS_SUCCESS;
            }
            // An older server: it only knows the short form.
            if (share.Space is not { } space || informationClass != FileSystemInformationClass.FileFsSizeInformation) return NTStatus.STATUS_INVALID_INFO_CLASS;
            result = new FileFsSizeInformation { TotalAllocationUnits = space.TotalBytes / 4096, AvailableAllocationUnits = space.FreeBytes / 4096, SectorsPerAllocationUnit = 8, BytesPerSector = 512 };
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus Disconnect() => NTStatus.STATUS_SUCCESS;
        public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => throw new NotImplementedException();
        public NTStatus UnlockFile(object handle, long byteOffset, long length) => throw new NotImplementedException();
        public NTStatus SetFileSystemInformation(FileSystemInformation information) => throw new NotImplementedException();
        public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation) => throw new NotImplementedException();
        public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => throw new NotImplementedException();
        public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) => throw new NotImplementedException();
        public NTStatus Cancel(object ioRequest) => throw new NotImplementedException();
        public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength) => throw new NotImplementedException();
    }
}
