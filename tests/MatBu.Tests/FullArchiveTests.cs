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

    /// <summary>What lies in the cache was read and packed for the job as it was then. A run that waits for its site gives everybody the time to change the job.</summary>
    [Theory]
    [InlineData(false, "Fehler", "Fehler")]
    [InlineData(false, "Queued", "Abgebrochen")]
    [InlineData(true, "Queued", "Abgebrochen")]
    public async Task A_job_that_was_changed_does_not_store_the_archive_it_made_before(bool isPackedAnotherWay, string state, string ended)
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Write("alt/a.bin", "eins"u8.ToArray());
        rig.Write("neu/b.bin", "zwei"u8.ToArray());
        rig.Task.SourceSelectionJson = SourceSelection.Serialize(["alt"]);
        var cached = await RunWithoutTargetAsync(rig);
        var before = rig.Store.ReadOverview().TransferJobs.Single().Id;
        rig.Store.UpdateJob(before, run => run.State = state);
        if (isPackedAnotherWay) rig.Task.Compression = BackupCompression.None;
        else rig.Task.SourceSelectionJson = SourceSelection.Serialize(["neu"]);

        var job = await rig.RunSuccessfullyAsync();

        Assert.Equal([isPackedAnotherWay ? "alt/a.bin" : "neu/b.bin"], (await rig.RestoreAsync(job)).Keys);
        Assert.Equal((ended, false), (rig.Store.FindJob(before)!.State, File.Exists(cached)));
    }

    /// <summary>A run that waited for its site goes on with an archive that may be older than the cache keeps files.</summary>
    [Fact]
    public async Task The_archive_a_run_goes_on_with_is_not_cleared_away()
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Write("a.bin", "eins"u8.ToArray());
        var archive = await RunWithoutTargetAsync(rig);
        var forgotten = Path.Combine(rig.DataPath, "transfer-cache", $"task-3-{Guid.NewGuid():N}.archive");
        await File.WriteAllTextAsync(forgotten, "x");
        foreach (var path in new[] { archive, forgotten }) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        rig.Store.UpdateJob(rig.Store.ReadOverview().TransferJobs.Single().Id, run => run.State = "Running");

        using var maintenance = new TransferCacheMaintenanceService(rig.Get<ArchiveService>(), rig.Store, Microsoft.Extensions.Logging.Abstractions.NullLogger<TransferCacheMaintenanceService>.Instance);
        await maintenance.StartAsync(default);
        await LoneSecondary.UntilAsync(() => !File.Exists(forgotten), "The cache was not cleared.");
        await maintenance.StopAsync(default);

        Assert.True(File.Exists(archive));
    }

    /// <summary>The runs before were cancelled or not continued. Only the Secondary reaches what lies at its target, and it hears of them with the next run.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_Secondary_removes_what_nobody_continues_before_it_takes_the_next_archive(long sourceInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Full, sourceInstance: sourceInstance);
        File.WriteAllText(Path.Combine(rig.Source, "a.txt"), "eins");
        Directory.CreateDirectory(rig.TargetFolder);
        var cache = rig.OnSecondary<ArchiveService>().CacheDirectory;
        // From the oldest: before the last finished one, cancelled, not continued, and one that is no run of this job.
        string[] transfers = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString("N"))];
        string[] states = ["Fehler", "Completed", "Abgebrochen", "Fehler"];
        rig.Store.Update(data =>
        {
            for (var index = 0; index < states.Length; index++)
                data.TransferJobs.Add(new TransferJob { Id = index + 1, TaskId = rig.Task.Id, TransferId = transfers[index], State = states[index], Method = BackupMethod.Full, Compression = index == 2 ? BackupCompression.Fast : BackupCompression.None });
        });
        // The job was changed since, so the last one is not continued.
        rig.Store.UpdateJob(4, run => run.SourceLocation = "/anderswo");
        string PartialOf(int index) => Path.Combine(rig.TargetFolder, $"task-{rig.Task.Id}-{transfers[index]}{(index == 2 ? ".tar.br" : ".tar")}.partial");
        for (var index = 0; index < transfers.Length; index++) File.WriteAllText(PartialOf(index), "halb");
        File.WriteAllText(Path.Combine(cache, $"stream-target-{transfers[3]}.partial"), "halb");

        await rig.RunSuccessfullyAsync();

        Assert.Equal([true, true, false, false, true], Enumerable.Range(0, transfers.Length).Select(index => File.Exists(PartialOf(index))));
        Assert.False(File.Exists(Path.Combine(cache, $"stream-target-{transfers[3]}.partial")));
    }

    [Fact]
    public async Task What_the_target_has_of_another_archive_costs_no_attempt()
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Task.Compression = BackupCompression.None;
        rig.Write("a.bin", RandomNumberGenerator.GetBytes(MiB));
        await RunWithoutTargetAsync(rig);
        // Of an archive that was made again since, or zeros where the content did not reach the disk.
        await rig.Target.WriteAsync($"task-3-{rig.Store.ReadOverview().TransferJobs.Single().Id}.tar.partial", new byte[MiB / 2]);

        var job = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
    }

    [Fact]
    public async Task What_the_target_of_a_secondary_has_of_another_archive_costs_no_attempt()
    {
        using var services = MatBuHost.Create(Path.Combine(_root, "data"));
        var (archive, target, content) = (Path.Combine(_root, "archive"), Directory.CreateDirectory(Path.Combine(_root, "target")).FullName, RandomNumberGenerator.GetBytes(MiB));
        await File.WriteAllBytesAsync(archive, content);
        var transferId = Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(Path.Combine(target, $"task-3-{transferId}.tar.partial"), new byte[MiB / 2]);

        var stored = await services.GetRequiredService<GatewayTransferService>().ApplyTargetArchiveAsync(archive, transferId,
            new GatewayTargetRequest(3, ObjectKind.LocalFolder, target, null, null, BackupCompression.None, Hash(content)), default);

        Assert.Equal(content, await File.ReadAllBytesAsync(stored));
        Assert.Single(Directory.GetFiles(target));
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
    public async Task Between_two_secondaries_the_archive_of_an_earlier_attempt_is_not_taken_for_the_new_one()
    {
        using var services = MatBuHost.Create(Path.Combine(_root, "data"));
        var store = services.GetRequiredService<PersistentStore>();
        var transfers = services.GetRequiredService<GatewayTransferService>();
        var task = new BackupTask { Id = 3, Name = "Prüfjob", SourceId = 1, TargetId = 2, Method = BackupMethod.Full, MaxRetryAttempts = 20 };
        store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true });
            data.Instances.Add(new MatBuInstance { Id = 3, Name = "Standort C", Role = InstanceRole.Secondary, Enabled = true });
            data.Objects.Add(new BackupObject { Id = 1, InstanceId = 2, Name = "Quelle", Kind = ObjectKind.LocalFolder, Location = "/quelle" });
            data.Objects.Add(new BackupObject { Id = 2, InstanceId = 3, Name = "Ziel", Kind = ObjectKind.LocalFolder, Location = "/ziel" });
            data.Tasks.Add(task);
        });
        using var stop = new CancellationTokenSource();
        var first = RunUntilQueuedAsync(1);
        var transferId = await first.Queued;
        await SendAsync(RandomNumberGenerator.GetBytes(MiB), transferId);
        var old = transfers.GetIncomingSourceStatus(transferId);
        Assert.True(old.Completed);
        store.Update(data =>
        {
            foreach (var command in data.SecondaryCommands) (command.State, command.Error) = ("Failed", "Standort C ist ausgefallen.");
        });
        await first.Run;
        Assert.Equal("Fehler", store.ReadOverview().TransferJobs.Single().State);

        var second = RunUntilQueuedAsync(2);
        Assert.Equal(transferId, await second.Queued);
        Assert.False(transfers.GetIncomingSourceStatus(transferId).Completed);

        // The source archived its folder again, and it has changed: what lies here is dropped, and only the new archive counts.
        var content = RandomNumberGenerator.GetBytes(MiB);
        var resume = await transfers.CheckResumeAsync(transferId, new GatewayResumeRequest(MiB, Hash(content)), default);
        Assert.Equal((false, 0L), (resume.Success, resume.Offset));
        await SendAsync(content, transferId);
        var status = transfers.GetIncomingSourceStatus(transferId);
        Assert.Equal((true, Hash(content)), (status.Completed, status.Sha256));
        // Both are equally long: only this tells the target that it has to begin anew.
        Assert.NotEqual(old.Origin, status.Origin);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Run);

        (Task<string> Queued, Task Run) RunUntilQueuedAsync(int attempt)
        {
            var run = services.GetRequiredService<BackupTaskExecutor>().ExecuteAsync(task, stop.Token);
            return (WaitForCommandsAsync(attempt), run);
        }

        async Task<string> WaitForCommandsAsync(int attempt)
        {
            for (var end = DateTime.UtcNow.AddSeconds(20); DateTime.UtcNow < end; await Task.Delay(20))
                if (store.Query(data => data.SecondaryCommands.Where(item => item.State == "Queued").ToList()) is { Count: 2 } queued) return queued[0].TransferId;
            throw new TimeoutException($"Attempt {attempt} did not ask the Secondaries.");
        }

        async Task SendAsync(byte[] content, string id)
        {
            var jobId = store.ReadOverview().TransferJobs.Single().Id;
            Assert.True((await transfers.ReceiveSourceChunkAsync(id, 0, false, jobId, -1, "", new MemoryStream(content), default)).Success);
            Assert.True((await transfers.ReceiveSourceChunkAsync(id, content.Length, true, jobId, content.Length, Hash(content), Stream.Null, default)).Success);
        }
    }

    /// <summary>The target Secondary does the older methods one after the other: as long as it asks for more of this archive, every other job there stands still.</summary>
    [Fact]
    public async Task The_target_does_not_wait_with_a_run_whose_source_is_out_of_contact()
    {
        using var rig = new SecondaryRig(BackupMethod.Full, sourceInstance: 3);
        rig.Store.Update(data => data.Instances.Add(new MatBuInstance { Id = 3, Name = "Standort C", Role = InstanceRole.Secondary, Enabled = true }));
        rig.OnPrimary<TransferSettingsStore>().Save(new TransferSettings { SecondaryIdleTimeoutSeconds = 5 });
        rig.OnPrimary<SecondaryCommandService>().AwayAfter = TimeSpan.FromSeconds(3);

        Assert.Equal("Queued", (await rig.RunAsync()).State);

        var target = rig.Store.Query(data => data.SecondaryCommands.Single(command => command.Kind == SecondaryCommandKind.ImportStreamingTarget)).Id;
        await LoneSecondary.UntilAsync(() => rig.Store.FindCommand(target)!.State == "Failed", "The target still asks for the archive.");
        Assert.Contains("Standort C", rig.Store.FindCommand(target)!.Error);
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
