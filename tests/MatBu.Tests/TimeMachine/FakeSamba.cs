using System.Collections.Concurrent;
using MatBu.Services.TimeMachine;

namespace MatBu.Tests.TimeMachine;

/// <summary>Stands in for Samba: remembers what was asked of it.</summary>
public sealed class FakeSamba : ISambaServer
{
    public bool IsRunning { get; private set; }
    public int Port { get; private set; }
    public int Starts { get; private set; }
    public string? StartError { get; set; }
    public ConcurrentDictionary<int, SambaSession> Sessions { get; } = new();

    public Task StartAsync(int port, CancellationToken cancellationToken)
    {
        if (StartError is { } error) throw new IOException(error);
        (IsRunning, Port, Starts) = (true, port, Starts + 1);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        IsRunning = false;
        Sessions.Clear();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SambaSession>> GetSessionsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SambaSession>>([.. Sessions.Values]);
    public void Disconnect(int processId) => Sessions.TryRemove(processId, out _);

    public void Connect(int processId, string name) => Sessions[processId] = new SambaSession(processId, SambaFiles.UserOf(name), true);
}
