using MatBu.Services;
using MatBu.Tests.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests;

/// <summary>vzdump through the API of Proxmox VE: what counts as a backup, what happens when the API is away for a while, and what is left behind.</summary>
public sealed class ProxmoxServiceTests : IAsyncLifetime
{
    private readonly RecordingLogger _log = new();
    private readonly ProxmoxService _service;
    private FakeProxmox _pve = null!;

    public ProxmoxServiceTests() => _service = new ProxmoxService(_log) { TaskPollInterval = TimeSpan.FromMilliseconds(20) };

    public async Task InitializeAsync() => _pve = await FakeProxmox.StartAsync();
    public async Task DisposeAsync() => await _pve.DisposeAsync();

    [Fact]
    public async Task A_dump_that_ended_with_warnings_is_a_backup_and_the_warnings_are_logged()
    {
        _pve.Exits[101] = "WARNINGS: 2";

        var file = Assert.Single(await DumpAsync("qemu/101"));

        Assert.Equal("VMA 101", await File.ReadAllTextAsync(file));
        Assert.Contains(_log.Entries, entry => entry.Level == LogLevel.Warning && entry.Text.Contains('2') && entry.Text.Contains("qemu/101"));
    }

    [Theory]
    [InlineData("job errors")]
    [InlineData("WARNINGS")]
    public async Task Any_other_end_of_the_task_is_an_error(string exit)
    {
        _pve.Exits[101] = exit;

        var error = await Assert.ThrowsAsync<IOException>(() => DumpAsync("qemu/101"));

        Assert.Contains(exit, error.Message);
    }

    [Fact]
    public async Task The_dump_is_the_archive_and_not_the_log_or_the_notes_next_to_it()
    {
        var files = await DumpAsync("qemu/101", "lxc/102");

        Assert.Equal([".vma", ".tar"], files.Select(Path.GetExtension));
        Assert.Equal("VMA 102", await File.ReadAllTextAsync(files[1]));
    }

    [Fact]
    public async Task An_api_that_is_away_for_a_while_does_not_end_the_backup()
    {
        _pve.StatusFailures.Enqueue(context => { context.Response.StatusCode = StatusCodes.Status502BadGateway; return Task.CompletedTask; });
        _pve.StatusFailures.Enqueue(context => { context.Abort(); return Task.CompletedTask; });
        _pve.StatusFailures.Enqueue(context => context.Response.WriteAsync("<html>proxy</html>"));

        Assert.Single(await DumpAsync("qemu/101"));
        Assert.Empty(_pve.Stopped);
    }

    [Fact]
    public async Task An_api_that_stays_away_ends_the_backup_in_the_end()
    {
        _service.StatusPatience = TimeSpan.FromMilliseconds(200);
        for (var i = 0; i < 1000; i++) _pve.StatusFailures.Enqueue(context => { context.Response.StatusCode = StatusCodes.Status502BadGateway; return Task.CompletedTask; });

        var error = await Assert.ThrowsAsync<IOException>(() => DumpAsync("qemu/101"));

        Assert.Contains("nicht abrufbar", error.Message);
        Assert.Contains("502", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_run_stops_the_task_in_proxmox(bool native)
    {
        _pve.Exits[102] = null;
        using var cancellation = new CancellationTokenSource();
        string[] guests = ["qemu/101", "lxc/102", "qemu/103"];
        var run = native
            ? _service.CreateNativePbsBackupsAsync(_pve.Location, FakeProxmox.Token.Username, FakeProxmox.Token.Password, guests, "pbs", null, cancellation.Token)
            : (Task)_service.CreateBackupFilesAsync(_pve.Location, FakeProxmox.Token.Username, FakeProxmox.Token.Password, guests, cancellation.Token);
        while (_pve.Started.Count < 2 && !run.IsCompleted) await Task.Delay(20);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal([102], _pve.Stopped);
        Assert.Equal([101, 102], _pve.Started);
        Assert.DoesNotContain(_pve.Files, name => name.EndsWith(".vma", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_dumps_already_made_go_when_a_later_guest_fails()
    {
        _pve.Exits[103] = "job errors";

        await Assert.ThrowsAsync<IOException>(() => DumpAsync("qemu/101", "lxc/102", "qemu/103"));

        Assert.All(_pve.Files, name => Assert.Matches(@"\.(log|notes)$", name));
    }

    private Task<IReadOnlyList<string>> DumpAsync(params string[] guests) =>
        _service.CreateBackupFilesAsync(_pve.Location, FakeProxmox.Token.Username, FakeProxmox.Token.Password, guests, CancellationToken.None);

    private sealed class RecordingLogger : ILogger<ProxmoxService>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
