using System.Diagnostics;
using System.Globalization;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;

namespace MatBu.Tests.TimeMachine;

/// <summary>The announcer with the real Avahi; it needs the same container as <see cref="SambaServerTests"/>.</summary>
public sealed class TimeMachineAnnouncerTests : IDisposable
{
    private const string RuntimeFolder = "/run/avahi-daemon";
    private readonly string _root = Directory.CreateTempSubdirectory("matbu-announce").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>While it runs it calls itself "avahi-daemon: running [name]".</summary>
    private static Process[] Daemons => [.. Process.GetProcesses().Where(item =>
    {
        try { return item.ProcessName.StartsWith("avahi-daemon", StringComparison.Ordinal); }
        catch (InvalidOperationException) { return false; }
    })];

    /// <summary>Avahi writes its number down once it has begun, and only the one that runs counts.</summary>
    private static bool IsAnnounced => File.Exists(RuntimeFolder + "/pid") && File.ReadAllText(RuntimeFolder + "/pid").Trim() is var id && Daemons.Any(item => item.Id.ToString(CultureInfo.InvariantCulture) == id);

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var end = DateTime.UtcNow.AddSeconds(30); !condition() && DateTime.UtcNow < end;) await Task.Delay(100);
        Assert.True(condition());
    }

    [SambaFact]
    public async Task The_server_is_announced_in_a_new_container_again_after_a_hard_end_and_only_while_it_runs()
    {
        if (Directory.Exists(RuntimeFolder)) Directory.Delete(RuntimeFolder, recursive: true);
        var announcement = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "time-machine")).FullName, TimeMachineHost.AnnouncementFile);
        File.WriteAllBytes(announcement, RepositoryJson.ToBytes(new TimeMachineAnnouncement { Name = "MatBu Test", Port = 1445 }));
        using var stop = new CancellationTokenSource();
        var output = new StringWriter();
        var running = TimeMachineAnnouncer.RunAsync(_root, output, stop.Token);
        await UntilAsync(() => IsAnnounced);

        // Cut off: the file stays, and its number belongs to something else that runs.
        File.WriteAllText(RuntimeFolder + "/pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        foreach (var daemon in Daemons) daemon.Kill();
        await UntilAsync(() => IsAnnounced);

        File.Delete(announcement);
        await UntilAsync(() => Daemons.Length == 0);
        await stop.CancelAsync();
        Assert.Equal(0, await running);
        Assert.Equal(["Der Time-Machine-Server wird im Netz bekannt gemacht.", "Der Time-Machine-Server wird nicht mehr bekannt gemacht."], output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
