using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MatBu.Services.TimeMachine;

/// <summary>A signed-in Mac: the process that serves it, its user and whether it has the share open.</summary>
public sealed record SambaSession(int ProcessId, string User, bool HasShare);

/// <summary>The program that speaks with the Macs; tests put another one in its place.</summary>
public interface ISambaServer
{
    bool IsRunning { get; }
    /// <summary>Returns when it takes connections; an <see cref="IOException"/> says why it does not.</summary>
    Task StartAsync(int port, CancellationToken cancellationToken);
    Task StopAsync();
    Task<IReadOnlyList<SambaSession>> GetSessionsAsync(CancellationToken cancellationToken);
    void Disconnect(int processId);
}

/// <summary>Samba as a child of MatBu, with the files of <see cref="SambaFiles"/>. It gets a process group of its own, so that ending it never touches MatBu.</summary>
public sealed class SambaServer(SambaFiles files, ILogger<SambaServer> logger) : ISambaServer
{
    internal const int Terminate = 15;
    private const int Kill = 9;
    private const int RememberedLines = 20;
    private static readonly TimeSpan StartPatience = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AnswerPatience = TimeSpan.FromSeconds(20);
    private readonly Queue<string> _lines = new();
    private Process? _process;

    public bool IsRunning => _process is { HasExited: false };

    public async Task StartAsync(int port, CancellationToken cancellationToken)
    {
        await StopAsync();
        var program = Find("smbd") ?? throw new IOException("Auf diesem Rechner fehlt Samba. Den Time-Machine-Server gibt es nur im Image von MatBu.");
        if (IsTaken(port)) throw new IOException($"Port {port} ist auf diesem Rechner schon belegt.");
        lock (_lines) _lines.Clear();
        // Without --no-process-group it begins a session of its own.
        var process = new Process { StartInfo = CreateStart(program, "--foreground", "--debug-stdout", "-s", files.ConfigurationPath) };
        process.OutputDataReceived += (_, line) => Remember(line.Data);
        process.ErrorDataReceived += (_, line) => Remember(line.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        for (var begin = Stopwatch.GetTimestamp(); ; await Task.Delay(100, cancellationToken))
        {
            if (process.HasExited) throw new IOException($"Samba hat sich beim Start beendet: {LastLine()}");
            if (await AnswersAsync(port, cancellationToken)) return;
            if (Stopwatch.GetElapsedTime(begin) < StartPatience) continue;
            await StopAsync();
            throw new IOException($"Samba nimmt auf Port {port} keine Verbindung an: {LastLine()}");
        }
    }

    public async Task StopAsync()
    {
        if (_process is not { } process) return;
        _process = null;
        var id = process.Id;
        if (!process.HasExited)
        {
            _ = SendSignal(id, Terminate);
            using var patience = new CancellationTokenSource(StopPatience);
            try { await process.WaitForExitAsync(patience.Token); }
            catch (OperationCanceledException) { logger.LogWarning("Samba does not end by itself and is killed"); }
        }
        // Whatever is left of its group, for example the process of a connection that hangs in the disk.
        _ = SendSignal(-id, Kill);
        process.Dispose();
    }

    public async Task<IReadOnlyList<SambaSession>> GetSessionsAsync(CancellationToken cancellationToken)
    {
        if (Find("smbstatus") is not { } program) return [];
        using var process = Process.Start(CreateStart(program, "-s", files.ConfigurationPath, "--json")) ?? throw new IOException("smbstatus konnte nicht gestartet werden.");
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(AnswerPatience);
        try
        {
            var errors = process.StandardError.ReadToEndAsync(patience.Token);
            var json = await process.StandardOutput.ReadToEndAsync(patience.Token);
            await process.WaitForExitAsync(patience.Token);
            await errors;
            return ParseSessions(json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new IOException("Samba antwortet nicht.");
        }
    }

    internal static IReadOnlyList<SambaSession> ParseSessions(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("sessions", out var sessions)) return [];
        var withShare = document.RootElement.TryGetProperty("tcons", out var shares)
            ? shares.EnumerateObject().Where(item => item.Value.GetProperty("service").GetString() == TimeMachineRules.ShareName).Select(item => item.Value.GetProperty("session_id").GetString()).ToHashSet()
            : [];
        return [.. sessions.EnumerateObject().Select(item => new SambaSession(
            int.Parse(item.Value.GetProperty("server_id").GetProperty("pid").GetString()!),
            item.Value.GetProperty("username").GetString() ?? "",
            withShare.Contains(item.Value.GetProperty("session_id").GetString())))];
    }

    public void Disconnect(int processId)
    {
        // Only a process of its own group: the number may belong to somebody else by now.
        if (_process is { HasExited: false } process && GetGroup(processId) == process.Id) _ = SendSignal(processId, Terminate);
    }

    private void Remember(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        logger.LogInformation("Samba: {Line}", line.Trim());
        lock (_lines)
        {
            _lines.Enqueue(line.Trim());
            if (_lines.Count > RememberedLines) _lines.Dequeue();
        }
    }

    private string LastLine()
    {
        lock (_lines) return _lines.LastOrDefault() ?? "ohne eine Meldung";
    }

    private static ProcessStartInfo CreateStart(string program, params string[] arguments) =>
        new(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };

    internal static string? Find(string program) => OperatingSystem.IsWindows() ? null
        : new[] { "/usr/sbin", "/usr/bin", "/usr/local/samba/sbin" }.Select(folder => Path.Combine(folder, program)).FirstOrDefault(File.Exists);

    private static bool IsTaken(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            return false;
        }
        catch (SocketException) { return true; }
    }

    private static async Task<bool> AnswersAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return true;
        }
        catch (SocketException) { return false; }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    internal static extern int SendSignal(int process, int signal);

    [DllImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int GetGroup(int process);
}
