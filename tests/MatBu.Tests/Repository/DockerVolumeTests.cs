using System.Diagnostics;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>Volumes of a real Docker engine: only on Linux, where one is running (in the CI).</summary>
public sealed class DockerVolumeTests : IAsyncLifetime
{
    private static readonly bool HasDocker = OperatingSystem.IsLinux() && File.Exists("/var/run/docker.sock");
    private readonly string _volume = "matbu-test-" + Guid.NewGuid().ToString("N")[..12];
    private readonly List<string> _containers = [];

    public Task InitializeAsync() => HasDocker ? DockerAsync("volume", "create", _volume) : Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (!HasDocker) return;
        foreach (var container in _containers) await DockerAsync("rm", "-f", container);
        await DockerAsync("volume", "rm", "-f", _volume);
    }

    private static async Task<string> DockerAsync(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEndAsync();
        var output = (await process.StandardOutput.ReadToEndAsync()).Trim();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException(await error);
    }

    /// <summary>With the volume at /v.</summary>
    private Task<string> ShellAsync(string script) => DockerAsync("run", "--rm", "-v", _volume + ":/v", "busybox", "sh", "-c", script);

    private DockerVolumeSource Source(params string[] selection) => new(new DockerVolumes(NullLogger<DockerVolumes>.Instance), _volume, selection, new SnapshotSourceInfo { Kind = nameof(ObjectKind.DockerVolume), Location = _volume });

    [Fact]
    public async Task FilesThatComeAndGoDoNotMakeTheirFolderUnreadable()
    {
        if (!HasDocker) return;
        await ShellAsync("mkdir -p /v/busy/deep && for i in $(seq 1000); do : >/v/busy/stays-$i; done");
        // Without a break, as the temporary files of an application do it at worst.
        _containers.Add(await DockerAsync("run", "-d", "-v", _volume + ":/v", "busybox", "sh", "-c", "for k in 1 2 3 4; do (while :; do for i in $(seq 100); do : >/v/busy/goes-$k-$i; done; rm /v/busy/goes-$k-*; done) & done; wait"));
        for (var run = 0; run < 5; run++)
        {
            await using var source = Source();
            var items = new List<SourceEntry>();
            await foreach (var item in source.ScanAsync(CancellationToken.None)) items.Add(item);
            Assert.DoesNotContain(items, item => item.Error is not null);
            Assert.Equal(1000, items.Count(item => item.Entry.Name.StartsWith("stays-")));
            Assert.Contains(items, item => item.Entry.Path == "busy/deep");
        }
    }

    [Fact]
    public async Task AVolumeComesBackAlsoWithALinkThatLeadsOutOfIt()
    {
        if (!HasDocker) return;
        await ShellAsync("""
            cd /v && mkdir -p app/leer && echo hallo >'app/über uns.txt' && printf x >'zwei
            zeilen' && ln 'app/über uns.txt' zweiter && ln -s app current && ln -s /etc/hosts absolute && ln -s ../../config out && mkfifo app/pipe && chmod 750 app && chown 7:8 zweiter && touch -d '2024-05-17 09:30:11' app/leer app
            """);
        await using var fixture = await BackupFixture.CreateAsync();
        await using var source = Source();
        var saved = await fixture.BackupAsync(source);
        Assert.Empty(saved.Warnings);

        await using var session = await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = saved.Snapshot.Id }, CancellationToken.None);
        var order = new RestoreOrder { SnapshotId = saved.Snapshot.Id, Target = new GatewayTargetRequest(1, ObjectKind.DockerVolume, _volume, null, null), FolderName = "zurück" };
        var report = await VersionRestorerTests.Runner(fixture).RunAsync(order, session, null, CancellationToken.None);
        // What the engine of this computer does with it depends on its version; everything else is there in any case.
        Assert.All(report.Errors, error => Assert.Equal("out", VersionRestorerTests.PathOf(error)));

        await using var restored = Source("zurück");
        var again = await fixture.BackupAsync(restored, group: "task/again");
        static string Describe(ManifestEntry entry) => $"{entry.Path} {entry.Type} {entry.Size} {entry.Mode:x} {entry.UserId} {entry.GroupId} {entry.Link} {entry.Modified / 1_000_000_000} {string.Concat(entry.Content.Select(chunk => chunk.Id))}";
        Assert.Equal(
            (await fixture.EntriesAsync(saved.Snapshot.Id)).Where(entry => report.ErrorCount == 0 || entry.Name != "out").Select(Describe),
            (await fixture.EntriesAsync(again.Snapshot.Id)).Where(entry => entry.Path != "zurück").Select(entry => Describe(entry with { Folder = entry.Folder == "zurück" ? "" : entry.Folder["zurück/".Length..], Link = entry.Type == EntryType.HardLink ? entry.Link!["zurück/".Length..] : entry.Link })));
    }
}
