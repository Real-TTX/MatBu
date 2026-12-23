using Microsoft.Win32.SafeHandles;

namespace MatBu.Services.Repository;

/// <summary>
/// A folder of this computer. What is there already is compared and left alone when it is right; a file is written beside its name, flushed, read back and compared
/// block by block, and only then takes its name. Nothing that is not in the version is deleted.
/// <para>Nothing is ever written outside the folder: names like ".." are refused, and so is every path that leads through a symbolic link inside of it. The
/// folder itself may be a link.</para>
/// </summary>
public sealed class LocalRestoreTarget(string root) : IRestoreTarget, IRestoreTargetDetails
{
    private const string AccessListPrefix = "system.posix_acl_";
    private const FileAttributes RestoredAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;
    private const int SetIdBits = 0xC00;
    private const int OwnerAccess = 0x1C0;

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private readonly Lock _gate = new();
    private readonly HashSet<string> _notes = [];
    private readonly bool _isLinux = OperatingSystem.IsLinux();
    private string? _checkedFolder;
    private bool _isStarted;
    private (long Device, ulong Inode) _identity;
    private FolderList? _folders;
    private readonly RestoreNames _names = new();
    private bool? _ignoresCase;
    private string? _startingFolder;
    private readonly HashSet<string> _unswept = new(StringComparer.Ordinal);

    /// <summary>Every file is forced onto the disk before it counts. A disk does that for many files in the time it takes for one, so many are on their way at once.</summary>
    public int Parallelism => 32;
    public Action<ManifestEntry, long>? Advanced { get; set; }
    public IReadOnlyList<string> Notes { get { lock (_gate) return [.. _notes]; } }

    private enum Existing { Nothing, File, Folder, Link, Other }

    // ---- Paths --------------------------------------------------------------------------------------------------------------------

    private string FullPath(string path) => path.Length == 0 ? _root : Path.Join(_root, _isLinux ? path : path.Replace('/', Path.DirectorySeparatorChar));

