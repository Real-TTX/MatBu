using System.Security.Cryptography;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests;

/// <summary>Archives of the method Full: what a power failure left is noticed, and "Completed" means that the archive is on the disk.</summary>
public sealed class FullArchiveTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-full-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)]
    [InlineData(3 * MiB)]
    [InlineData(null)]
    public async Task An_archive_in_the_cache_is_used_again_only_when_it_is_complete(int? length)
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Write("a.bin", RandomNumberGenerator.GetBytes(5 * MiB));
        var cached = await RunWithoutTargetAsync(rig);
        // null: as long as before, but with zeros where the content did not reach the disk.
        if (length is { } left) await using (var file = new FileStream(cached, FileMode.Open)) file.SetLength(left);
        else await using (var file = new FileStream(cached, FileMode.Open)) { file.Position = 4 * MiB; file.Write(new byte[MiB / 2]); }

        var job = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
        Assert.Contains(rig.Store.Read().JobSteps, step => step.TransferJobId == job.Id && step.Message.Contains("ist unvollständig"));
    }

    [Fact]
    public async Task A_complete_archive_in_the_cache_is_not_made_again()
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Write("a.bin", "eins"u8.ToArray());
        await RunWithoutTargetAsync(rig);
        var saved = rig.SourceContent();
        rig.Write("a.bin", "zwei"u8.ToArray());

        var job = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(saved, await rig.RestoreAsync(job));
        Assert.Contains(rig.Store.Read().JobSteps, step => step.TransferJobId == job.Id && step.State == "Resumed");
    }

    /// <summary>A run that ends with the archive in the cache and nothing at the target.</summary>
    private static async Task<string> RunWithoutTargetAsync(BackupRig rig)
    {
        await File.WriteAllTextAsync(rig.Target.Location, "a file where the folder belongs");
        Assert.Equal("Fehler", (await rig.RunAsync()).State);
        File.Delete(rig.Target.Location);
        return Assert.Single(Directory.GetFiles(Path.Combine(rig.DataPath, "transfer-cache"), "task-3-*.archive"));
    }

    [Fact]
    public async Task The_archive_is_on_the_disk_before_the_job_is_completed()
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Write("a.bin", RandomNumberGenerator.GetBytes(MiB));
        var states = new List<string>();
        using var disk = new DiskLog((step, path) =>
        {
            if (step == "folder" && path == rig.Target.Location) states.Add(rig.Store.ReadOverview().TransferJobs.Single().State);
        });

        var job = await rig.RunSuccessfullyAsync();

        disk.AssertDurable(job.ResolvedDestination);
        Assert.Equal(["Running"], states.Distinct());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_archive_from_a_secondary_is_on_the_disk_before_the_job_is_completed(int targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Full, targetInstance: targetInstance);
        rig.Task.Compression = BackupCompression.None;
        await File.WriteAllBytesAsync(Path.Combine(rig.Source, "a.bin"), RandomNumberGenerator.GetBytes(6 * MiB));
        var states = new List<string>();
        using var disk = new DiskLog((step, path) =>
        {
            if (step == "folder" && path == rig.TargetFolder) states.Add(rig.Store.ReadOverview().TransferJobs.Single().State);
        });

        var job = await rig.RunSuccessfullyAsync();

        disk.AssertDurable(job.ResolvedDestination);
        Assert.NotEmpty(states);
        Assert.DoesNotContain("Completed", states);
        BackupRig.AssertSame(BackupRig.ReadFolder(rig.Source), BackupRig.ReadArchive(job.ResolvedDestination));
    }

    [Fact]
    public async Task Without_the_sparse_cache_a_secondary_uses_its_archive_again_only_when_it_is_complete()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "a.bin"), RandomNumberGenerator.GetBytes(2 * MiB));
        using var services = MatBuHost.Create(Path.Combine(_root, "data"), settings: new TransferSettings { SparseCacheEnabled = false });
        var transfers = services.GetRequiredService<GatewayTransferService>();
        var request = new GatewaySourceRequest(Guid.NewGuid().ToString("N"), ObjectKind.LocalFolder, source, null, null);
        var archive = await transfers.PrepareSourceArchiveAsync(request, default);
        var metrics = transfers.GetSourceMetrics(request.TransferId);
        Assert.Equal(await ArchiveIntegrity.ComputeSha256Async(archive, default), metrics.Sha256);
        var made = File.GetLastWriteTimeUtc(archive);

        await transfers.PrepareSourceArchiveAsync(request, default);
        Assert.Equal(made, File.GetLastWriteTimeUtc(archive));

        // Its name survived a power failure, its content did not.
        await using (var file = new FileStream(archive, FileMode.Open)) file.SetLength(MiB);
        await transfers.PrepareSourceArchiveAsync(request, default);
        Assert.Equal(metrics.Sha256, await ArchiveIntegrity.ComputeSha256Async(archive, default));

        // The archive survived, but not what is known about it.
        var known = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(archive)!, "*.metrics.json"));
        await File.WriteAllBytesAsync(known, []);
        await transfers.PrepareSourceArchiveAsync(request, default);
        Assert.Equal(metrics.Sha256, transfers.GetSourceMetrics(request.TransferId).Sha256);
    }

    [Fact]
    public async Task An_archive_that_did_not_survive_a_power_failure_is_sent_again()
    {
        using var services = MatBuHost.Create(Path.Combine(_root, "data"));
        var transfers = services.GetRequiredService<GatewayTransferService>();
        var transferId = Guid.NewGuid().ToString("N");
        services.GetRequiredService<PersistentStore>().Update(data => data.TransferJobs.Add(new TransferJob { Id = 7, TaskId = 3, TransferId = transferId, State = "Running", Method = BackupMethod.Full }));
        var content = RandomNumberGenerator.GetBytes(MiB);
        await transfers.ReceiveSourceChunkAsync(transferId, 0, false, 7, -1, "", new MemoryStream(content), default);
        await transfers.ReceiveSourceChunkAsync(transferId, MiB, true, 7, MiB, Hash(content), Stream.Null, default);
        await File.WriteAllBytesAsync(transfers.SourceArchivePath(transferId), new byte[MiB]);

        var answer = await transfers.ReceiveSourceChunkAsync(transferId, MiB, true, 7, MiB, Hash(content), Stream.Null, default);

        Assert.Equal((false, 0L), (answer.Success, answer.Offset));
        Assert.False(File.Exists(transfers.SourceArchivePath(transferId)));
    }

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
