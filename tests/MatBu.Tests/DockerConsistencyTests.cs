using System.Collections.Concurrent;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests;

/// <summary>Containers that stand still for a backup: whatever goes wrong, MatBu lets go what it stopped, and nothing else.</summary>
public sealed class DockerConsistencyTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("matbu-docker-").FullName;
    private readonly ConcurrentQueue<string> _requests = new();
    private FakeDocker _docker = null!;
    private string LeasePath => Path.Combine(_root, "consistency-leases.protected");

    public async Task InitializeAsync()
    {
        _docker = await FakeDocker.StartAsync([]);
        _docker.Containers["db"] = _docker.Containers["web"] = "running";
        _docker.Request = Answer;
    }

    private bool Answer(string request) { _requests.Enqueue(request); return true; }

    private static BackupConsistencySettings Pause(string names) => new(BackupConsistencyMode.DockerPause, names, "", "", 30);

    /// <summary>A process of its own; the one before is gone.</summary>
    private DockerConsistencyService Start()
    {
        var service = MatBuHost.Create(_root).GetRequiredService<DockerConsistencyService>();
        service.RepeatAfter = TimeSpan.FromMilliseconds(50);
        return service;
    }

    private static async Task WaitUntilAsync(Func<bool> isTrue)
    {
        for (var end = DateTime.UtcNow.AddSeconds(20); !isTrue() && DateTime.UtcNow < end;) await Task.Delay(20);
        Assert.True(isTrue());
    }

    [Fact]
    public async Task The_lease_is_on_the_disk_before_the_first_container_stands_still()
    {
        var service = Start();
        using var disk = new DiskLog();
        _docker.Request = request =>
        {
            if (request.StartsWith("pause", StringComparison.Ordinal)) disk.AssertDurable(LeasePath);
            return Answer(request);
        };

        var lease = await service.BeginAsync(Pause("db, web"), default);

        Assert.All(_docker.Containers.Values, state => Assert.Equal("paused", state));
        await service.EndAsync(Pause("db, web"), lease, default);
        Assert.All(_docker.Containers.Values, state => Assert.Equal("running", state));
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task After_a_crash_the_next_process_lets_go_what_MatBu_paused_and_nothing_else()
    {
        _docker.Containers["user"] = "paused";
        _docker.Containers["gone"] = "running";
        await Start().BeginAsync(Pause("db, web, user, gone"), default);
        _docker.Containers.TryRemove("gone", out _);
        _docker.Containers["web"] = "running";
        _requests.Clear();

        await Start().RecoverPendingAsync(default);

        Assert.Equal(["unpause db"], _requests);
        Assert.Equal("running", _docker.Containers["db"]);
        Assert.Equal("paused", _docker.Containers["user"]);
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task A_full_disk_pauses_nothing()
    {
        // Where the file is written first.
        Directory.CreateDirectory(LeasePath + ".partial");

        await Assert.ThrowsAnyAsync<Exception>(() => Start().BeginAsync(Pause("db"), default));

        Assert.Empty(_requests);
        Assert.Equal("running", _docker.Containers["db"]);
    }

    [Fact]
    public async Task A_container_that_cannot_be_released_is_tried_again_without_a_restart()
    {
        var service = Start();
        var lease = await service.BeginAsync(Pause("db"), default);
        var refusals = 3;
        _docker.Request = request => Answer(request) && (request != "unpause db" || Interlocked.Decrement(ref refusals) < 0);

        await Assert.ThrowsAnyAsync<Exception>(() => service.EndAsync(Pause("db"), lease, default));

        await WaitUntilAsync(() => _docker.Containers["db"] == "running" && !File.Exists(LeasePath));
        Assert.Equal(4, _requests.Count(request => request == "unpause db"));
    }

    [Fact]
    public async Task When_the_second_container_cannot_be_paused_the_first_one_goes_on()
    {
        var service = Start();
        _docker.Request = request => Answer(request) && request != "pause web";

        await Assert.ThrowsAnyAsync<Exception>(() => service.BeginAsync(Pause("db, web"), default));

        Assert.Equal("running", _docker.Containers["db"]);
        await WaitUntilAsync(() => !File.Exists(LeasePath));
    }

    [Fact]
    public async Task A_recovery_leaves_the_backups_of_its_own_process_alone()
    {
        var service = Start();
        var lease = await service.BeginAsync(Pause("db"), default);

        await service.RecoverPendingAsync(default);

        Assert.Equal("paused", _docker.Containers["db"]);
        await service.EndAsync(Pause("db"), lease, default);
        Assert.Equal("running", _docker.Containers["db"]);
    }

    [Theory]
    [InlineData("paused")] // The engine refused to let it go.
    [InlineData("running")] // It goes on, but the lease waits for its second look.
    public async Task What_an_earlier_backup_left_does_not_let_a_container_go_during_the_next_one(string left)
    {
        await Start().BeginAsync(Pause("db, web"), default);
        _docker.Containers["db"] = left;
        var service = Start();
        var lease = await service.BeginAsync(Pause("db"), default);

        await service.RecoverPendingAsync(default);

        Assert.Equal("paused", _docker.Containers["db"]);
        Assert.Equal("running", _docker.Containers["web"]);
        await service.EndAsync(Pause("db"), lease, default);
        await WaitUntilAsync(() => _docker.Containers["db"] == "running" && !File.Exists(LeasePath));
    }

    [Fact]
    public async Task A_command_an_earlier_backup_left_does_not_run_during_the_next_one()
    {
        var settings = new BackupConsistencySettings(BackupConsistencyMode.DockerExec, "db", "freeze", "thaw", 30);
        await Start().BeginAsync(settings, default);
        var service = Start();
        var lease = await service.BeginAsync(settings, default);
        _requests.Clear();

        await service.RecoverPendingAsync(default);

        Assert.Empty(_requests);
        await service.EndAsync(settings, lease, default);
        await WaitUntilAsync(() => !File.Exists(LeasePath));
        Assert.Equal(["exec db", "exec db"], _requests);
    }

    [Fact]
    public async Task A_backup_that_begins_while_a_container_is_let_go_pauses_it_again()
    {
        await Start().BeginAsync(Pause("db"), default);
        var service = Start();
        Task<DockerConsistencyLease>? begin = null;
        _docker.Request = request =>
        {
            if (request != "unpause db" || begin is not null) return Answer(request);
            begin = service.BeginAsync(Pause("db"), default);
            // Time enough for a backup that does not wait to see a container that still stands.
            begin.Wait(TimeSpan.FromMilliseconds(500));
            return Answer(request);
        };

        await service.RecoverPendingAsync(default);

        var lease = await begin!;
        Assert.Equal("paused", _docker.Containers["db"]);
        await service.EndAsync(Pause("db"), lease, default);
        Assert.Equal("running", _docker.Containers["db"]);
    }

    [Fact]
    public async Task The_command_after_a_backup_runs_also_when_the_process_ended_during_the_one_before()
    {
        var settings = new BackupConsistencySettings(BackupConsistencyMode.DockerExec, "db", "freeze", "thaw", 30);
        var crashed = Start();
        _docker.Request = request =>
        {
            Assert.True(File.Exists(LeasePath));
            return Answer(request);
        };
        await crashed.BeginAsync(settings, default);

        await Start().RecoverPendingAsync(default);

        Assert.Equal(["exec db", "exec db"], _requests);
        Assert.False(File.Exists(LeasePath));
    }

    public async Task DisposeAsync()
    {
        await _docker.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
