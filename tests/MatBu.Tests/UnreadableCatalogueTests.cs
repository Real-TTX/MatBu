using System.Security.Cryptography;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>Catalogues of the methods with a "current" folder that a power failure left empty: their copy at the target takes their place.</summary>
public sealed class UnreadableCatalogueTests
{
    private const int MiB = 1024 * 1024;

    public static TheoryData<BackupMethod, ObjectKind> Cases()
    {
        var cases = new TheoryData<BackupMethod, ObjectKind>();
        foreach (var method in new[] { BackupMethod.ForwardIncremental, BackupMethod.Differential, BackupMethod.ReverseIncremental })
            foreach (var target in new[] { ObjectKind.LocalFolder, ObjectKind.Smb })
                cases.Add(method, target);
        return cases;
    }

    /// <summary>As a power failure leaves it: the content never reached the disk, the time of the last write did.</summary>
    private static void Empty(string path)
    {
        var written = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path, []);
        File.SetLastWriteTimeUtc(path, written);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Empty_catalogues_come_back_from_the_target(BackupMethod method, ObjectKind target)
    {
        using var rig = new BackupRig(method, target);
        var versions = new List<(TransferJob Job, SortedDictionary<string, byte[]> Content)>();
        var large = RandomNumberGenerator.GetBytes(9 * MiB);
        for (var version = 1; version <= 2; version++) await SaveAsync(version);
        foreach (var catalogue in Directory.GetFiles(rig.CatalogPath, "*.json", SearchOption.AllDirectories)) Empty(catalogue);

        await SaveAsync(3);

        // It knew what the target has: only the changed block and the small file were sent.
        Assert.InRange(versions[2].Job.ReusedBytes, 5 * MiB, 9 * MiB);
        foreach (var (job, content) in versions) BackupRig.AssertSame(content, await rig.RestoreAsync(job));

        async Task SaveAsync(int version)
        {
            RandomNumberGenerator.Fill(large.AsSpan(0, 100));
            rig.Write("groß.bin", large);
            rig.Write("klein.txt", BitConverter.GetBytes(version));
            rig.Write($"nur in {version}.txt", "x"u8.ToArray());
            rig.Remove($"nur in {version - 1}.txt");
            versions.Add((await rig.RunSuccessfullyAsync(), rig.SourceContent()));
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_backup_runs_again_when_no_copy_is_left_either(BackupMethod method, ObjectKind target)
    {
        using var rig = new BackupRig(method, target);
        rig.Write("a.bin", RandomNumberGenerator.GetBytes(5 * MiB));
        var first = await rig.RunSuccessfullyAsync();
        var token = rig.Store.Read().BackupSnapshots.Single(item => item.TransferJobId == first.Id).Token;
        foreach (var catalogue in Directory.GetFiles(rig.CatalogPath, "*.json", SearchOption.AllDirectories)) Empty(catalogue);
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/.matbu/manifests/{token}.json", []);
        rig.Write("b.bin", "b"u8.ToArray());

        var job = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
    }

    [Theory]
    [InlineData(ObjectKind.LocalFolder)]
    [InlineData(ObjectKind.Smb)]
    public async Task Retention_keeps_the_blocks_of_a_version_whose_catalogue_is_empty(ObjectKind target)
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental, target);
        var versions = new List<(string Token, TransferJob Job, SortedDictionary<string, byte[]> Content)>();
        // The first two versions share a block that the third one no longer has.
        var shared = RandomNumberGenerator.GetBytes(MiB);
        for (var version = 1; version <= 3; version++)
        {
            rig.Write("a.bin", version < 3 ? shared : "neu"u8.ToArray());
            rig.Write("b.bin", BitConverter.GetBytes(version));
            var job = await rig.RunSuccessfullyAsync();
            versions.Add((rig.Store.Read().BackupSnapshots.Single(item => item.TransferJobId == job.Id).Token, job, rig.SourceContent()));
        }
        Empty(Path.Combine(rig.CatalogPath, "snapshots", versions[1].Token + ".json"));

        await rig.Get<ReverseIncrementalRepositoryService>().ApplyRetentionAsync(rig.Task, rig.Store.Read().Objects.Single(item => item.Id == 2), [versions[0].Token],
            [versions[1].Token, versions[2].Token], rig.Target.Credential, default);

        foreach (var version in versions.Skip(1)) BackupRig.AssertSame(version.Content, await rig.RestoreAsync(version.Job));
    }

