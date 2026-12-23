using System.Runtime.InteropServices;

namespace MatBu.Services.Repository;

/// <summary>How much room there is where a folder lies.</summary>
public static class FolderSpace
{
    /// <summary>Null when nobody can say.</summary>
    public static StorageSpace? Of(string folder)
    {
        try
        {
            var existing = Path.GetFullPath(folder);
            while (!Directory.Exists(existing) && Path.GetDirectoryName(existing) is { } parent) existing = parent;
            // DriveInfo wants a letter, and a share need not have one.
            if (OperatingSystem.IsWindows()) return GetDiskFreeSpaceEx(Path.EndsInDirectorySeparator(existing) ? existing : existing + "\\", out var free, out var total, 0) ? new StorageSpace(free, total) : null;
            // The mount the folder really lies on: DriveInfo of the path itself, not of its root ("/" for everything on Linux).
            var drive = new DriveInfo(existing);
            return new StorageSpace(drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string folder, out long freeForCaller, out long total, nint free);
}
