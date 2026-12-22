using System.Collections.Concurrent;
using MatBu.Services;

namespace MatBu.Tests.Engine;

/// <summary>
/// What reaches the disk, in its order: a test cannot cut the power, but it can see that a file was on the disk before it got its name, and the name before MatBu
/// went on.
/// </summary>
internal sealed class DiskLog : IDisposable
{
    private readonly ConcurrentQueue<(string Step, string Path)> _steps = new();

    public DiskLog() => DurableFile.Observer = (step, path) => _steps.Enqueue((step, path));

    public IReadOnlyList<(string Step, string Path)> Steps => [.. _steps];

    /// <summary>The content was flushed (under any name that begins like the last one), then the file got its name, then the folder was flushed.</summary>
    public void AssertDurable(string path)
    {
        var steps = Steps;
        var renamed = steps.ToList().FindLastIndex(item => item.Step == "rename" && item.Path == path);
        Assert.True(renamed > 0, $"{path} was not published: {string.Join(", ", steps)}");
        Assert.Contains(steps.Take(renamed), item => item.Step == "flush" && item.Path.StartsWith(path, StringComparison.Ordinal));
        Assert.Contains(steps.Skip(renamed), item => item.Step == "folder" && item.Path == Path.GetDirectoryName(path));
    }

    public void Dispose() => DurableFile.Observer = null;
}
