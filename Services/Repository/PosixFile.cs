using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MatBu.Services.Repository;

/// <summary>What .NET does not offer for files on Linux: a flush of a folder and a read that does not come from the memory of this computer.</summary>
internal static class PosixFile
{
    private const int OpenReadOnly = 0;
    private const int AdviceDontNeed = 4;

    /// <summary>Makes a rename in this folder survive a power failure. Not every file system can do it (SMB mounts); the read-back is what counts there.</summary>
    public static void FlushFolder(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        var descriptor = Open(folder, OpenReadOnly);
        if (descriptor < 0) return;
        try { _ = Fsync(descriptor); }
        finally { _ = Close(descriptor); }
    }

    /// <summary>Forgets the pages of a file, so that the next read comes from the disk and really checks what was written.</summary>
    public static void DropFromCache(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { _ = Advise(handle.DangerousGetHandle().ToInt32(), 0, 0, AdviceDontNeed); }
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);

    [DllImport("libc", EntryPoint = "posix_fadvise", SetLastError = true)]
    private static extern int Advise(int descriptor, long offset, long length, int advice);
}
