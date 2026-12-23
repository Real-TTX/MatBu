using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MatBu.Services.Repository;

/// <summary>What Linux knows about a file. Times are nanoseconds since 1970, <see cref="Mode"/> includes the type.</summary>
public readonly record struct LinuxFileStatus(int Mode, uint LinkCount, uint UserId, uint GroupId, ulong Inode, long Size, long Modified, long Changed, long Device, long SpecialDevice)
{
    public const int TypeMask = 0xF000;
    public const int Socket = 0xC000, SymbolicLink = 0xA000, RegularFile = 0x8000, BlockDevice = 0x6000, Folder = 0x4000, CharacterDevice = 0x2000, Pipe = 0x1000;

    public int Type => Mode & TypeMask;
    public int Permissions => Mode & 0xFFF;
}

/// <summary>
/// The calls of Linux a complete backup needs and .NET does not offer: inode, device and change time of a file (statx), owner, extended attributes, links,
/// pipes and devices, always of the entry itself and never of what a symbolic link points to. Only for 64-bit systems; nothing here may be called on Windows.
/// </summary>
public static class LinuxFile
{
    public const int NotPermitted = 1, NotFound = 2, Interrupted = 4, InputOutput = 5, AccessDenied = 13, CrossDevice = 18, NotAFolder = 20, NoSpace = 28, ReadOnlyFileSystem = 30, TooManyLinks = 31, BufferTooSmall = 34,
        TooManySymbolicLinks = 40, NoAttribute = 61, NotSupported = 95, QuotaExceeded = 122;

    private const int CurrentFolder = -100;
    private const int DoNotFollow = 0x100;
    private const uint BasicStatus = 0x7FF;
    private const long KeepTime = (1L << 30) - 2;

    // Two of the flags of open() differ between the processors MatBu runs on.
    private static readonly bool IsArm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
    private static readonly int OpenNoFollow = IsArm ? 0x8000 : 0x20000;
    private static readonly int OpenFolder = IsArm ? 0x4000 : 0x10000;
    private const int OpenNonBlocking = 0x800;
    private const int OpenCloseOnExec = 0x80000;

