using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public sealed class LineLoadTests
{
    private const int MiB = 1024 * 1024;

    /// <summary>Twenty requests that come at once, over something that takes a certain time per byte, whoever sends. Returns the most that were on their way.</summary>
    private static async Task<int> MeasureAsync(LineLoad load, long bytes, TimeSpan perRequest)
    {
        int running = 0, most = 0;
        var line = new SemaphoreSlim(1, 1);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => load.RunAsync(bytes, async () =>
        {
            var now = Interlocked.Increment(ref running);
            lock (line) most = Math.Max(most, now);
            await line.WaitAsync();
            await Task.Delay(perRequest);
            line.Release();
            Interlocked.Decrement(ref running);
            return true;
        }, CancellationToken.None)));
        return most;
    }

    /// <summary>Twenty requests of which none ends before the last one has begun.</summary>
    private static Task AllAtOnceAsync(LineLoad load, long bytes)
    {
        var begun = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Task.WhenAll(Enumerable.Range(0, 20).Select(_ => load.RunAsync(bytes, async () =>
        {
            if (Interlocked.Increment(ref begun) == 20) all.SetResult();
            await all.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return true;
        }, CancellationToken.None)));
    }

    [Fact]
    public Task Without_a_line_there_is_no_limit() => AllAtOnceAsync(new LineLoad(isRemote: false), 4 * MiB);

    [Fact]
    public async Task No_more_is_on_its_way_than_arrives_in_the_time_given()
    {
        // 4 MiB in 40 ms: two of them in 100 ms. A computer that is busy measures something else, but never as if there were no limit.
        Assert.InRange(await MeasureAsync(new LineLoad(isRemote: true, TimeSpan.FromMilliseconds(100)), 4 * MiB, TimeSpan.FromMilliseconds(40)), 1, 10);
        Assert.Equal(1, await MeasureAsync(new LineLoad(isRemote: true, TimeSpan.FromMilliseconds(1)), 4 * MiB, TimeSpan.FromMilliseconds(20)));
    }

    [Fact]
    public Task Small_requests_are_not_held_back() => AllAtOnceAsync(new LineLoad(isRemote: true), 200_000);

    [Fact]
    public async Task A_request_that_fails_makes_room_for_the_next()
    {
        var load = new LineLoad(isRemote: true, TimeSpan.Zero);
        for (var index = 0; index < 3; index++) await Assert.ThrowsAsync<IOException>(() => load.RunAsync<bool>(4 * MiB, () => throw new IOException("unterbrochen"), CancellationToken.None));
        Assert.True(await load.RunAsync(4 * MiB, () => Task.FromResult(true), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        using var stop = new CancellationTokenSource();
        var held = new TaskCompletionSource<bool>();
        var first = load.RunAsync(4 * MiB, () => held.Task, CancellationToken.None);
        var second = load.RunAsync(4 * MiB, () => Task.FromResult(true), stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        held.SetResult(true);
        Assert.True(await first);
        Assert.True(await load.RunAsync(4 * MiB, () => Task.FromResult(true), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
