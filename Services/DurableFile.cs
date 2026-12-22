using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>
/// Files that are complete or not there after a power failure. A rename alone does not give that: the new name can reach the disk before the content, and what
/// is found after the restart is an empty file. So the content goes to the disk first, then the name, then the folder that has the name.
/// </summary>
internal static class DurableFile
{
    /// <summary>For the tests, which cannot cut the power: every step ("flush", "rename", "folder") with its path, in its order.</summary>
    internal static Action<string, string>? Observer { get; set; }

    public static void Write(string path, string content) => Write(path, Encoding.UTF8.GetBytes(content));

    /// <param name="onlyOwner">Nobody but the user MatBu runs as may read it (Linux).</param>
    public static void Write(string path, byte[] content, bool onlyOwner = false)
    {
        CreateFolder(Path.GetDirectoryName(path)!);
        var partial = path + ".partial";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (onlyOwner && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var output = new FileStream(partial, options))
        {
            output.Write(content);
            Flush(output);
        }
        Rename(partial, path);
    }

    public static async Task WriteAsync(string path, Func<Stream, Task> write)
    {
        CreateFolder(Path.GetDirectoryName(path)!);
        var partial = path + ".partial";
        await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
        {
            await write(output);
            await output.FlushAsync();
            Flush(output);
        }
        Rename(partial, path);
    }

    /// <summary>Everything written to the file so far is on the disk when this returns.</summary>
    public static void Flush(FileStream file)
    {
        file.Flush(flushToDisk: true);
        Observer?.Invoke("flush", file.Name);
    }

    /// <summary>The same for a file that was written and closed elsewhere. Costs nothing when it is on the disk already.</summary>
    public static void Flush(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Flush(file);
    }

    /// <summary>Gives a file that is on the disk its name, for good.</summary>
    public static void Rename(string partial, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(partial, path, overwrite: true); break; }
            // On Windows somebody who reads the old file blocks this for a moment.
            catch (IOException) when (OperatingSystem.IsWindows() && attempt < 10) { Thread.Sleep(20); }
        }
        Observer?.Invoke("rename", path);
        FlushFolder(Path.GetDirectoryName(path)!);
    }

    /// <summary>The names in this folder (new, changed and deleted ones) are on the disk when this returns.</summary>
    public static void FlushFolder(string folder)
    {
        PosixFile.FlushFolder(folder);
        Observer?.Invoke("folder", folder);
    }

    /// <summary>Creates a folder so that it is still there after a power failure, with everything above it.</summary>
    public static void CreateFolder(string folder)
    {
        if (Directory.Exists(folder)) return;
        var parent = Path.GetDirectoryName(folder);
        if (!string.IsNullOrEmpty(parent)) CreateFolder(parent);
        Directory.CreateDirectory(folder);
        if (!string.IsNullOrEmpty(parent)) FlushFolder(parent);
    }

    /// <summary>Takes a file nobody can read out of the way without deleting it. Null when that is not possible (a folder that cannot be written to).</summary>
    public static string? SetAside(string path)
    {
        try
        {
            var aside = path + ".unreadable";
            for (var number = 2; File.Exists(aside); number++) aside = $"{path}.unreadable-{number}";
            File.Move(path, aside);
            FlushFolder(Path.GetDirectoryName(path)!);
            return aside;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
}