    // Names and targets of links that are not UTF-8 must be noticed, not silently changed.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Null when there is no such entry. Every other error is an exception (<see cref="UnauthorizedAccessException"/> or <see cref="IOException"/> with the error number).</summary>
    public static LinuxFileStatus? GetStatus(string path, bool follow = false)
    {
        var buffer = new byte[256];
        if (StatX(CurrentFolder, path, follow ? 0 : DoNotFollow, BasicStatus, buffer) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return error is NotFound or NotAFolder ? null : throw Failure(path, error);
        }
        var status = buffer.AsSpan();
        return new LinuxFileStatus(
            BinaryPrimitives.ReadUInt16LittleEndian(status[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(status[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(status[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(status[24..]),
            BinaryPrimitives.ReadUInt64LittleEndian(status[32..]),
            BinaryPrimitives.ReadInt64LittleEndian(status[40..]),
            ReadTime(status[112..]),
            ReadTime(status[96..]),
            Join(BinaryPrimitives.ReadUInt32LittleEndian(status[136..]), BinaryPrimitives.ReadUInt32LittleEndian(status[140..])),
            Join(BinaryPrimitives.ReadUInt32LittleEndian(status[128..]), BinaryPrimitives.ReadUInt32LittleEndian(status[132..])));

        static long Join(uint major, uint minor) => (long)major << 32 | minor;
        static long ReadTime(ReadOnlySpan<byte> time) => FileTimes.FromSeconds(BinaryPrimitives.ReadInt64LittleEndian(time), BinaryPrimitives.ReadUInt32LittleEndian(time[8..]));
    }

    /// <summary>What an entry takes of the disk (holes in a file take nothing) and when it was written last, in nanoseconds since 1970; null when it is gone.</summary>
    public static (int Type, long AllocatedBytes, long Modified)? GetUsage(string path)
    {
        var buffer = new byte[256];
        if (StatX(CurrentFolder, path, DoNotFollow, BasicStatus, buffer) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return error is NotFound or NotAFolder ? null : throw Failure(path, error);
        }
        var status = buffer.AsSpan();
        return (BinaryPrimitives.ReadUInt16LittleEndian(status[28..]) & LinuxFileStatus.TypeMask, BinaryPrimitives.ReadInt64LittleEndian(status[48..]) * 512,
            FileTimes.FromSeconds(BinaryPrimitives.ReadInt64LittleEndian(status[112..]), BinaryPrimitives.ReadUInt32LittleEndian(status[120..])));
    }

    /// <summary>Opens a regular file. A link or a pipe that has taken its place meanwhile is neither followed nor waited for.</summary>
    public static SafeFileHandle OpenForReading(string path)
    {
        var descriptor = OpenRaw(path, OpenNoFollow | OpenNonBlocking | OpenCloseOnExec);
        if (descriptor >= 0) return new SafeFileHandle(descriptor, ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        throw error == TooManySymbolicLinks ? new FileNotFoundException("Die Datei ist jetzt ein symbolischer Link.", path) : Failure(path, error);
    }

    /// <summary>Throws when the folder exists but cannot be listed.</summary>
    public static void EnsureFolderReadable(string path)
    {
        var descriptor = OpenRaw(path, OpenFolder | OpenNoFollow | OpenNonBlocking | OpenCloseOnExec);
        if (descriptor < 0) throw Failure(path, Marshal.GetLastPInvokeError());
        _ = CloseRaw(descriptor);
    }

    private static int OpenRaw(string path, int flags)
    {
        while (true)
        {
            var descriptor = OpenFile(path, flags);
            if (descriptor >= 0 || Marshal.GetLastPInvokeError() != Interrupted) return descriptor;
        }
    }

    /// <summary>The target of a symbolic link as it stands there; null when there is no link (any more).</summary>
    public static string? ReadLink(string path)
    {
        for (var size = 1024; ; size *= 4)
        {
            var buffer = new byte[size];
            var length = ReadLinkRaw(path, buffer, buffer.Length);
            if (length < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                return error is NotFound or NotAFolder or 22 ? null : throw Failure(path, error);
            }
            if (length == size) continue;
            try { return StrictUtf8.GetString(buffer, 0, (int)length); }
            catch (DecoderFallbackException ex) { throw new IOException("Das Ziel des Links ist kein gültiges UTF-8", ex); }
        }
    }

    /// <summary>All extended attributes (also access lists and capabilities, which Linux keeps there); null when there are none or the file system has none.</summary>
    public static Dictionary<string, byte[]>? GetAttributes(string path)
    {
        byte[] names;
        while (true)
        {
            var needed = ListAttributes(path, null, 0);
            if (needed == 0) return null;
            if (needed < 0) return NoAttributes();
            names = new byte[needed + 256];
            var length = ListAttributes(path, names, names.Length);
            if (length < 0)
            {
                if (Marshal.GetLastPInvokeError() == BufferTooSmall) continue;
                return NoAttributes();
            }
            names = names[..(int)length];
            break;
        }

        var result = new Dictionary<string, byte[]>();
        for (var start = 0; start < names.Length;)
        {
            var end = Array.IndexOf(names, (byte)0, start);
            if (end < 0) break;
            var name = Encoding.UTF8.GetString(names, start, end - start);
            start = end + 1;
            if (GetAttribute(path, name) is { } value) result[name] = value;
        }
        return result.Count == 0 ? null : result;

        Dictionary<string, byte[]>? NoAttributes()
        {
            var error = Marshal.GetLastPInvokeError();
            return error is NotSupported or NotFound or NotAFolder ? null : throw Failure(path, error);
        }
    }

    private static byte[]? GetAttribute(string path, string name)
    {
        while (true)
        {
            var needed = ReadAttribute(path, name, null, 0);
            var value = new byte[Math.Max(0, needed)];
            var length = needed <= 0 ? needed : ReadAttribute(path, name, value, value.Length);
            if (length >= 0) return length == value.Length ? value : value[..(int)length];
            var error = Marshal.GetLastPInvokeError();
            if (error == BufferTooSmall) continue;
            // Gone since the list was made, or a name the file system lists but does not serve (seen with network file systems).
            return error is NoAttribute or NotSupported or NotFound ? null : throw Failure(path, error);
        }
    }

    public static void SetAttribute(string path, string name, byte[] value) => Check(path, WriteAttribute(path, name, value, value.Length, 0));
    public static void RemoveAttribute(string path, string name) => Check(path, DeleteAttribute(path, name));
    /// <summary>Null = stays as it is.</summary>
    public static void SetOwner(string path, long? user, long? group) => Check(path, ChangeOwner(path, user is { } id ? (uint)id : uint.MaxValue, group is { } other ? (uint)other : uint.MaxValue));
    /// <summary>Follows symbolic links (they have no rights of their own): only for files and folders.</summary>
    public static void SetPermissions(string path, int mode) => Check(path, ChangeMode(path, (uint)mode & 0xFFF));
    public static void CreateHardLink(string existing, string path) => Check(path, Link(existing, path));
    public static void CreateSymbolicLink(string target, string path) => Check(path, SymbolicLink(target, path));
    /// <summary>Also of a symbolic link itself; takes the place of a file or link that is there.</summary>
    public static void Rename(string path, string newPath) => Check(path, RenameRaw(path, newPath));
    public static void CreatePipe(string path, int mode) => Check(path, MakePipe(path, (uint)mode & 0xFFF));

    /// <param name="mode">Type (block or character device) and rights.</param>
    /// <param name="device">Major number in the upper, minor number in the lower 32 bits.</param>
    public static void CreateDevice(string path, int mode, long device)
    {
        ulong major = (ulong)device >> 32, minor = (ulong)device & uint.MaxValue;
        Check(path, MakeNode(path, (uint)mode, (major & 0xFFFFF000) << 32 | (major & 0xFFF) << 8 | (minor & 0xFFFFFF00) << 12 | minor & 0xFF));
    }

    /// <summary>Sets the time of the last change, also of a symbolic link itself; the time of the last access stays.</summary>
    public static void SetModified(string path, long nanoseconds)
    {
        var (seconds, rest) = FileTimes.ToSeconds(nanoseconds);
        Check(path, SetTimes(CurrentFolder, path, [0, KeepTime, seconds, rest], DoNotFollow));
    }

    private static void Check(string path, int result)
    {
        if (result != 0) throw Failure(path, Marshal.GetLastPInvokeError());
    }

    /// <summary>The same types .NET uses; the error number is in <see cref="Exception.HResult"/>, as with .NET's own exceptions on Linux.</summary>
    private static Exception Failure(string path, int error) => error switch
    {
        NotFound or NotAFolder => new FileNotFoundException("nicht vorhanden", path) { HResult = error },
        AccessDenied or NotPermitted => new UnauthorizedAccessException("Zugriff verweigert") { HResult = error },
        NoSpace or QuotaExceeded => new IOException("kein Platz mehr", error),
        ReadOnlyFileSystem => new IOException("Das Dateisystem ist schreibgeschützt", error),
        _ => new IOException($"{Marshal.GetPInvokeErrorMessage(error)} (Fehler {error})", error)
    };

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFile([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseRaw(int descriptor);

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadLinkRaw([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer, nint size);

    [DllImport("libc", EntryPoint = "llistxattr", SetLastError = true)]
    private static extern nint ListAttributes([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[]? names, nint size);

    [DllImport("libc", EntryPoint = "lgetxattr", SetLastError = true)]
    private static extern nint ReadAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[]? value, nint size);

    [DllImport("libc", EntryPoint = "lsetxattr", SetLastError = true)]
    private static extern int WriteAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nint size, int flags);

    [DllImport("libc", EntryPoint = "lremovexattr", SetLastError = true)]
    private static extern int DeleteAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc", EntryPoint = "lchown", SetLastError = true)]
    private static extern int ChangeOwner([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint user, uint group);

    [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
    private static extern int ChangeMode([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "utimensat", SetLastError = true)]
    private static extern int SetTimes(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, long[] times, int flags);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc", EntryPoint = "symlink", SetLastError = true)]
    private static extern int SymbolicLink([MarshalAs(UnmanagedType.LPUTF8Str)] string target, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int RenameRaw([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakePipe([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "mknod", SetLastError = true)]
    private static extern int MakeNode([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode, ulong device);
}

/// <summary>Times as a manifest holds them: nanoseconds since 1970 (years 1678 to 2262; anything outside becomes the nearest end).</summary>
public static class FileTimes
{
    private const long PerSecond = 1_000_000_000;

    public static long FromSeconds(long seconds, long nanoseconds)
    {
        var value = (Int128)seconds * PerSecond + nanoseconds;
        return value > long.MaxValue ? long.MaxValue : value < long.MinValue ? long.MinValue : (long)value;
    }

    /// <summary>Whole seconds and the rest, which is never negative.</summary>
    public static (long Seconds, long Nanoseconds) ToSeconds(long nanoseconds)
    {
        var seconds = Math.DivRem(nanoseconds, PerSecond, out var rest);
        return rest < 0 ? (seconds - 1, rest + PerSecond) : (seconds, rest);
    }

    public static long From(DateTime utc)
    {
        var ticks = utc.Ticks - DateTime.UnixEpoch.Ticks;
        return FromSeconds(ticks / TimeSpan.TicksPerSecond, ticks % TimeSpan.TicksPerSecond * 100);
    }

    public static long From(DateTimeOffset time) => From(time.UtcDateTime);
    public static DateTime ToUtc(long nanoseconds) => DateTime.UnixEpoch.AddTicks(ToSeconds(nanoseconds).Seconds * TimeSpan.TicksPerSecond + ToSeconds(nanoseconds).Nanoseconds / 100);
}
