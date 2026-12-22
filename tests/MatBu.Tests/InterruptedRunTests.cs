using System.Security.Cryptography;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>
/// What the chunk repository does after a run that ended in the middle: files it had already published to "current" are its own, whatever the
/// source looks like by now, and the last complete version stays restorable.
/// </summary>
public sealed class InterruptedRunTests
{
    private const int MiB = 1024 * 1024;

    /// <summary>Method, target, and whether the next run continues the same transfer (an error) or is a new one (cancelled).</summary>
    public static TheoryData<BackupMethod, ObjectKind, bool> Cases()
    {
        var cases = new TheoryData<BackupMethod, ObjectKind, bool>();
        foreach (var method in new[] { BackupMethod.ForwardIncremental, BackupMethod.Differential, BackupMethod.ReverseIncremental })
            foreach (var target in new[] { ObjectKind.LocalFolder, ObjectKind.Smb })
                foreach (var sameTransfer in new[] { true, false })
                    cases.Add(method, target, sameTransfer);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_first_backup_that_was_interrupted_goes_on_with_a_changed_source(BackupMethod method, ObjectKind target, bool sameTransfer)
    {
        using var rig = new BackupRig(method, target);
        rig.Write("a.bin", RandomNumberGenerator.GetBytes(5 * MiB));
        rig.Write("b.bin", "b"u8.ToArray());
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/b.bin", "fremd"u8.ToArray());
        await rig.RunIntoErrorAsync("nicht katalogisierte Datei: b.bin", sameTransfer);
        await rig.Target.DeleteAsync($"{rig.RepositoryBase}/current/b.bin");

        rig.Write("a.bin", RandomNumberGenerator.GetBytes(5 * MiB));
        var job = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
        Assert.Empty(await rig.Target.ListAsync($"{rig.RepositoryBase}/.matbu/staging"));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task An_interrupted_update_goes_on_with_a_changed_source_and_keeps_the_version_before(BackupMethod method, ObjectKind target, bool sameTransfer)
    {
        using var rig = new BackupRig(method, target);
        var first = RandomNumberGenerator.GetBytes(12 * MiB);
        var returning = RandomNumberGenerator.GetBytes(8 * MiB);
        var last = "z"u8.ToArray();
        rig.Write("a.bin", first);
        rig.Write("b.bin", "b in 1"u8.ToArray());
        rig.Write("y.bin", returning);
        rig.Write("z.bin", last);
        var before = rig.SourceContent();
        var complete = await rig.RunSuccessfullyAsync();

        // The second run publishes a, b and n and deletes y; at z it ends.
        rig.Write("a.bin", WithNewBlock(first, 1));
        rig.Write("b.bin", "b in 2"u8.ToArray());
        rig.Write("n.bin", "nur kurz da"u8.ToArray());
        rig.Remove("y.bin");
        rig.Remove("z.bin");
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/z.bin", "fremd"u8.ToArray());
        await rig.RunIntoErrorAsync("z.bin' wurde außerhalb von MatBu verändert", sameTransfer);
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/z.bin", last);
        BackupRig.AssertSame(before, await rig.RestoreAsync(complete));

        // The third one replaces a once more and ends at "aa", so b is still the one of the second run and only its journal knows it.
        rig.Write("a.bin", WithNewBlock(first, 2));
        rig.Write("aa.bin", "aa"u8.ToArray());
        rig.Write("b.bin", "b in 3"u8.ToArray());
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/aa.bin", "fremd"u8.ToArray());
        await rig.RunIntoErrorAsync("nicht katalogisierte Datei: aa.bin", sameTransfer);
        await rig.Target.DeleteAsync($"{rig.RepositoryBase}/current/aa.bin");
        BackupRig.AssertSame(before, await rig.RestoreAsync(complete));

        // Blocks that are again as in the last complete version are not sent; they lie in the chunk store or still in the file.
        rig.Write("a.bin", WithNewBlock(first, 0));
        rig.Write("b.bin", "b in 4"u8.ToArray());
        rig.Remove("n.bin");
        rig.Write("y.bin", WithNewBlock(returning, 0));
        rig.Write("z.bin", "z in 4"u8.ToArray());
        var job = await rig.RunSuccessfullyAsync();

        Assert.Equal(["a.bin", "aa.bin", "b.bin", "y.bin", "z.bin"], await rig.Target.FilesBelowAsync($"{rig.RepositoryBase}/current"));
        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
        BackupRig.AssertSame(before, await rig.RestoreAsync(complete));
        Assert.Empty(await rig.Target.ListAsync($"{rig.RepositoryBase}/.matbu/staging"));
    }

    [Theory]
    [InlineData(ObjectKind.LocalFolder)]
    [InlineData(ObjectKind.Smb)]
    public async Task A_run_that_ended_before_its_catalogue_was_written_does_not_block_the_next_one(ObjectKind target)
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental, target);
        rig.Write("a.bin", "eins"u8.ToArray());
        Directory.CreateDirectory(rig.CatalogPath);
        await File.WriteAllTextAsync(Path.Combine(rig.CatalogPath, "snapshots"), "a file where the folder belongs");
        await rig.RunIntoErrorAsync("snapshots", continueSameTransfer: true);
        File.Delete(Path.Combine(rig.CatalogPath, "snapshots"));

        rig.Write("a.bin", "zwei"u8.ToArray());
        var job = await rig.RunSuccessfullyAsync();

        BackupRig.AssertSame(rig.SourceContent(), await rig.RestoreAsync(job));
    }