    [Theory]
    [InlineData("latest.json")]
    [InlineData("snapshots")]
    public async Task A_secondary_reads_its_copy_at_the_target_as_well(string empty)
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental);
        var content = RandomNumberGenerator.GetBytes(9 * MiB);
        IncrementalBackupManifest? last = null;
        await ApplyAsync();
        var catalogue = Path.Combine(rig.CatalogPath, "latest.json");
        Empty(catalogue);
        if (empty == "snapshots") Empty(Assert.Single(Directory.GetFiles(Path.Combine(rig.CatalogPath, "snapshots"))));
        RandomNumberGenerator.Fill(content.AsSpan(0, 100));

        await ApplyAsync();

        BackupRig.AssertSame(rig.SourceContent(), BackupRig.ReadFolder(Path.Combine(rig.Target.Location, rig.RepositoryBase, "current")));
        Assert.Equal(last!.SnapshotToken, (await IncrementalManifestJson.ReadAsync(catalogue, default)).SnapshotToken);

        // What the Secondary does with a version: the Primary compared it, and the block it left out has to come from the file of the version before.
        async Task ApplyAsync()
        {
            rig.Write("a.bin", content);
            var sources = rig.Get<IncrementalSourceService>();
            var repository = rig.Get<ReverseIncrementalRepositoryService>();
            var job = new TransferJob { Id = last is null ? 1 : 2, TransferId = Guid.NewGuid().ToString("N") };
            var manifest = (await sources.PrepareAsync(new BackupObject { Kind = ObjectKind.LocalFolder, Location = rig.Source }, null, rig.Task.Token, job.TransferId, 4, default)).Manifest;
            sources.ApplyPreviousManifest(manifest, last, "repository");
            await repository.ApplyWithoutPrimaryCatalogAsync(rig.Task, new BackupObject { Kind = ObjectKind.LocalFolder, Location = rig.Target.Location }, job, manifest,
                await repository.LoadPreviousManifestAsync(rig.Task.Token, default), null, default);
            last = manifest;
        }
    }

    [Fact]
    public async Task An_empty_list_of_the_prepared_blocks_is_made_again()
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental);
        rig.Write("a.bin", "eins"u8.ToArray());
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/a.bin", "fremd"u8.ToArray());
        var failed = await rig.RunAsync();
        Assert.Equal("Fehler", failed.State);
        await rig.Target.DeleteAsync($"{rig.RepositoryBase}/current/a.bin");
        await File.WriteAllBytesAsync(Path.Combine(rig.DataPath, "transfer-cache", "incremental", failed.TransferId, "manifest.json"), []);

        var job = await rig.RunSuccessfullyAsync();

        Assert.Equal(failed.TransferId, job.TransferId);
        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
    }

    [Fact]
    public async Task The_journal_is_on_the_disk_before_the_first_file_changes_and_the_files_before_the_catalogue()
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental);
        rig.Write("unten/a.txt", "eins"u8.ToArray());
        await rig.RunSuccessfullyAsync();
        rig.Write("unten/a.txt", "zwei"u8.ToArray());
        var folder = Path.Combine(rig.Target.Location, rig.RepositoryBase);
        var current = Path.Combine(folder, "current", "unten");
        string? whenJournalIsOnDisk = null, whenFolderIsOnDisk = null;
        using var disk = new DiskLog((step, path) =>
        {
            if (step != "folder") return;
            if (Path.GetDirectoryName(path) == Path.Combine(folder, ".matbu", "staging")) whenJournalIsOnDisk ??= File.ReadAllText(Path.Combine(current, "a.txt"));
            if (path == current) whenFolderIsOnDisk = File.ReadAllText(Path.Combine(current, "a.txt"));
        });

        var job = await rig.RunSuccessfullyAsync();

        Assert.Equal(("eins", "zwei"), (whenJournalIsOnDisk, whenFolderIsOnDisk));
        var token = rig.Store.Read().BackupSnapshots.Single(item => item.TransferJobId == job.Id).Token;
        var catalogue = Path.Combine(folder, ".matbu", "manifests", token + ".json");
        disk.AssertDurable(catalogue);
        disk.AssertDurable(Path.Combine(rig.CatalogPath, "latest.json"));
        Assert.DoesNotContain(disk.Steps.SkipWhile(item => item != ("flush", catalogue + ".partial")), item => item.Path == current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The user has a file of that name.
    public async Task What_a_server_that_cannot_replace_kept_of_an_older_version_does_not_come_back_for_a_deleted_file(bool isOfTheUser)
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental, ObjectKind.Smb);
        foreach (var file in new[] { "a.bin", "b.bin", "c.bin" }) rig.Write(file, RandomNumberGenerator.GetBytes(MiB));
        if (isOfTheUser) rig.Write("a.bin.matbu-previous", "noch älter"u8.ToArray());
        var first = await rig.RunSuccessfullyAsync();
        var before = rig.SourceContent();
        var current = $"{rig.RepositoryBase}/current";
        if (!isOfTheUser) await rig.Target.WriteAsync($"{current}/a.bin.matbu-previous", "noch älter"u8.ToArray());
        rig.Remove("a.bin");
        rig.Remove("b.bin");
        // The run deletes a.bin and ends at b.bin.
        await rig.Target.WriteAsync($"{current}/b.bin", "fremd"u8.ToArray());
        await rig.RunIntoErrorAsync("'b.bin'", continueSameTransfer: false);
        await rig.Target.WriteAsync($"{current}/b.bin", before["b.bin"]);

        var second = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(second));
        BackupRig.AssertSame(before, await rig.RestoreAsync(first));
        Assert.Equal(rig.SourceContent().Keys, await rig.Target.FilesBelowAsync(current));
    }

    [Fact]
    public async Task A_server_that_cannot_replace_and_a_run_that_ended_in_between_cost_no_version()
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental, ObjectKind.Smb);
        var files = new[] { "a.bin", "b.bin", "c.bin" };
        foreach (var file in files) rig.Write(file, RandomNumberGenerator.GetBytes(MiB));
        var first = await rig.RunSuccessfullyAsync();
        var before = rig.SourceContent();
        // Set aside, and then the line went.
        foreach (var file in files)
        {
            await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/{file}.matbu-previous", before[file]);
            await rig.Target.DeleteAsync($"{rig.RepositoryBase}/current/{file}");
        }
        rig.Write("a.bin", RandomNumberGenerator.GetBytes(MiB));
        rig.Remove("c.bin");

        var second = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(second));
        BackupRig.AssertSame(before, await rig.RestoreAsync(first));
        Assert.Equal(["a.bin", "b.bin"], await rig.Target.FilesBelowAsync($"{rig.RepositoryBase}/current"));
    }
}
