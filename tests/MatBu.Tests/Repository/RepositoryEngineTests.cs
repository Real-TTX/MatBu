using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public sealed class RepositoryEngineTests
{
    private const int MiB = 1024 * 1024;

    private static Dictionary<string, byte[]> Files(int seed = 1) => new()
    {
        ["groß.bin"] = RepositoryFixture.Random(9 * MiB, seed),
        ["leer.txt"] = [],
        ["ordner/klein.txt"] = "Hallo"u8.ToArray(),
        ["ordner/unter/nullen.bin"] = new byte[6 * MiB]
    };

    private static void AssertSame(IReadOnlyDictionary<string, byte[]> expected, IReadOnlyDictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, content) in expected) Assert.True(content.AsSpan().SequenceEqual(actual[path]), path);
    }

    private static MaintenanceRequest Keep(int days, int atLeast = 1, string group = "task/a") => new() { Retention = new Dictionary<string, RetentionRule> { [group] = new(days, atLeast) }, Cleanup = true };

    [Fact]
    public async Task Every_version_comes_back_and_only_new_blocks_are_stored()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var first = Files();
        var version1 = await fixture.SaveAsync(first);
        var stored = fixture.PackFiles().Sum(path => new FileInfo(path).Length);

        // One byte more at the start, a renamed file: neither the rest nor the moved content is stored again.
        var second = new Dictionary<string, byte[]> { ["groß.bin"] = [1, .. first["groß.bin"]], ["leer.txt"] = [], ["neuer name.txt"] = first["ordner/klein.txt"], ["ordner/unter/nullen.bin"] = first["ordner/unter/nullen.bin"] };
        var version2 = await fixture.SaveAsync(second);
        var grown = fixture.PackFiles().Sum(path => new FileInfo(path).Length) - stored;
        Assert.InRange(grown, 1, 5 * MiB);

        // The same content in another group costs only its manifest (here the same one again, so nothing).
        var version3 = await fixture.SaveAsync(second, group: "task/b");
        Assert.Equal(grown, fixture.PackFiles().Sum(path => new FileInfo(path).Length) - stored);

        AssertSame(first, await fixture.ReadAsync(version1.Id));
        AssertSame(second, await fixture.ReadAsync(version2.Id));
        AssertSame(second, await fixture.ReadAsync(version3.Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Folder, "incoming")));
    }

    [Fact]
    public async Task A_lost_index_is_built_again_from_the_target()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var versions = new List<(string Id, Dictionary<string, byte[]> Files)>();
        for (var run = 1; run <= 3; run++) versions.Add(((await fixture.SaveAsync(Files(run))).Id, Files(run)));
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default))
            await session.MarkSnapshotAsync(versions[0].Id, "vor dem Umzug", true, default);
        await WaitAsync(() => Directory.Exists(Path.Combine(fixture.Folder, "marks")) && Directory.GetFiles(Path.Combine(fixture.Folder, "marks")).Length == 1);

        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();
        var listed = await fixture.VersionsAsync();
        Assert.Equal(3, listed.Count);
        Assert.All(listed, version => Assert.Equal(SnapshotState.Ok, version.State));
        Assert.Equal(("vor dem Umzug", true), (listed[^1].Notes, listed[^1].Protected));
        foreach (var (id, files) in versions) AssertSame(files, await fixture.ReadAsync(id));
    }

    [Fact]
    public async Task Another_MatBu_is_refused_until_it_takes_over_and_then_the_first_one_stops()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var first = fixture.Engine;
        await fixture.SaveAsync(Files());
        var otherData = Path.Combine(fixture.Root, "other");
        var refused = await Assert.ThrowsAsync<RepositoryOwnershipException>(() => fixture.OpenAsync("instance-b", dataFolder: otherData));
        Assert.Contains("instance-a", refused.Message);

        await using var second = await fixture.OpenAsync("instance-b", takeOver: true, dataFolder: otherData);
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => RepositoryFixture.SaveAsync(first, Files(2)));
        AssertSame(Files(3), await RepositoryFixture.ReadAsync(second, (await RepositoryFixture.SaveAsync(second, Files(3))).Id));
        await first.DisposeAsync();
    }

    [Fact]
    public async Task A_cloned_MatBu_with_the_same_identity_is_noticed()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var original = fixture.Engine;
        await using var clone = await fixture.OpenAsync(dataFolder: Path.Combine(fixture.Root, "clone"));
        var stopped = await Assert.ThrowsAsync<RepositoryOwnershipException>(() => RepositoryFixture.SaveAsync(original, Files()));
        Assert.Contains("geklonte", stopped.Message);
        await RepositoryFixture.SaveAsync(clone, Files());
        await original.DisposeAsync();
    }

    [Fact]
    public async Task A_share_that_is_not_mounted_is_an_error_and_marks_nothing_as_damaged()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());
        Directory.Move(fixture.Folder, fixture.Folder + "-weg");
        await Assert.ThrowsAsync<RepositoryNotFoundException>(() => fixture.ReadAsync(version.Id));
        // The engine has not looked again yet; what it writes must not land beside the missing share, on the disk of the system.
        await Assert.ThrowsAnyAsync<IOException>(() => fixture.SaveAsync(Files(3)));
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        await Assert.ThrowsAsync<RepositoryNotFoundException>(() => fixture.SaveAsync(Files(2)));
        await Assert.ThrowsAsync<RepositoryNotFoundException>(() => fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true, CheckPart = 1 }));
        Assert.False(Directory.Exists(fixture.Folder));

        Directory.Move(fixture.Folder + "-weg", fixture.Folder);
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
    }

    [Fact]
    public async Task After_a_crash_at_any_point_the_old_versions_are_there_and_the_next_run_succeeds()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var before = Files(1);
        var known = await fixture.SaveAsync(before);
        var crashes = 0;
        for (var step = 0; ; step++)
        {
            var next = Files(100 + step);
            storage.FailFrom = storage.Changes + step;
            var succeeded = true;
            try { await fixture.SaveAsync(next, run: "run-" + step); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                succeeded = false;
                crashes++;
            }
            storage.FailFrom = null;
            await fixture.ReopenAsync();
            Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
            AssertSame(before, await fixture.ReadAsync(known.Id));
            if (Directory.Exists(Path.Combine(fixture.Folder, "incoming"))) Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Folder, "incoming")));

            var completed = await fixture.SaveAsync(next, run: "run-" + step);
            AssertSame(next, await fixture.ReadAsync(completed.Id));
            if (succeeded) break;
        }
        Assert.True(crashes >= 3, $"{crashes} crashes");
    }

    [Fact]
    public async Task A_target_that_is_gone_for_a_moment_does_not_end_the_run()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        storage.TransientFailures = 3;
        AssertSame(Files(), await fixture.ReadAsync((await fixture.SaveAsync(Files())).Id));
        Assert.Equal(0, storage.TransientFailures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_damaged_pack_is_found_and_healed_by_the_next_run(bool truncated)
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());
        var data = fixture.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        if (truncated) await using (var file = File.OpenWrite(data)) file.SetLength(file.Length / 2);
        else await using (var file = File.OpenWrite(data))
        {
            file.Position = file.Length / 2;
            file.WriteByte(1);
            file.WriteByte(2);
        }

        var result = await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal(1, result.DamagedPacks);
        Assert.Equal([version.Id], result.DamagedVersions);

        // The same files make exactly the same pack with the same name: the damaged file must not be taken for it.
        var again = await fixture.SaveAsync(Files());
        AssertSame(Files(), await fixture.ReadAsync(again.Id));
        await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Fact]
    public async Task A_pack_that_cannot_be_read_costs_only_what_lies_in_it_and_is_fine_again_when_it_can()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var bad = await fixture.SaveAsync(Files(1));
        var known = fixture.PackFiles();
        var good = await fixture.SaveAsync(new Dictionary<string, byte[]> { ["anderes.bin"] = RepositoryFixture.Random(3 * MiB, 7) }, group: "task/b");
        storage.Unreadable = Path.GetFileName(known.MaxBy(path => new FileInfo(path).Length)!);

        await Assert.ThrowsAsync<RepositoryDamagedException>(() => fixture.ReadAsync(bad.Id));
        var check = await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal([bad.Id], check.DamagedVersions);
        Assert.Equal(fixture.PackFiles().Length, check.CheckedPacks);
        Assert.Single(await fixture.ReadAsync(good.Id));

        // It was the cable, not the disk.
        storage.Unreadable = null;
        Assert.Empty((await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedVersions);
        AssertSame(Files(1), await fixture.ReadAsync(bad.Id));
    }

    [Fact]
    public async Task After_a_lost_index_a_pack_without_its_end_still_gives_what_is_left_of_it()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());
        var pack = fixture.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        await using (var file = File.OpenWrite(pack)) file.SetLength(file.Length - 100);
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();

        AssertSame(Files(), await fixture.ReadAsync(version.Id));
        Assert.Equal(SnapshotState.Damaged, Assert.Single(await fixture.VersionsAsync()).State);

        // The next backup sends these blocks again, and both versions are whole.
        var again = await fixture.SaveAsync(Files());
        Assert.Empty((await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedVersions);
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
        AssertSame(Files(), await fixture.ReadAsync(again.Id));
    }

    [Fact]
    public async Task A_damaged_pack_does_not_end_the_cleanup_that_wants_to_write_it_anew()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var big = Files(1);
        for (var index = 0; index < 20; index++) big[$"wechselnd/{index:D2}.bin"] = RepositoryFixture.Random(MiB, 1000 + index);
        await fixture.SaveAsync(big);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        var version = await fixture.SaveAsync(big.Where(file => file.Key == "wechselnd/03.bin").ToDictionary());
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        var pack = fixture.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        var bytes = await File.ReadAllBytesAsync(pack);
        bytes[^70] ^= 0xFF; // the table
        await File.WriteAllBytesAsync(pack, bytes);

        var result = await fixture.MaintainAsync(Keep(10));

        Assert.Equal((1, 0), (result.DeletedVersions, result.RewrittenPacks));
        Assert.Equal([version.Id], result.DamagedVersions);
        Assert.Single(await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task A_share_that_was_rolled_back_does_not_lead_to_a_version_without_its_blocks()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.SaveAsync(Files(1));
        var kept = fixture.PackFiles();
        await fixture.SaveAsync(Files(2));
        foreach (var path in fixture.PackFiles().Except(kept)) File.Delete(path);
        fixture.Clock.Advance(TimeSpan.FromHours(2));

        var version = await fixture.SaveAsync(Files(2));
        AssertSame(Files(2), await fixture.ReadAsync(version.Id));
        Assert.All(fixture.PackFiles(), path => Assert.True(new FileInfo(path).Length > 0));
    }

    [Fact]
    public async Task A_version_with_an_unknown_block_is_refused()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "1" }, default);
        var manifest = new ManifestWriter(async (chunk, token) => await session.PutAsync([chunk], token));
        await manifest.AddAsync(new ManifestEntry { Name = "a", Size = 1, Content = [new ChunkRef(ChunkId.Of("fehlt"u8), 1)] }, default);
        await manifest.FinishAsync(default);
        var refused = await Assert.ThrowsAsync<RepositoryDamagedException>(() => session.CommitAsync(new SnapshotDocument { Group = "task/a", Manifest = manifest.Finished }, default));
        Assert.Equal([ChunkId.Of("fehlt"u8)], refused.Chunks);
        Assert.Empty(await fixture.VersionsAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => session.PutAsync([ChunkCodec.Encode(ChunkKind.Data, "x"u8.ToArray()) with { Id = ChunkId.Of("y"u8) }], default));
    }

    [Fact]
    public async Task A_run_that_repeats_its_commit_gets_the_same_version()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var first = await fixture.SaveAsync(Files(), run: "lauf");
        var repeated = await fixture.SaveAsync(Files(), run: "lauf");
        Assert.Equal(first.Id, repeated.Id);
        Assert.Single(await fixture.VersionsAsync());
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "lauf" }, default);
        Assert.Equal(first.Id, session.Info.Completed?.Id);
        Assert.True(session.Info.ParentIntact);
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "anderer" }, default));
    }

    [Fact]
    public async Task Retention_counts_per_group_and_keeps_the_last_good_version_of_each()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var guest = await fixture.SaveAsync(Files(50), group: "pve/x/vm/101");
        var old = new List<SnapshotInfo>();
        for (var run = 0; run < 4; run++)
        {
            old.Add(await fixture.SaveAsync(Files(run)));
            fixture.Clock.Advance(TimeSpan.FromDays(1));
        }
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.MarkSnapshotAsync(old[0].Id, null, true, default);
        fixture.Clock.Advance(TimeSpan.FromDays(60));

        var rules = new Dictionary<string, RetentionRule> { ["task/a"] = new(30, 2), ["pve/x/vm/101"] = new(30, 1) };
        await using (await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = old[1].Id }, default))
            Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { Retention = rules })).DeletedVersions);
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { Retention = rules.ToDictionary(rule => rule.Key, rule => rule.Value with { Hold = true }) })).DeletedVersions);
        Assert.Equal([old[1].Id], (await fixture.MaintainAsync(new MaintenanceRequest { Retention = rules })).DeletedVersionIds);
        Assert.Equal(new[] { guest.Id, old[0].Id, old[2].Id, old[3].Id }.Order(), (await fixture.VersionsAsync()).Select(item => item.Id).Order());
        await using var check = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        Assert.Equal([old[1].Id], await check.ListDeletedSnapshotsAsync(default));
        await Assert.ThrowsAsync<RepositoryException>(() => check.DeleteSnapshotsAsync([old[0].Id], default));
    }

    [Fact]
    public async Task Unused_blocks_go_after_fourteen_days_unless_someone_was_told_that_they_are_there()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.SaveAsync(Files(1));
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        var second = await fixture.SaveAsync(Files(2));
        fixture.Clock.Advance(TimeSpan.FromDays(5));
        var all = fixture.PackFiles().Length;
        var result = await fixture.MaintainAsync(Keep(2));
        Assert.Equal((1, 0), (result.DeletedVersions, result.RemovedPacks));
        Assert.Equal(all, fixture.PackFiles().Length);

        fixture.Clock.Advance(TimeSpan.FromDays(20));
        var lost = RepositoryFixture.Cut(Files(1)["groß.bin"]).Select(part => ChunkId.Of(part.Span)).ToList();
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/c", RunId = "c" }, default))
            Assert.All(await session.MissingAsync(lost, default), Assert.False);
        Assert.Equal(all, fixture.PackFiles().Length);
        await fixture.MaintainAsync(Keep(2));
        Assert.True(Size() > 18 * MiB);

        // The run of group c never came back: after 60 days its blocks may go as well, first to the trash.
        fixture.Clock.Advance(TimeSpan.FromDays(70));
        result = await fixture.MaintainAsync(Keep(2));
        Assert.True(result.RemovedPacks + result.RewrittenPacks >= 1);
        Assert.InRange(Size(), 9 * MiB, 10 * MiB);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(fixture.Folder, "trash"), "*.pack", SearchOption.AllDirectories));
        fixture.Clock.Advance(TimeSpan.FromDays(5));
        await fixture.MaintainAsync(Keep(2));
        Assert.Empty(Directory.GetDirectories(Path.Combine(fixture.Folder, "trash")));
        AssertSame(Files(2), await fixture.ReadAsync(second.Id));

        long Size() => fixture.PackFiles().Sum(path => new FileInfo(path).Length);
    }

    [Fact]
    public async Task Sparse_packs_are_written_anew_and_every_version_stays_readable()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var big = Files(1);
        for (var index = 0; index < 20; index++) big[$"wechselnd/{index:D2}.bin"] = RepositoryFixture.Random(MiB, 1000 + index);
        await fixture.SaveAsync(big);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        var kept = big.Where(file => file.Key is "ordner/klein.txt" or "wechselnd/03.bin" or "wechselnd/17.bin").ToDictionary();
        var version = await fixture.SaveAsync(kept);
        var other = await fixture.SaveAsync(kept, group: "task/b");
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        var before = fixture.PackFiles().Sum(path => new FileInfo(path).Length);
        Assert.True(before > 25 * MiB);

        var result = await fixture.MaintainAsync(Keep(10));
        Assert.True(result.RewrittenPacks >= 1);
        var after = fixture.PackFiles().Sum(path => new FileInfo(path).Length);
        Assert.InRange(after, 2 * MiB, 3 * MiB);
        AssertSame(kept, await fixture.ReadAsync(version.Id));

        // Neither the next cleanup nor a lost index may take the new packs for unused ones.
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        await fixture.MaintainAsync(Keep(10));
        AssertSame(kept, await fixture.ReadAsync(other.Id));
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();
        AssertSame(kept, await fixture.ReadAsync(version.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Fact]
    public async Task A_crash_while_packs_are_written_anew_loses_nothing()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var kept = new Dictionary<string, byte[]> { ["b.bin"] = RepositoryFixture.Random(MiB, 7) };
        var files = new Dictionary<string, byte[]>(kept) { ["a.bin"] = RepositoryFixture.Random(12 * MiB, 8) };
        await fixture.SaveAsync(files);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        var version = await fixture.SaveAsync(kept);
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        for (var step = 0; ; step++)
        {
            storage.FailFrom = storage.Changes + step;
            var succeeded = true;
            try { await fixture.MaintainAsync(Keep(10)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { succeeded = false; }
            storage.FailFrom = null;
            await fixture.ReopenAsync();
            AssertSame(kept, await fixture.ReadAsync(version.Id));
            Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
            if (succeeded) break;
            Assert.True(step < 50);
        }
    }

    [Fact]
    public async Task A_damaged_version_file_is_written_again_and_a_foreign_one_can_be_discarded()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());
        var file = Assert.Single(fixture.SnapshotFiles());
        var good = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(file, good[..^20]);
        await File.WriteAllTextAsync(Path.Combine(fixture.Folder, "snapshots", "._" + Path.GetFileName(file)), "x");
        var unreadable = Path.Combine(fixture.Folder, "snapshots", $"20260101T000000Z-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(unreadable, "kaputt");
        fixture.Clock.Advance(TimeSpan.FromHours(2));

        var result = await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });
        Assert.Equal(good, await File.ReadAllBytesAsync(file));
        Assert.Contains("nicht lesbar", Assert.Single(result.Messages));
        var damaged = Assert.Single(await fixture.VersionsAsync(), item => item.State == SnapshotState.Damaged);
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) Assert.Equal(1, await session.DeleteSnapshotsAsync([damaged.Id], default));
        Assert.False(File.Exists(unreadable));
        Assert.Empty((await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).Messages);
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task A_full_target_says_so_and_deleting_versions_by_hand_frees_it_at_once()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var first = await fixture.SaveAsync(Files(1));
        var second = await fixture.SaveAsync(Files(2));
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        storage.Space = new StorageSpace(100 * MiB, 100L * 1024 * MiB);
        var full = await Assert.ThrowsAsync<RepositoryFullException>(() => fixture.SaveAsync(Files(3)));
        Assert.Contains("Ziel ist voll", full.Message);
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.DeleteSnapshotsAsync([second.Id], default);
        var before = fixture.PackFiles().Length;
        var result = await fixture.MaintainAsync(new MaintenanceRequest { FreeNow = true });
        Assert.True(result.FreedBytes > 8 * MiB);
        Assert.True(fixture.PackFiles().Length < before);
        Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Folder, "trash"), "*", SearchOption.AllDirectories));
        AssertSame(Files(1), await fixture.ReadAsync(first.Id));
    }

    [Fact]
    public async Task Backups_cleanup_and_restores_at_the_same_time_do_not_disturb_each_other()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var shared = Enumerable.Range(0, 12).Select(seed => RepositoryFixture.Random(700_000, seed)).ToArray();
        Dictionary<string, byte[]> Mix(int group, int run) => Enumerable.Range(0, 6).ToDictionary(index => $"{index}.bin", index => shared[(group * 3 + run * 5 + index * 7) % shared.Length]);
        using var done = new CancellationTokenSource();
        var cleanup = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                fixture.Clock.Advance(TimeSpan.FromDays(3));
                await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true, Retention = Enumerable.Range(0, 4).ToDictionary(group => "task/" + group, _ => new RetentionRule(5, 1)) });
                await Task.Delay(5);
            }
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(group => Task.Run(async () =>
        {
            for (var run = 0; run < 12; run++)
            {
                var files = Mix(group, run);
                var version = await fixture.SaveAsync(files, group: "task/" + group);
                AssertSame(files, await fixture.ReadAsync(version.Id));
            }
        })));
        await done.CancelAsync();
        await cleanup;
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        for (var group = 0; group < 4; group++) AssertSame(Mix(group, 11), await fixture.ReadAsync((await fixture.VersionsAsync("task/" + group))[0].Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Fact]
    public async Task A_backup_that_writes_the_pack_cleanup_is_taking_away_waits_and_keeps_its_blocks()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var old = await fixture.SaveAsync(Files(1));
        await fixture.SaveAsync(Files(2), group: "task/other");
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.DeleteSnapshotsAsync([old.Id], default);
        fixture.Clock.Advance(TimeSpan.FromDays(20));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.BeforeMove = async path =>
        {
            if (!path.StartsWith("packs/", StringComparison.Ordinal)) return;
            reached.TrySetResult();
            await release.Task;
        };

        var cleanup = Task.Run(() => fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true }));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The same content gives the same pack under the same name.
        var saving = Task.Run(() => fixture.SaveAsync(Files(1)));
        await Task.Delay(300);
        Assert.False(saving.IsCompleted);
        release.SetResult();
        Assert.True((await cleanup).RemovedPacks > 0);
        var version = await saving.WaitAsync(TimeSpan.FromSeconds(30));
        AssertSame(Files(1), await fixture.ReadAsync(version.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Fact]
    public async Task Cleanup_leaves_the_blocks_of_a_backup_alone_that_has_been_running_for_months()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/slow", RunId = "run" }, default);
        var chunk = ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(500_000, 77));
        await session.PutAsync([chunk], default);
        await session.FlushAsync(default);
        for (var month = 0; month < 5; month++)
        {
            fixture.Clock.Advance(TimeSpan.FromDays(30));
            Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).RemovedPacks);
        }
        Assert.False(Assert.Single(await session.MissingAsync([chunk.Id], default)));
    }

    [Fact]
    public async Task A_group_with_nothing_to_copy_does_not_stop_the_cleanup()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        async Task LookAsync()
        {
            // What the copier does first for every group.
            await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/still", RunId = "copy", IsCopy = true }, default);
        }
        await fixture.SaveAsync(Files(1), group: "task/still");
        await LookAsync();
        fixture.Clock.Advance(TimeSpan.FromDays(2));
        var other = await fixture.SaveAsync(Files(2), group: "task/other");
        await DeleteAsync(fixture, other.Id);
        for (var day = 0; day < 40; day++)
        {
            fixture.Clock.Advance(TimeSpan.FromDays(1));
            await LookAsync();
        }
        Assert.True((await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).RemovedPacks > 0);
    }

    [Fact]
    public async Task A_version_names_the_pack_its_block_was_moved_to()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matbu-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var index = new RepositoryIndex(Path.Combine(folder, "index.db"));
            var block = ChunkId.Of("Block"u8);
            var other = ChunkId.Of("Anderer"u8);
            PackEntry Entry(ChunkId id) => new(id, 16, 5, 5, ChunkEncoding.Raw);
            IReadOnlyList<int> Packs() => index.Snapshots().Single().Packs;
            var first = index.AddPack(ChunkId.Of("1"u8), ChunkKind.Data, 100, [Entry(block)], DateTimeOffset.UnixEpoch);
            var second = index.AddPack(ChunkId.Of("2"u8), ChunkKind.Data, 100, [Entry(other)], DateTimeOffset.UnixEpoch);
            index.AddSnapshot(new SnapshotInfo { Id = new string('a', 32), Group = "task/a", RunId = "r" }, "a.json", [1], [first.No, second.No], SnapshotState.Ok);

            // Someone relied on the first pack while it was copied, so only the second one is replaced: what the first holds is still found there.
            index.ReplacePacks([(ChunkId.Of("3"u8), ChunkKind.Data, 90, [Entry(block), Entry(other)])], [second.No], DateTimeOffset.UnixEpoch);
            var third = index.FindPack(ChunkId.Of("3"u8))!.No;
            Assert.Equal((first.No, third), (index.Find(block)!.Value.Pack.No, index.Find(other)!.Value.Pack.No));
            Assert.Equal([first.No, third], Packs());

            // The first is damaged, a later backup sends its block again, and then the first turns out to be fine after all.
            index.SetPackState(first.No, PackState.Damaged);
            var fourth = index.AddPack(ChunkId.Of("4"u8), ChunkKind.Data, 100, [Entry(block)], DateTimeOffset.UnixEpoch);
            index.SetPackState(first.No, PackState.Ok);
            Assert.Equal(fourth.No, index.Find(block)!.Value.Pack.No);
            Assert.Equal([first.No, third, fourth.No], Packs());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task The_protection_of_a_version_survives_an_interrupted_reading_in()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.SaveAsync(Files(1));
        var second = await fixture.SaveAsync(Files(2));
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.MarkSnapshotAsync(second.Id, null, true, default);
        await WaitAsync(() => Directory.Exists(Path.Combine(fixture.Folder, "marks")) && Directory.GetFiles(Path.Combine(fixture.Folder, "marks")).Length == 1);
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);

        // The first attempt got only as far as the first version.
        var file = fixture.SnapshotFiles().Single(path => path.Contains(second.Id));
        var away = Path.Combine(fixture.Root, "weg.json");
        File.Move(file, away);
        await fixture.OpenAsync();
        await fixture.Engine.DisposeAsync();
        File.Move(away, file);
        await fixture.OpenAsync();

        Assert.True((await fixture.VersionsAsync()).Single(item => item.Id == second.Id).Protected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checking_repairs_a_damaged_version_file(bool isUnreadable)
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        await fixture.SaveAsync(Files());
        var file = Assert.Single(fixture.SnapshotFiles());
        var good = await File.ReadAllBytesAsync(file);
        var bad = (byte[])good.Clone();
        bad[bad.Length / 3] ^= 1;
        await File.WriteAllBytesAsync(file, bad);
        if (isUnreadable) storage.Unreadable = Path.GetFileName(file);
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal(good, await File.ReadAllBytesAsync(file));
        Assert.Equal(SnapshotState.Ok, Assert.Single(await fixture.VersionsAsync()).State);
    }

    [Fact]
    public async Task A_version_file_that_cannot_be_read_costs_only_this_version_when_the_index_is_lost()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner) { Unreadable = storage?.Unreadable });
        var first = await fixture.SaveAsync(Files(1));
        var second = await fixture.SaveAsync(Files(2));
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        storage.Unreadable = second.Id + ".json";
        await fixture.OpenAsync();
        var states = (await fixture.VersionsAsync()).ToDictionary(item => item.Id, item => item.State);
        Assert.Equal((SnapshotState.Ok, SnapshotState.Damaged), (states[first.Id], states[second.Id]));
        AssertSame(Files(1), await fixture.ReadAsync(first.Id));

        // Another day the target delivers it after all.
        storage.Unreadable = null;
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        Assert.All(await fixture.VersionsAsync("task/a"), item => Assert.Equal(SnapshotState.Ok, item.State));
        AssertSame(Files(2), await fixture.ReadAsync(second.Id));
    }

    [Fact]
    public async Task A_pack_that_cannot_be_read_at_all_stays_where_it_is_when_the_index_is_lost()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner) { Unreadable = storage?.Unreadable });
        var version = await fixture.SaveAsync(Files());
        var pack = fixture.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        storage.Unreadable = Path.GetFileName(pack);
        await fixture.OpenAsync();
        Assert.Equal(SnapshotState.Damaged, Assert.Single(await fixture.VersionsAsync()).State);
        Assert.True(File.Exists(pack));

        storage.Unreadable = null;
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 30 });
        Assert.Equal(SnapshotState.Ok, Assert.Single(await fixture.VersionsAsync()).State);
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task Nothing_is_written_into_the_empty_folder_a_share_leaves_that_is_no_longer_mounted()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await fixture.SaveAsync(Files(1));
        var root = fixture.Engine.Location;
        Directory.Move(root, root + "-elsewhere");
        Directory.CreateDirectory(root);
        var storage = new LocalRepositoryStorage(Path.GetDirectoryName(root)!, Path.GetFileName(root));
        byte[] content = [1, 2, 3];
        var error = await Assert.ThrowsAsync<IOException>(() => storage.WriteAsync("packs/ab/x.pack", [content], ChunkId.Of(content), "trash/x", default));
        // The run waits for the share instead of ending.
        Assert.True(storage.IsTransient(error));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        Directory.Delete(root);
        Directory.Move(root + "-elsewhere", root);
        await storage.WriteAsync("packs/ab/x.pack", [content], ChunkId.Of(content), "trash/x", default);
    }

    [Fact]
    public async Task A_pack_that_was_only_partly_read_in_is_complete_again_after_a_check()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());
        var pack = fixture.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        var good = await File.ReadAllBytesAsync(pack);
        var bad = (byte[])good.Clone();
        bad.AsSpan(bad.Length / 2).Clear();
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await File.WriteAllBytesAsync(pack, bad);
        await fixture.OpenAsync();
        Assert.Equal(SnapshotState.Damaged, Assert.Single(await fixture.VersionsAsync()).State);

        // The file system of the NAS has repaired it.
        await File.WriteAllBytesAsync(pack, good);
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal(SnapshotState.Ok, Assert.Single(await fixture.VersionsAsync()).State);
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task Space_can_be_freed_at_a_full_target()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var kept = new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(100_000, 1) };
        var all = new Dictionary<string, byte[]>(kept) { ["b.bin"] = RepositoryFixture.Random(200_000, 2), ["c.bin"] = RepositoryFixture.Random(200_000, 3) };
        var first = await fixture.SaveAsync(all, group: "task/a");
        var second = await fixture.SaveAsync(kept, group: "task/b");
        await DeleteAsync(fixture, first.Id);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        storage.Space = new StorageSpace(5L << 30, 100L << 30); // just what MatBu itself leaves free
        var result = await fixture.MaintainAsync(new MaintenanceRequest { FreeNow = true });
        Assert.Empty(result.Messages);
        Assert.True(fixture.PackFiles().Sum(path => new FileInfo(path).Length) < 200_000);
        AssertSame(kept, await fixture.ReadAsync(second.Id));
    }

    [Fact]
    public async Task Packs_that_went_into_the_folder_below_a_lost_mount_do_not_count_as_present()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var mount = Path.Combine(fixture.Target, "MatBu");
        var away = Path.Combine(fixture.Root, "weg");
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "lauf" }, default))
        {
            Directory.Move(mount, away);
            await Assert.ThrowsAnyAsync<IOException>(() => RepositoryFixture.SaveAsync(session, Files(), "task/a", "lauf"));
        }
        if (Directory.Exists(mount)) Directory.Delete(mount, recursive: true);
        Directory.Move(away, mount);

        // The run is repeated, as the executor does it.
        SnapshotInfo? version = null;
        for (var attempt = 0; attempt < 3 && version is null; attempt++)
            try { version = await fixture.SaveAsync(Files(), run: "lauf"); }
            catch (RepositoryDamagedException) { }
        AssertSame(Files(), await fixture.ReadAsync(version!.Id));
    }

    [Fact]
    public async Task A_MatBu_that_lost_the_repository_does_not_bring_deleted_versions_back()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());
        var first = fixture.Engine;
        try
        {
            await fixture.OpenAsync("instance-b", takeOver: true, dataFolder: Path.Combine(fixture.Root, "data-b"));
            await DeleteAsync(fixture, version.Id);
            Assert.Empty(fixture.SnapshotFiles());
            fixture.Clock.Advance(TimeSpan.FromHours(2));
            await using (await first.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) { }
            Assert.Empty(fixture.SnapshotFiles());
        }
        finally { await first.DisposeAsync(); }
    }

    [Fact]
    public void A_version_that_is_damaged_in_the_copy_is_copied_again()
    {
        var now = new DateTimeOffset(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);
        var version = new SnapshotInfo { Id = new string('a', 32), Group = "task/a", RunId = "r", CreatedUtc = now.AddDays(-1) };
        Assert.Empty(RepositoryCopier.Select([version], [version], [], new RetentionRule(30, 1), now));
        Assert.Equal([version.Id], RepositoryCopier.Select([version], [version with { State = SnapshotState.Damaged }], [], new RetentionRule(30, 1), now).Select(item => item.Id));
    }

    [Fact]
    public async Task Whoever_backs_up_or_restores_sees_only_what_belongs_to_that()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var own = await fixture.SaveAsync(Files(1), group: "task/a");
        var foreign = await fixture.SaveAsync(Files(2), group: "task/b");
        var requests = new[]
        {
            new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "neu" },
            new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = own.Id }
        };
        foreach (var request in requests)
        {
            await using var session = await fixture.Engine.OpenSessionAsync(request, default);
            Assert.Equal(own.Id, Assert.Single(await session.ListSnapshotsAsync(null, default)).Id);
            Assert.Empty(await session.ListSnapshotsAsync("task/b", default));
            Assert.Null(await session.GetSnapshotAsync(foreign.Id, default));
            Assert.NotNull(await session.GetSnapshotAsync(own.Id, default));
        }
    }

    [Fact]
    public async Task Whoever_backs_up_cannot_replace_the_version_of_another_job()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var foreign = await fixture.SaveAsync(Files(), group: "task/b");
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "neu" }, default))
        {
            var added = await session.CommitAsync(new SnapshotDocument { Id = foreign.Id, Group = "task/a", Imported = true, CreatedUtc = DateTimeOffset.UnixEpoch }, default);
            Assert.NotEqual(foreign.Id, added.Id);
            Assert.True(added.CreatedUtc >= foreign.CreatedUtc);
        }
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "kopie", IsCopy = true }, default))
            await Assert.ThrowsAsync<RepositoryException>(() => session.CommitAsync(new SnapshotDocument { Id = foreign.Id, Group = "task/a", Imported = true }, default));
        AssertSame(Files(), await fixture.ReadAsync(foreign.Id));

        // Not even a second file with the same id, however it got there, may lock the repository.
        var file = fixture.SnapshotFiles().Single(path => path.Contains(foreign.Id));
        File.Copy(file, Path.Combine(Path.GetDirectoryName(file)!, "20300101T000000Z-" + foreign.Id + ".json"));
        await fixture.ReopenAsync();
        AssertSame(Files(), await fixture.ReadAsync(foreign.Id));
    }

    private static async Task DeleteAsync(RepositoryFixture fixture, string snapshotId)
    {
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        await session.DeleteSnapshotsAsync([snapshotId], default);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(25);
        Assert.True(condition());
    }
}
