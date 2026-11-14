using MatBu.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests;

public sealed class JobExecutorLockTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "matbu-executor-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task OnlyOneProcessRunsTheJobsOfADataFolder()
    {
        using var first = await JobExecutorLock.AcquireAsync(_data, NullLogger.Instance, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => JobExecutorLock.AcquireAsync(_data, NullLogger.Instance, timeout.Token));
    }

    [Fact]
    public async Task TheWaitingProcessTakesOverWhenTheExecutorStops()
    {
        var first = await JobExecutorLock.AcquireAsync(_data, NullLogger.Instance, CancellationToken.None);
        var second = JobExecutorLock.AcquireAsync(_data, NullLogger.Instance, CancellationToken.None);
        Assert.False(second.IsCompleted);

        first.Dispose();

        using var taken = await second.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(taken);
    }

    public void Dispose()
    {
        try { Directory.Delete(_data, recursive: true); }
        catch (IOException) { }
    }
}