    private static Existing Look(string path)
    {
        if (OperatingSystem.IsLinux())
            return LinuxFile.GetStatus(path)?.Type switch
            {
                null => Existing.Nothing,
                LinuxFileStatus.RegularFile => Existing.File,
                LinuxFileStatus.Folder => Existing.Folder,
                LinuxFileStatus.SymbolicLink => Existing.Link,
                _ => Existing.Other
            };
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (FileErrors.IsNotFound(ex)) { return Existing.Nothing; }
        var isFolder = attributes.HasFlag(FileAttributes.Directory);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) && (isFolder ? new DirectoryInfo(path).LinkTarget : new FileInfo(path).LinkTarget) is not null) return Existing.Link;
        return isFolder ? Existing.Folder : Existing.File;
    }

    public void Starting(ManifestEntry entry)
    {
        _names.Add(entry);
        // The entries of a folder follow each other, so each folder is noted once.
        if (_startingFolder == entry.Folder) return;
        _startingFolder = entry.Folder;
        lock (_gate) _unswept.Add(entry.Folder);
    }

    /// <summary>The place of an entry, after every folder above it was looked at and created where it was missing.</summary>
    private string Prepare(ManifestEntry entry)
    {
        RestoreContent.EnsureSafe(entry.Path, forWindows: OperatingSystem.IsWindows());
        lock (_gate)
        {
            if (!_isStarted) Directory.CreateDirectory(_root);
            EnsurePresent();
            if (_ignoresCase ??= IgnoresCase()) _names.EnsureFree(entry);
            EnsureFolders(entry.Folder);
            // Before anything of this run has such a name in there.
            if (_unswept.Remove(entry.Folder)) RemoveLeftovers(FullPath(entry.Folder));
        }
        return FullPath(entry.Path);
    }

    /// <summary>Not a question of the system: a share or a disk of Windows may be mounted here on Linux.</summary>
    private bool IgnoresCase()
    {
        var name = RestoreContent.NewPartialName();
        var path = FullPath(name);
        try
        {
            using (File.Create(path)) { }
            return File.Exists(FullPath(name.ToUpperInvariant()));
        }
        finally { Remove(path); }
    }

    /// <summary>Under <c>_gate</c>. Files come folder by folder, so the last one is worth remembering.</summary>
    private void EnsureFolders(string folder)
    {
        if (_checkedFolder == folder) return;
        for (var end = folder.Length == 0 ? -1 : 0; end >= 0 && end < folder.Length;)
        {
            end = folder.IndexOf('/', end + 1);
            if (end < 0) end = folder.Length;
            var path = FullPath(folder[..end]);
            switch (Look(path))
            {
                case Existing.Folder: break;
                case Existing.Nothing: Directory.CreateDirectory(path); break;
                case Existing.Link: throw new InvalidDataException($"„{folder[..end]}“ ist am Ziel ein symbolischer Link; hindurch wird nichts geschrieben");
                default: throw new InvalidDataException($"„{folder[..end]}“ ist am Ziel kein Ordner");
            }
        }
        _checkedFolder = folder;
    }

    /// <summary>A disk that was unmounted leaves an empty folder behind, and everything after that would silently land on another one.</summary>
    private void EnsurePresent()
    {
        var identity = !_isLinux ? (Directory.Exists(_root) ? (0, 0) : null) : LinuxFile.GetStatus(_root, follow: true) is { } status ? (status.Device, status.Inode) : ((long, ulong)?)null;
        if (identity is null || _isStarted && identity != _identity) throw Gone();
        _identity = identity.Value;
        _isStarted = true;
    }

    private RestoreTargetException Gone(Exception? inner = null) => new($"Das Ziel „{root}“ ist nicht mehr da. Ist der Datenträger oder die Freigabe eingehängt?", inner);

    /// <summary>A new, unused name in the folder of the entry; short, so it fits wherever the real name does.</summary>
    private static string PartialOf(string path) => Path.Join(Path.GetDirectoryName(path), RestoreContent.NewPartialName());

    /// <summary>Half written files of a restore that a power loss cut off. They are only in the way, so an error here is none of the restore.</summary>
    private static void RemoveLeftovers(string folder)
    {
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
            foreach (var path in Directory.GetFileSystemEntries(folder, "*" + RestoreContent.PartialEnding, options))
                if (RestoreContent.IsPartialName(Path.GetFileName(path)) && IsAbandoned(path)) Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A file that another restore is still writing cannot be opened for oneself alone.</summary>
    private static bool IsAbandoned(string path)
    {
        if (Look(path) is var kind and not Existing.File) return kind != Existing.Folder;
        try
        {
            using var alone = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Puts the finished entry in its place, whatever file or link was there. A folder is only replaced when it is empty.</summary>
    private void Publish(string partial, string path)
    {
        // Should an empty folder be replaced here, it must not count as checked any longer.
        lock (_gate) if (_checkedFolder is not null && (FullPath(_checkedFolder) + Path.DirectorySeparatorChar).StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)) _checkedFolder = null;
        switch (Look(path))
        {
            case Existing.Folder:
                try { Directory.Delete(path, recursive: false); }
                catch (IOException ex) { throw new IOException("Am Ziel liegt unter diesem Namen ein Ordner, der nicht leer ist", ex); }
                break;
            case Existing.Link when !_isLinux && File.GetAttributes(path).HasFlag(FileAttributes.Directory):
                Directory.Delete(path, recursive: false);
                break;
            case Existing.File when !_isLinux && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly):
                File.SetAttributes(path, FileAttributes.Normal);
                break;
        }
        // File.Move follows a symbolic link to see what it is to move, and refuses one that leads to a folder.
        if (_isLinux) LinuxFile.Rename(partial, path);
        else if (Directory.Exists(partial)) Directory.Move(partial, path);
        else File.Move(partial, path, overwrite: true);
    }

    /// <summary>A full or vanished target ends the run; any other error belongs to the one entry.</summary>
    private T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception ex) when (AsFatal(ex) is { } fatal) { throw fatal; }
    }

    private RestoreTargetException? AsFatal(Exception exception)
    {
        if (exception is RepositoryException or RestoreTargetException) return null;
        if (FileErrors.IsFull(exception)) return new RestoreTargetException($"Am Ziel „{root}“ ist kein Platz mehr. Nach dem Aufräumen kann die Wiederherstellung wiederholt werden; was schon da ist, bleibt.", exception);
        return exception is IOException && _isStarted && !Directory.Exists(_root) ? Gone(exception) : null;
    }

    // ---- Files --------------------------------------------------------------------------------------------------------------------

    public async Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken)
    {
        try { return await WriteAsync(entry, reader, cancellationToken); }
        catch (Exception ex) when (AsFatal(ex) is { } fatal) { throw fatal; }
    }

    private async Task<bool> WriteAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken)
    {
        var path = Prepare(entry);
        Action<long>? advanced = Advanced is { } report ? position => report(entry, position) : null;
        using var existing = Look(path) == Existing.File ? TryOpen(path) : null;
        var length = existing is null ? -1 : RandomAccess.GetLength(existing);
        if (existing is not null && length == entry.Size && await RestoreContent.IsSameAsync(entry, reader, ReadExisting, advanced, cancellationToken))
        {
            ApplyDetails(path, entry);
            return true;
        }

        var partial = PartialOf(path);
        var (writing, readingBack) = RestoreContent.InHalves(entry.Size, advanced);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Read, BufferSize = 0, Options = FileOptions.Asynchronous };
            // Nobody else may read it before it has its own rights; without known rights the usual ones of this system stay.
            if (!OperatingSystem.IsWindows() && entry.Mode is not null) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var output = new FileStream(partial, options))
            {
                var handle = output.SafeFileHandle;
                await RestoreContent.WriteAsync(entry, reader, existing is null ? null : (ReadExisting, length), (offset, content, token) => RandomAccess.WriteAsync(handle, content, offset, token), writing, cancellationToken);
                RandomAccess.SetLength(handle, entry.Size);
                // On a thread of its own: it waits for the disk, and so many waiting at once would leave none for the pages of MatBu.
                await Task.Factory.StartNew(() => output.Flush(flushToDisk: true), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                PosixFile.DropFromCache(handle);
                if (!await RestoreContent.IsSameAsync(entry, reader, (offset, buffer, token) => ReadAsync(handle, offset, buffer, token), readingBack, cancellationToken))
                    throw new IOException("Die Datei kam nicht so am Ziel an, wie sie geschrieben wurde");
            }
            if (_isLinux) ApplyDetails(partial, entry);
            // Windows does not replace a file that is still open, and changes the attributes when it does.
            existing?.Dispose();
            Publish(partial, path);
            if (!_isLinux) ApplyDetails(path, entry);
        }
        catch
        {
            Remove(partial);
            throw;
        }
        return false;

        ValueTask ReadExisting(long offset, Memory<byte> buffer, CancellationToken token) => ReadAsync(existing!, offset, buffer, token);
    }

    private static SafeFileHandle? TryOpen(string path)
    {
        try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        // It cannot be compared, but it can still be replaced.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async ValueTask ReadAsync(SafeFileHandle handle, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (buffer.Length > 0)
        {
            var read = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken);
            // Became shorter meanwhile: zeros are not the content, and the comparison notices.
            if (read == 0)
            {
                buffer.Span.Clear();
                return;
            }
            offset += read;
            buffer = buffer[read..];
        }
    }

    // ---- Links, pipes, devices ----------------------------------------------------------------------------------------------------

    public Task WriteLinkAsync(ManifestEntry entry, CancellationToken cancellationToken) => Task.Run(() => Guard(() =>
    {
        var path = Prepare(entry);
        switch (entry.Type)
        {
            case EntryType.HardLink: WriteHardLink(entry, path); break;
            case EntryType.SymbolicLink: WriteSymbolicLink(entry, path); break;
            case EntryType.Pipe or EntryType.Device when _isLinux: WriteSpecial(entry, path); break;
            default: throw new NotSupportedException("Pipes und Geräte gibt es nur unter Linux");
        }
        return true;
    }), cancellationToken);

    private void WriteHardLink(ManifestEntry entry, string path)
    {
        if (!_isLinux) throw new NotSupportedException("Harte Links werden hier als Kopie wiederhergestellt");
        var target = entry.Link ?? "";
        RestoreContent.EnsureSafe(target, forWindows: false);
        lock (_gate) EnsureFolders(ManifestOrder.Split(target).Folder);
        var source = LinuxFile.GetStatus(FullPath(target));
        if (source is not { Type: LinuxFileStatus.RegularFile } file) throw new FileNotFoundException("Die Datei, zu der der Link gehört, fehlt", target);
        // Already the same file: a rename of one name onto the other would do nothing and leave the temporary name behind.
        if (LinuxFile.GetStatus(path) is { } present && present.Device == file.Device && present.Inode == file.Inode) return;
        var partial = PartialOf(path);
        LinuxFile.CreateHardLink(FullPath(target), partial);
        PublishOrRemove(partial, path);
    }

    private void WriteSymbolicLink(ManifestEntry entry, string path)
    {
        var target = entry.Link ?? "";
        var isSame = Look(path) == Existing.Link && (_isLinux ? LinuxFile.ReadLink(path) : new FileInfo(path).LinkTarget) == target;
        if (!isSame)
        {
            var partial = PartialOf(path);
            if (_isLinux) LinuxFile.CreateSymbolicLink(target, partial);
            else if (((FileAttributes)(entry.Attributes ?? 0)).HasFlag(FileAttributes.Directory)) Directory.CreateSymbolicLink(partial, target);
            else File.CreateSymbolicLink(partial, target);
            PublishOrRemove(partial, path);
        }
        if (_isLinux) ApplyLinuxDetails(path, entry);
    }

    private void WriteSpecial(ManifestEntry entry, string path)
    {
        var status = LinuxFile.GetStatus(path);
        var isSame = entry.Type == EntryType.Pipe
            ? status?.Type == LinuxFileStatus.Pipe
            : status is { } present && present.Type == ((entry.Mode ?? 0) & LinuxFileStatus.TypeMask) && present.SpecialDevice == entry.Device;
        if (!isSame)
        {
            var partial = PartialOf(path);
            if (entry.Type == EntryType.Pipe) LinuxFile.CreatePipe(partial, entry.Mode ?? 0x180);
            else LinuxFile.CreateDevice(partial, entry.Mode ?? 0, entry.Device ?? 0);
            PublishOrRemove(partial, path);
        }
        ApplyLinuxDetails(path, entry);
    }

    private void PublishOrRemove(string partial, string path)
    {
        try { Publish(partial, path); }
        catch
        {
            Remove(partial);
            throw;
        }
    }

    // ---- Folders ------------------------------------------------------------------------------------------------------------------

    /// <summary>Its rights and time come at the end: until then MatBu must be able to write into it, and whatever is written changes the time.</summary>
    public Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken) => Task.Run(() => Guard(() =>
    {
        var path = Prepare(entry);
        switch (Look(path))
        {
            case Existing.Folder:
                if (_isLinux && LinuxFile.GetStatus(path) is { } status && (status.Permissions & OwnerAccess) != OwnerAccess) TryDetail(() => LinuxFile.SetPermissions(path, status.Permissions | OwnerAccess), RightsNote);
                break;
            case Existing.Link:
                throw new InvalidDataException("Am Ziel liegt unter diesem Namen ein symbolischer Link; hindurch wird nichts geschrieben");
            case var other:
                if (other != Existing.Nothing) File.Delete(path);
                if (!OperatingSystem.IsWindows() && entry.Mode is not null) Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                else Directory.CreateDirectory(path);
                break;
        }
        (_folders ??= new FolderList()).Add(entry);
        return true;
    }), cancellationToken);

    public Task FinishAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        // From the innermost outwards: a folder may lose the right to be entered.
        foreach (var entry in _folders?.Backwards() ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = FullPath(entry.Path);
            PosixFile.FlushFolder(path);
            try { ApplyDetails(path, entry); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Note("Bei einzelnen Ordnern konnten Rechte oder Zeiten nicht gesetzt werden."); }
        }
        PosixFile.FlushFolder(_root);
        _folders?.Dispose();
        _folders = null;
    }, cancellationToken);

    // ---- Owner, rights, times -----------------------------------------------------------------------------------------------------

    private const string OwnerNote = "Besitzer und Gruppe konnten nicht gesetzt werden, dafür braucht MatBu Root-Rechte. Die Dateien gehören dem Benutzer, unter dem MatBu läuft.";
    private const string RightsNote = "Das Ziel nimmt nicht alle Rechte an.";
    private const string AttributesNote = "Einzelne erweiterte Attribute konnten nicht gesetzt werden.";
    private const string TimeNote = "Das Ziel nimmt nicht alle Zeiten an.";

    private void Note(string text) { lock (_gate) _notes.Add(text); }

    /// <summary>Details a target cannot take are no reason to give up the content; they are said once.</summary>
    private bool TryDetail(Action action, string note)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) && !FileErrors.IsNotFound(ex))
        {
            Note(note);
            return false;
        }
    }

    private void ApplyDetails(string path, ManifestEntry entry)
    {
        if (_isLinux)
        {
            ApplyLinuxDetails(path, entry);
            return;
        }
        var isFolder = entry.Type == EntryType.Folder;
        TryDetail(() =>
        {
            var time = FileTimes.ToUtc(entry.Modified);
            // The oldest time Windows knows.
            if (time.Year < 1601) time = new DateTime(1601, 1, 2, 0, 0, 0, DateTimeKind.Utc);
            if ((isFolder ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path)) == time) return;
            if (!isFolder && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, FileAttributes.Normal);
            if (isFolder) Directory.SetLastWriteTimeUtc(path, time);
            else File.SetLastWriteTimeUtc(path, time);
        }, TimeNote);
        if (!OperatingSystem.IsWindows())
        {
            // A Mac: never with the rights of an owner who may be somebody else here.
            if (entry is { Mode: { } mode, Type: EntryType.File or EntryType.Folder }) TryDetail(() => SetRights(path, (UnixFileMode)(mode & 0xFFF & ~SetIdBits)), RightsNote);
            return;
        }
        if (entry.Attributes is not { } wanted) return;
        TryDetail(() =>
        {
            var present = File.GetAttributes(path);
            var next = present & ~RestoredAttributes & ~FileAttributes.Normal | (FileAttributes)wanted & RestoredAttributes;
            if (next != (present & ~FileAttributes.Normal)) File.SetAttributes(path, next == 0 ? FileAttributes.Normal : next);
        }, RightsNote);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void SetRights(string path, UnixFileMode mode) => File.SetUnixFileMode(path, mode);

    /// <summary>In this order, because Linux drops capabilities and set-user-id bits when the owner changes, and rewrites the access list when the rights change.</summary>
    private void ApplyLinuxDetails(string path, ManifestEntry entry)
    {
        if (LinuxFile.GetStatus(path) is not { } present) throw new FileNotFoundException("nicht vorhanden", path);
        var isOwned = true;
        if (entry.UserId is { } user && user != present.UserId || entry.GroupId is { } group && group != present.GroupId)
            isOwned = TryDetail(() => LinuxFile.SetOwner(path, entry.UserId, entry.GroupId), OwnerNote);
        var isLink = entry.Type == EntryType.SymbolicLink;
        if (!isLink && entry.ExtendedAttributes is { Count: > 0 }) SetAttributes(isAccessList: false);
        if (!isLink && entry.Mode is { } mode)
        {
            // Another owner must not inherit a program that runs with the rights of its owner.
            var permissions = mode & (isOwned ? 0xFFF : 0xFFF & ~SetIdBits);
            if (LinuxFile.GetStatus(path)?.Permissions != permissions) TryDetail(() => LinuxFile.SetPermissions(path, permissions), RightsNote);
        }
        if (!isLink && entry.ExtendedAttributes is { Count: > 0 }) SetAttributes(isAccessList: true);
        // A folder can pass an access list on to everything created in it, and that may allow more than the original did. A warning says that the attributes were not readable.
        if (!isLink && entry is { Mode: not null, Warning: null }) RemoveInheritedAccess();
        if (LinuxFile.GetStatus(path)?.Modified != entry.Modified) TryDetail(() => LinuxFile.SetModified(path, entry.Modified), TimeNote);

        void SetAttributes(bool isAccessList)
        {
            Dictionary<string, byte[]>? known = null;
            TryDetail(() => known = LinuxFile.GetAttributes(path), AttributesNote);
            foreach (var (name, value) in entry.ExtendedAttributes!)
                if (name.StartsWith(AccessListPrefix, StringComparison.Ordinal) == isAccessList && !(known?.TryGetValue(name, out var old) == true && old.AsSpan().SequenceEqual(value)))
                    TryDetail(() => LinuxFile.SetAttribute(path, name, value), AttributesNote);
        }

        void RemoveInheritedAccess()
        {
            Dictionary<string, byte[]>? known = null;
            TryDetail(() => known = LinuxFile.GetAttributes(path), AttributesNote);
            foreach (var name in known?.Keys.Where(name => name.StartsWith(AccessListPrefix, StringComparison.Ordinal) && entry.ExtendedAttributes?.ContainsKey(name) != true) ?? [])
                TryDetail(() => LinuxFile.RemoveAttribute(path, name), RightsNote);
        }
    }

    public ValueTask DisposeAsync()
    {
        _folders?.Dispose();
        return ValueTask.CompletedTask;
    }
}
