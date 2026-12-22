using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>What is left of a repository after damage, a lost index or a change of its owner must not become less by MatBu's own doing.</summary>
public sealed class RepositoryDamageTests
{
    private const int MiB = 1024 * 1024;
    private static readonly MaintenanceRequest FreeNow = new() { FreeNow = true };

    private static Dictionary<string, byte[]> Files(int seed) => new() { ["groß.bin"] = RepositoryFixture.Random(3 * MiB, seed), ["klein.txt"] = "Hallo"u8.ToArray() };

    private static void AssertSame(IReadOnlyDictionary<string, byte[]> expected, IReadOnlyDictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, content) in expected) Assert.True(content.AsSpan().SequenceEqual(actual[path]), path);
    }

    private static async Task DeleteAsync(RepositoryFixture fixture, string snapshotId)
    {
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        await session.DeleteSnapshotsAsync([snapshotId], default);
    }

    private static async Task LoseIndexAsync(RepositoryFixture fixture)
    {
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
    }

    private static async Task<byte[]> FlipAsync(string file, Index position)
    {
        var good = await File.ReadAllBytesAsync(file);
        var bad = (byte[])good.Clone();
        bad[position] ^= 0xFF;
        await File.WriteAllBytesAsync(file, bad);
        return good;
    }

    [Fact]
    public async Task What_an_unreadable_table_of_contents_names_is_not_cleaned_up_after_the_index_was_lost()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files(1));
        var contents = fixture.PackFiles().MinBy(path => new FileInfo(path).Length)!;
        var other = await fixture.SaveAsync(Files(2), group: "task/b");
        // In the middle of the only block: the table of the pack is fine, so the damage shows only when the block is read.
        var good = await FlipAsync(contents, (int)(new FileInfo(contents).Length / 3));
        await LoseIndexAsync(fixture);
        await fixture.OpenAsync();
        await DeleteAsync(fixture, other.Id);
        var packs = fixture.PackFiles().Length;

        var result = await fixture.MaintainAsync(FreeNow);
        Assert.Contains("Inhaltsverzeichnis der Version", Assert.Single(result.Messages));
        Assert.True((await fixture.VersionsAsync()).Single().IsUnreadable);
        Assert.Equal((0, packs), (result.RemovedPacks, fixture.PackFiles().Length));
        // Remembered: also the next day and after a restart.
        await fixture.ReopenAsync();
        fixture.Clock.Advance(TimeSpan.FromDays(100));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).RemovedPacks);

        // The NAS has repaired the file: all of it is there, and what nobody needs may go.
        await File.WriteAllBytesAsync(contents, good);
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        AssertSame(Files(1), await fixture.ReadAsync(version.Id));
        Assert.Equal(SnapshotState.Ok, Assert.Single(await fixture.VersionsAsync()).State);
        result = await fixture.MaintainAsync(FreeNow);
        Assert.Empty(result.Messages);
        Assert.True(result.RemovedPacks > 0);
        AssertSame(Files(1), await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task A_damaged_pack_whose_table_of_contents_can_still_be_read_leads_to_all_blocks_of_the_version()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files(1));
        var contents = fixture.PackFiles().MinBy(path => new FileInfo(path).Length)!;
        var other = await fixture.SaveAsync(Files(2), group: "task/b");
        await FlipAsync(contents, ^70); // the table of the pack
        await LoseIndexAsync(fixture);
        await fixture.OpenAsync();
        await DeleteAsync(fixture, other.Id);

        var result = await fixture.MaintainAsync(FreeNow);
        Assert.Empty(result.Messages);
        Assert.True(result.RemovedPacks > 0);
        Assert.Equal([version.Id], result.DamagedVersions);
        AssertSame(Files(1), await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task A_version_that_was_whole_once_does_not_stop_the_cleanup_when_it_is_damaged()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files(1));
        var needed = fixture.PackFiles();
        var contents = needed.MinBy(path => new FileInfo(path).Length)!;
        var other = await fixture.SaveAsync(Files(2), group: "task/b");
        await DeleteAsync(fixture, other.Id);
        await FlipAsync(contents, (int)(new FileInfo(contents).Length / 3));
        Assert.Equal([version.Id], (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedVersions);

        // The index knows since the backup what this version needs.
        var result = await fixture.MaintainAsync(FreeNow);
        Assert.Empty(result.Messages);
        Assert.Equal(needed.Order(), fixture.PackFiles().Order());
    }

    [Fact]
    public async Task Cleanup_leaves_the_blocks_of_a_Proxmox_backup_alone_as_long_as_it_is_open()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var chunk = ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(500_000, 77));
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "pve/x/vm/101", RunId = "run", Quick = true }, default))
        {
            await session.PutAsync([chunk], default);
            await session.FlushAsync(default);
            for (var month = 0; month < 5; month++)
            {
                fixture.Clock.Advance(TimeSpan.FromDays(30));
                Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).RemovedPacks);
            }
            Assert.False(Assert.Single(await session.MissingAsync([chunk.Id], default)));
        }
        // It cannot be continued, so nothing has to wait for it.
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        Assert.Equal(1, (await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).RemovedPacks);
    }

    [Fact]
    public async Task A_backup_that_begins_while_space_is_freed_costs_no_space_and_loses_nothing()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var kept = new Dictionary<string, byte[]> { ["b.bin"] = RepositoryFixture.Random(MiB, 7) };
        var first = await fixture.SaveAsync(new Dictionary<string, byte[]>(kept) { ["a.bin"] = RepositoryFixture.Random(12 * MiB, 8) });
        var version = await fixture.SaveAsync(kept, group: "task/b");
        await DeleteAsync(fixture, first.Id);
        // What only the deleted version used goes in one piece; the pack with the needed block is still too big.
        IRepositorySession? backup = null;
        storage.BeforeWrite = async path =>
        {
            if (backup is null && path.StartsWith("packs/", StringComparison.Ordinal))
                backup = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "pve/x/vm/101", RunId = "run", Quick = true }, default);
        };
        var result = await fixture.MaintainAsync(FreeNow);
        Assert.NotNull(backup);
        Assert.Contains("läuft gerade eine Sicherung", Assert.Single(result.Messages));
        Assert.Equal(0, result.RewrittenPacks);
        var left = fixture.PackFiles();
        Assert.Single(left, path => new FileInfo(path).Length > 12 * MiB);
        Assert.DoesNotContain(left, path => new FileInfo(path).Length is > MiB / 2 and < 2 * MiB);
        AssertSame(kept, await fixture.ReadAsync(version.Id));

        await backup.DisposeAsync();
        result = await fixture.MaintainAsync(FreeNow);
        Assert.Empty(result.Messages);
        Assert.True(fixture.PackFiles().Sum(path => new FileInfo(path).Length) < 2 * MiB);
        AssertSame(kept, await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task A_MatBu_that_takes_the_repository_back_takes_over_what_was_done_there_meanwhile()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var gone = await fixture.SaveAsync(Files(1));
        var kept = await fixture.SaveAsync(Files(2));
        await fixture.Engine.DisposeAsync();
        await fixture.OpenAsync("instance-b", takeOver: true, dataFolder: Path.Combine(fixture.Root, "data-b"));
        await DeleteAsync(fixture, gone.Id);
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.MarkSnapshotAsync(kept.Id, "vor dem Umbau", true, default);
        var marks = Path.Combine(fixture.Folder, "marks");
        for (var attempt = 0; attempt < 200 && !(Directory.Exists(marks) && Directory.GetFiles(marks).Length > 0); attempt++) await Task.Delay(25);
        await fixture.Engine.DisposeAsync();

        await fixture.OpenAsync(takeOver: true);
        for (var round = 0; round < 2; round++)
        {
            var version = Assert.Single(await fixture.VersionsAsync());
            Assert.Equal((kept.Id, "vor dem Umbau", true, SnapshotState.Ok), (version.Id, version.Notes, version.Protected, version.State));
            Assert.Single(fixture.SnapshotFiles());
            await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) Assert.Equal([gone.Id], await session.ListDeletedSnapshotsAsync(default));
            await fixture.ReopenAsync();
        }

        // From now on it is alone again: a file that is missing now was not deleted by anybody.
        File.Delete(Assert.Single(fixture.SnapshotFiles()));
        await fixture.ReopenAsync();
        Assert.Single(fixture.SnapshotFiles());
    }

    [Fact]
    public async Task A_note_that_cannot_be_read_does_not_keep_the_repository_from_opening()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner) { Unreadable = storage?.Unreadable });
        var version = await fixture.SaveAsync(Files(1));
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.MarkSnapshotAsync(version.Id, "x", true, default);
        var marks = Path.Combine(fixture.Folder, "marks");
        for (var attempt = 0; attempt < 200 && !(Directory.Exists(marks) && Directory.GetFiles(marks).Length > 0); attempt++) await Task.Delay(25);
        await LoseIndexAsync(fixture);
        storage.Unreadable = Path.GetFileName(Assert.Single(Directory.GetFiles(marks)));
        await fixture.OpenAsync();
        AssertSame(Files(1), await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task The_second_copy_replaces_a_version_whose_file_nobody_can_read()
    {
        FaultyStorage storage = null!;
        await using var source = await RepositoryFixture.CreateAsync();
        await using var target = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner) { Unreadable = storage?.Unreadable });
        var version = await source.SaveAsync(Files(1));
        Assert.Equal(new CopyResult(1), await CopyAsync(source, target));
        await LoseIndexAsync(target);
        storage.Unreadable = version.Id + ".json";
        await target.OpenAsync();
        Assert.Equal(SnapshotState.Damaged, Assert.Single(await target.VersionsAsync()).State);

        Assert.Equal(new CopyResult(1), await CopyAsync(source, target));
        var copy = Assert.Single(await target.VersionsAsync());
        Assert.Equal((version.Id, "task/a", SnapshotState.Ok), (copy.Id, copy.Group, copy.State));
        AssertSame(Files(1), await target.ReadAsync(version.Id));
    }

    [Fact]
    public async Task One_version_that_cannot_be_copied_does_not_hold_up_the_others()
    {
        await using var source = await RepositoryFixture.CreateAsync();
        await using var target = await RepositoryFixture.CreateAsync();
        await source.SaveAsync(Files(1));
        var damaged = source.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        var second = await source.SaveAsync(Files(2));
        await FlipAsync(damaged, (int)(new FileInfo(damaged).Length / 2));

        var (copied, problem) = await CopyAsync(source, target);
        Assert.Equal(1, copied);
        Assert.StartsWith("1 von 2 Versionen nicht kopiert, zuerst „", problem);
        Assert.Equal(second.Id, Assert.Single(await target.VersionsAsync()).Id);
        AssertSame(Files(2), await target.ReadAsync(second.Id));
    }

    [Fact]
    public void The_result_of_a_check_leaves_the_note_alone_and_a_note_leaves_the_state_alone()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matbu-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var index = new RepositoryIndex(Path.Combine(folder, "index.db"));
            var info = new SnapshotInfo { Id = new string('a', 32), Group = "task/a", RunId = "r" };
            index.AddSnapshot(info, "a.json", [1], [1, 2], SnapshotState.Ok);
            index.SetSnapshotInfo(info with { Notes = "wichtig", Protected = true });
            index.SetSnapshotState(info.Id, SnapshotState.Damaged, [1, 2, 3]);
            index.SetSnapshotInfo(info with { Notes = "sehr wichtig", Protected = true });
            index.SetSnapshotState(info.Id, SnapshotState.Damaged);
            var item = Assert.Single(index.Snapshots());
            Assert.Equal(("sehr wichtig", true, SnapshotState.Damaged), (item.Info.Notes, item.Info.Protected, item.State));
            Assert.Equal([1, 2, 3], item.Packs);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static Task<CopyResult> CopyAsync(RepositoryFixture source, RepositoryFixture target) =>
        new RepositoryCopier(NullLogger<RepositoryCopier>.Instance).RunAsync("task/a", new RetentionRule(100_000, 10),
            request => source.Engine.OpenSessionAsync(request, default), request => target.Engine.OpenSessionAsync(request, default), progress: null, default);
}