    [Theory]
    [InlineData(ObjectKind.LocalFolder)]
    [InlineData(ObjectKind.Smb)]
    public async Task A_file_somebody_else_changed_still_ends_the_run(ObjectKind target)
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental, target);
        rig.Write("a.bin", "eins"u8.ToArray());
        await rig.RunSuccessfullyAsync();
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/a.bin", "fremd"u8.ToArray());

        rig.Write("a.bin", "zwei"u8.ToArray());
        await rig.RunIntoErrorAsync("a.bin' wurde außerhalb von MatBu verändert", continueSameTransfer: true);
        // Also on the next attempt: the journal of the failed one knows "zwei", not what somebody else wrote.
        rig.Write("a.bin", "drei"u8.ToArray());
        await rig.RunIntoErrorAsync("a.bin' wurde außerhalb von MatBu verändert", continueSameTransfer: true);

        Assert.Equal("fremd"u8.ToArray(), await rig.Target.ReadAsync($"{rig.RepositoryBase}/current/a.bin"));
    }

    [Fact]
    public async Task The_journal_of_an_earlier_version_of_MatBu_counts_as_well()
    {
        using var rig = new BackupRig(BackupMethod.ReverseIncremental);
        rig.Write("a.bin", "eins"u8.ToArray());
        rig.Write("b.bin", "b"u8.ToArray());
        await rig.Target.WriteAsync($"{rig.RepositoryBase}/current/b.bin", "fremd"u8.ToArray());
        var job = await rig.RunIntoErrorAsync("nicht katalogisierte Datei: b.bin", continueSameTransfer: false);
        await rig.Target.DeleteAsync($"{rig.RepositoryBase}/current/b.bin");
        var staging = Path.Combine(rig.Target.Location, rig.RepositoryBase, ".matbu", "staging", job.TransferId);
        File.Move(Assert.Single(Directory.GetFiles(staging, "journal*.json")), Path.Combine(staging, "journal.json"), overwrite: true);

        rig.Write("a.bin", "zwei"u8.ToArray());
        await rig.RunSuccessfullyAsync();
    }

    [Fact]
    public async Task A_secondary_that_has_a_version_the_primary_never_heard_of_takes_the_next_one()
    {
        // The Secondary wrote version 2 and its catalogue, but its answer got lost: the Primary still compares with version 1.
        using var rig = new BackupRig(BackupMethod.ReverseIncremental);
        var first = RandomNumberGenerator.GetBytes(12 * MiB);
        rig.Write("a.bin", first);
        rig.Write("b.bin", "b"u8.ToArray());
        var versions = new List<IncrementalBackupManifest>();
        await ApplyAsync(compareWith: null);
        rig.Write("a.bin", WithNewBlock(first, 1));
        rig.Remove("b.bin");
        await ApplyAsync(compareWith: 0);
        rig.Write("a.bin", WithNewBlock(first, 2));
        rig.Write("b.bin", "b"u8.ToArray());

        await ApplyAsync(compareWith: 0);

        BackupRig.AssertSame(rig.SourceContent(), BackupRig.ReadFolder(Path.Combine(rig.Target.Location, rig.RepositoryBase, "current")));

        async Task ApplyAsync(int? compareWith)
        {
            var sources = rig.Get<IncrementalSourceService>();
            var repository = rig.Get<ReverseIncrementalRepositoryService>();
            var job = new TransferJob { Id = versions.Count + 1, TransferId = Guid.NewGuid().ToString("N") };
            var manifest = (await sources.PrepareAsync(new BackupObject { Kind = ObjectKind.LocalFolder, Location = rig.Source }, null, rig.Task.Token, job.TransferId, 4, default)).Manifest;
            sources.ApplyPreviousManifest(manifest, compareWith is { } index ? versions[index] : null, "repository");
            await repository.ApplyWithoutPrimaryCatalogAsync(rig.Task, new BackupObject { Kind = ObjectKind.LocalFolder, Location = rig.Target.Location }, job, manifest,
                await repository.LoadPreviousManifestAsync(rig.Task.Token, default), null, default);
            versions.Add(manifest);
        }
    }

    private static byte[] WithNewBlock(byte[] content, int block)
    {
        var changed = content.ToArray();
        RandomNumberGenerator.Fill(changed.AsSpan(block * 4 * MiB, 100));
        return changed;
    }
}
