using System.Security.Cryptography;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>
/// "Full" of a Docker volume on a Secondary that is larger than the backlog limit. Its archive is built outside the cache (the cache may lie in
/// that very volume), so nothing can be sent before it is complete, and the build must not wait for that.
/// </summary>
public sealed class LargeSecondarySourceTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_docker_volume_larger_than_the_backlog_limit_is_backed_up(long targetInstance)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < 5; i++) files[$"ordner/datei-{i}.bin"] = RandomNumberGenerator.GetBytes(8 * 1024 * 1024);
        await using var docker = await FakeDocker.StartAsync(files);
        using var rig = new SecondaryRig(BackupMethod.Full, new BackupObject { Kind = ObjectKind.DockerVolume, Location = "daten" }, targetInstance: targetInstance,
            settings: new TransferSettings { BacklogHighMiB = 16, BacklogLowMiB = 8 });

        var job = await rig.RunSuccessfullyAsync();

        var archive = await rig.OnPrimary<RestoreArchiveService>().EnsureArchiveAvailableAsync(job, CancellationToken.None);
        BackupRig.AssertSame(files, BackupRig.ReadArchive(archive));
    }
}
