using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using MatBu.Data;
using MatBu.Services.TimeMachine;
using MatBu.Tests.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.TimeMachine;

/// <summary>Needs root, smbd and smbclient, as in the image of MatBu (tests/timemachine/run.sh starts such a container). Without MATBU_TEST_SAMBA these tests are skipped.</summary>
public sealed class SambaFactAttribute : FactAttribute
{
    public SambaFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MATBU_TEST_SAMBA"))) Skip = "MATBU_TEST_SAMBA is not set";
    }
}

/// <summary>The real Samba with the files of MatBu: who gets in, what each one sees, and what happens when something is changed while it runs.</summary>
public sealed partial class SambaServerTests : IAsyncLifetime
{
    private const long GB = 1_000_000_000;
    private const string Password = "Start12345";
    private readonly string _root = Directory.CreateTempSubdirectory("matbu-samba-").FullName;
    private readonly int _port = FreePort();
    private readonly ServiceProvider _services;
    private readonly SambaFiles _files;
    private readonly SambaServer _samba;
    private readonly TimeMachineHost _host;

    [GeneratedRegex(@"(\d+) blocks of size (\d+)\. (\d+) blocks available")] private static partial Regex SpaceLine();

    public SambaServerTests()
    {
        _services = MatBuHost.Create(Path.Combine(_root, "data"));
        _files = new SambaFiles(Path.Combine(_root, "run"), Path.Combine(_root, "state"));
        _samba = new SambaServer(_files, NullLogger<SambaServer>.Instance);
        _host = new TimeMachineHost(_services.GetRequiredService<PersistentStore>(), _samba, _files, _services.GetRequiredService<TimeMachineReports>(), NullLogger<TimeMachineHost>.Instance, Path.Combine(_root, "data")) { CheckInterval = TimeSpan.FromSeconds(1) };
        // Like the shared folders of many a NAS: nobody but root gets through.
        Directory.CreateDirectory(Disk);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Disk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string Disk => Path.Combine(_root, "Platte ä 1");
    private string FolderOf(string name) => Path.Combine(Disk, "MatBu", "time-machine", name);

    private TimeMachineShare Share(long id, string name, long limit, string password = Password) => new() { Id = id, Name = name, PasswordHash = SambaFiles.HashOf(password), Location = Disk, LimitBytes = limit };

    private Task<TimeMachineState> ApplyAsync(params TimeMachineShare[] shares) => _host.ApplyAsync(new TimeMachineSettings { ServerName = "MatBu Prüfung", Port = _port, Shares = shares }, CancellationToken.None);

    public Task InitializeAsync() => _host.StartAsync(CancellationToken.None);

    public async Task DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        // The processes of smbd end a moment after the server, and until then they may still make a file.
        for (var attempt = 1; Directory.Exists(_root); attempt++)
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) when (attempt < 30) { await Task.Delay(100); }
        }
    }

    [SambaFact]
    public async Task Everybody_sees_only_the_own_folder_and_the_own_space()
    {
        var state = await ApplyAsync(Share(1, "lisa", 5 * GB), Share(2, "tom", 2 * GB));
        Assert.True(state.IsRunning, state.Error);
        Assert.All(state.Shares, item => Assert.Equal("", item.Message));

        Assert.Equal(0, (await RunAsync("lisa", Password, "put /etc/hostname von-lisa")).ExitCode);
        var lisa = await RunAsync("LISA", Password, "ls");
        var tom = await RunAsync("tom", Password, "ls");

        Assert.Contains("von-lisa", lisa.Output);
        Assert.DoesNotContain("von-lisa", tom.Output);
        Assert.Equal((5 * GB / 1024, 2 * GB / 1024), (SpaceOf(lisa.Output).Total, SpaceOf(tom.Output).Total));
        Assert.Equal(2 * GB / 1024, SpaceOf(tom.Output).Free);
        Assert.True(File.Exists(Path.Combine(FolderOf("lisa"), "von-lisa")));
        // Neither by a link nor by a path is there a way out.
        File.CreateSymbolicLink(Path.Combine(FolderOf("tom"), "link"), FolderOf("lisa"));
        Assert.DoesNotContain("von-lisa", (await RunAsync("tom", Password, "ls link/*; ls ../lisa/*")).Output);
    }

    [SambaFact]
    public async Task Nobody_gets_in_without_a_valid_access()
    {
        await ApplyAsync(Share(1, "lisa", GB));

        Assert.Contains("LOGON_FAILURE", (await RunAsync("lisa", "falsch", "ls")).Output);
        Assert.NotEqual(0, (await RunAsync("tom", Password, "ls")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("tm-lisa", Password, "ls")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("root", "", "ls")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("", "", "ls")).ExitCode);
        Assert.Equal(0, (await RunAsync("lisa", Password, "ls")).ExitCode);
    }

    [SambaFact]
    public async Task What_is_written_takes_from_the_space_and_a_changed_limit_counts_at_once_in_an_open_connection()
    {
        await ApplyAsync(Share(1, "lisa", GB));
        await using var mac = new OpenConnection(_port, "lisa", Password);
        Assert.Equal((GB / 1024, GB / 1024), await mac.SpaceAsync());

        var file = Path.Combine(_root, "band");
        await using (var content = File.Create(file))
        {
            var block = new byte[1_000_000];
            Array.Fill(block, (byte)1);
            for (var written = 0; written < 200; written++) await content.WriteAsync(block);
        }
        await mac.DoAsync($"put \"{file}\" band");
        // It may be counted while the file is still arriving.
        var (_, free) = await mac.UntilAsync(space => space.Free * 1024 <= 801_000_000);
        Assert.InRange(free * 1024, 780_000_000, 801_000_000);

        await ApplyAsync(Share(1, "lisa", 3 * GB));
        var more = await mac.SpaceAsync();
        Assert.Equal(3 * GB / 1024, more.Total);
        Assert.InRange(more.Free * 1024, 2_780_000_000, 2_801_000_000);

        // Below what is taken already: nothing is free but the one block that Samba needs.
        await ApplyAsync(Share(1, "lisa", 100_000_000));
        Assert.Equal((100_000_000 / 1024, 1), await mac.SpaceAsync());

        await mac.DoAsync("rm band");
        await mac.UntilAsync(space => space.Free == 100_000_000 / 1024);
    }

    [SambaFact]
    public async Task An_access_that_is_added_changed_or_removed_leaves_the_others_alone()
    {
        await ApplyAsync(Share(1, "lisa", GB));
        await using var lisa = new OpenConnection(_port, "lisa", Password);
        await lisa.SpaceAsync();

        await ApplyAsync(Share(1, "lisa", GB), Share(2, "tom", 2 * GB));
        await using var tom = new OpenConnection(_port, "tom", Password);
        Assert.Equal(2 * GB / 1024, (await tom.SpaceAsync()).Total);
        Assert.Equal(2, (await _samba.GetSessionsAsync(CancellationToken.None)).Count(item => item.HasShare));

        await ApplyAsync(Share(1, "lisa", GB), Share(2, "tom", 2 * GB, password: "Neues12345"));
        Assert.True(await tom.IsCutOffAsync());
        Assert.Contains("LOGON_FAILURE", (await RunAsync("tom", Password, "ls")).Output);
        Assert.Equal(0, (await RunAsync("tom", "Neues12345", "ls")).ExitCode);

        await ApplyAsync(Share(1, "lisa", GB));
        Assert.NotEqual(0, (await RunAsync("tom", "Neues12345", "ls")).ExitCode);
        Assert.Equal(GB / 1024, (await lisa.SpaceAsync()).Total);
    }

    [SambaFact]
    public async Task It_comes_back_when_it_dies_moves_to_another_port_and_leaves_nothing_behind()
    {
        await ApplyAsync(Share(1, "lisa", GB));
        await using (var mac = new OpenConnection(_port, "lisa", Password))
        {
            await mac.SpaceAsync();
            foreach (var process in Process.GetProcessesByName("smbd")) process.Kill();
            await UntilAsync(async () => (await RunAsync("lisa", Password, "ls")).ExitCode == 0);
        }

        using var taken = new TcpListener(IPAddress.Any, 0);
        taken.Start();
        var other = ((IPEndPoint)taken.LocalEndpoint).Port;
        var state = await _host.ApplyAsync(new TimeMachineSettings { Port = other, Shares = [Share(1, "lisa", GB)] }, CancellationToken.None);
        Assert.Equal((false, $"Port {other} ist auf diesem Rechner schon belegt."), (state.IsRunning, state.Error));
        taken.Stop();
        await UntilAsync(() => Task.FromResult(_samba.IsRunning));

        await _host.ApplyAsync(new TimeMachineSettings(), CancellationToken.None);
        await UntilAsync(() => Task.FromResult(Process.GetProcessesByName("smbd").Length == 0));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < end; await Task.Delay(200))
            if (await condition()) return;
        Assert.Fail("It did not happen in time");
    }

    private static (long Total, long Free) SpaceOf(string output)
    {
        var match = SpaceLine().Matches(output).LastOrDefault() ?? throw new InvalidDataException(output);
        long Number(int group) => long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
        return (Number(1) * Number(2) / 1024, Number(3) * Number(2) / 1024);
    }

    // Without stdbuf, smbclient keeps its answers in a pipe to itself until it ends, and overlooks the second of two commands that arrive together.
    private static ProcessStartInfo Client(int port, string name, string password) =>
        new("stdbuf", ["-i0", "-oL", "smbclient", "//127.0.0.1/MatBu", "-p", port.ToString(CultureInfo.InvariantCulture), "-m", "SMB3", "-U", $"{name}%{password}"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };

    private async Task<(int ExitCode, string Output)> RunAsync(string name, string password, string command)
    {
        var start = Client(_port, name, password);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output + await errors);
    }

    /// <summary>A connection that stays open, as that of a Mac does during a backup.</summary>
    private sealed class OpenConnection : IAsyncDisposable
    {
        private readonly Process _process;

        public OpenConnection(int port, string name, string password)
        {
            _process = Process.Start(Client(port, name, password))!;
            _ = _process.StandardError.ReadToEndAsync();
        }

        /// <summary>Does something and waits for the line about the space that <c>ls</c> ends with.</summary>
        public async Task<(long Total, long Free)> SpaceAsync()
        {
            await _process.StandardInput.WriteLineAsync("ls");
            await _process.StandardInput.FlushAsync();
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (await _process.StandardOutput.ReadLineAsync(patience.Token) is { } line)
                if (SpaceLine().IsMatch(line)) return SpaceOf(line);
            throw new IOException("The connection has ended");
        }

        public async Task DoAsync(string command)
        {
            await _process.StandardInput.WriteLineAsync(command);
            await SpaceAsync();
        }

        public async Task<(long Total, long Free)> UntilAsync(Func<(long Total, long Free), bool> condition)
        {
            for (var end = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < end; await Task.Delay(300))
                if (await SpaceAsync() is var space && condition(space)) return space;
            throw new TimeoutException($"Still {await SpaceAsync()}");
        }

        public async Task<bool> IsCutOffAsync()
        {
            try
            {
                await SpaceAsync();
                return false;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { return true; }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) _process.Kill();
            await _process.WaitForExitAsync();
            _process.Dispose();
        }
    }
}
