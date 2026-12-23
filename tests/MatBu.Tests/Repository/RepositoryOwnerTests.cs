using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>People who back up their own computer into one repository: nobody reads, or even learns about, what belongs to somebody else.</summary>
public sealed class RepositoryOwnerTests
{
    private const int MiB = 1024 * 1024;
    private const string Anna = "person-anna";
    private const string Ben = "person-ben";

    private static Dictionary<string, byte[]> Files(params int[] seeds) => seeds.ToDictionary(seed => $"datei-{seed}.bin", seed => RepositoryFixture.Random(MiB, seed));

    private static Task<IRepositorySession> BackupAsync(RepositoryFixture fixture, string owner, string run, string computer = "pc", long limit = 0) =>
        fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = $"desktop/{owner}-{computer}", RunId = run, Owner = owner, OwnerLimit = limit }, default);

    private static async Task<SnapshotInfo> SaveAsync(RepositoryFixture fixture, string owner, IReadOnlyDictionary<string, byte[]> files, string computer = "pc", long limit = 0)
    {
        var run = Guid.NewGuid().ToString("N");
        await using var session = await BackupAsync(fixture, owner, run, computer, limit);
        return await RepositoryFixture.SaveAsync(session, files, $"desktop/{owner}-{computer}", run);
    }

    private static Task<IRepositorySession> ReadAsync(RepositoryFixture fixture, string owner) =>
        fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, Owner = owner }, default);

    private static async Task<long> UsedAsync(RepositoryFixture fixture, string owner)
    {
        await using var session = await ReadAsync(fixture, owner);
        return session.Info.OwnerBytes;
    }

    private static ChunkId FirstBlock(byte[] content) => ChunkId.Of(RepositoryFixture.Cut(content).First().Span);

    private static MaintenanceRequest Keep(string group, int days = 30) => new() { Retention = new Dictionary<string, RetentionRule> { [group] = new(days, 1) } };

    [Fact]
    public async Task Nobody_hears_of_or_reads_a_block_of_somebody_else()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var files = Files(1);
        var version = await SaveAsync(fixture, Anna, files);
        Assert.Equal(Anna, version.Owner);
        var block = FirstBlock(files["datei-1.bin"]);

        await using (var ben = await BackupAsync(fixture, Ben, "run"))
        {
            Assert.True((await ben.MissingAsync([block], default))[0]);
            var known = await Assert.ThrowsAsync<RepositoryException>(() => ben.ReadAsync([block], default));
            var unknown = await Assert.ThrowsAsync<RepositoryException>(() => ben.ReadAsync([ChunkId.Of("gibt es nicht"u8)], default));
            Assert.Equal(unknown.Message, known.Message);
            Assert.Null(await ben.GetSnapshotAsync(version.Id, default));
            Assert.Empty(await ben.ListSnapshotsAsync(null, default));
        }

        await using var anna = await ReadAsync(fixture, Anna);
        Assert.Single(await anna.ReadAsync([block], default));
        Assert.Equal(version.Id, Assert.Single(await anna.ListSnapshotsAsync(null, default)).Id);
        Assert.Equal(files["datei-1.bin"], (await fixture.ReadAsync(version.Id))["datei-1.bin"]);
    }

    [Fact]
    public async Task The_same_file_of_two_people_is_stored_once_and_nobody_can_tell()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await SaveAsync(fixture, Anna, Files(1));
        var packs = fixture.PackFiles().Length;
        var block = RepositoryFixture.Cut(Files(1)["datei-1.bin"]).First();
        var chunk = ChunkCodec.Encode(ChunkId.Of(block.Span), ChunkKind.Data, block);

        await using (var ben = await BackupAsync(fixture, Ben, "run"))
        {
            Assert.Equal(chunk.Data.Length, await ben.PutAsync([chunk], default));
            Assert.Equal(0, await ben.PutAsync([chunk], default));
            Assert.False((await ben.MissingAsync([chunk.Id], default))[0]);
        }
        var version = await SaveAsync(fixture, Ben, Files(1));

        Assert.Equal(packs, fixture.PackFiles().Length);
        Assert.Equal(await UsedAsync(fixture, Anna), await UsedAsync(fixture, Ben));
        Assert.Equal(Files(1)["datei-1.bin"], (await fixture.ReadAsync(version.Id))["datei-1.bin"]);
    }

    [Fact]
    public async Task A_version_cannot_take_over_blocks_whose_hash_somebody_only_knows()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await SaveAsync(fixture, Anna, Files(1));
        await using var manage = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        var manifest = (await manage.GetSnapshotAsync(version.Id, default))!.Manifest;

        await using var ben = await BackupAsync(fixture, Ben, "run");
        // Named directly in the version, and in a manifest of his own.
        await Assert.ThrowsAsync<RepositoryDamagedException>(() => ben.CommitAsync(new SnapshotDocument { Group = $"desktop/{Ben}-pc", RunId = "run", Manifest = manifest }, default));
        var writer = new ManifestWriter(async (chunk, token) => await ben.PutAsync([chunk], token));
        var content = Files(1)["datei-1.bin"];
        await writer.AddAsync(new ManifestEntry { Name = "geraten.bin", Size = content.Length, Content = [.. RepositoryFixture.Cut(content).Select(part => new ChunkRef(ChunkId.Of(part.Span), part.Length))] }, default);
        await writer.FinishAsync(default);
        await Assert.ThrowsAsync<RepositoryDamagedException>(() => ben.CommitAsync(new SnapshotDocument { Group = $"desktop/{Ben}-pc", RunId = "run", Manifest = writer.Finished }, default));
        Assert.Single(await fixture.VersionsAsync());
    }

    [Fact]
    public async Task The_computer_does_not_say_whose_its_version_is_and_does_not_get_into_the_group_of_somebody_else()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await using (var ben = await BackupAsync(fixture, Ben, "run"))
        {
            var writer = new ManifestWriter(async (chunk, token) => await ben.PutAsync([chunk], token));
            await writer.FinishAsync(default);
            var version = await ben.CommitAsync(new SnapshotDocument { Group = $"desktop/{Ben}-pc", RunId = "run", Owner = Anna, Manifest = writer.Finished }, default);
            Assert.Equal(Ben, version.Owner);

            await Assert.ThrowsAsync<RepositoryException>(() => ben.GetStatusAsync(default));
            await Assert.ThrowsAsync<RepositoryException>(() => ben.ListDeletedSnapshotsAsync(default));
            await Assert.ThrowsAsync<RepositoryException>(() => ben.DeleteSnapshotsAsync([version.Id], default));
            await Assert.ThrowsAsync<RepositoryException>(() => ben.MarkSnapshotAsync(version.Id, "meins", true, default));
            await Assert.ThrowsAsync<RepositoryException>(() => ben.MaintainAsync(new MaintenanceRequest { Cleanup = true }, default));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage, Owner = Ben }, default));
        await Assert.ThrowsAsync<RepositoryException>(() => fixture.Engine.OpenSessionAsync(
            new SessionRequest { Purpose = SessionPurpose.Backup, Group = $"desktop/{Ben}-pc", RunId = "andere", Owner = Anna }, default));
    }

    [Fact]
    public async Task A_full_limit_stops_the_run_and_leaves_what_is_there()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await SaveAsync(fixture, Anna, Files(1, 2), limit: 3 * MiB);
        var used = await UsedAsync(fixture, Anna);
        Assert.InRange(used, 2 * MiB, 2 * MiB + 100_000);

        // The limit is that of the person, so the second computer has only what the first one left.
        await Assert.ThrowsAsync<RepositoryLimitException>(() => SaveAsync(fixture, Anna, Files(3, 4), "laptop", 3 * MiB));
        Assert.True(await UsedAsync(fixture, Anna) <= 3 * MiB);
        Assert.Equal(version.Id, Assert.Single(await fixture.VersionsAsync()).Id);
        // What she has already still goes, and somebody else is not concerned.
        await SaveAsync(fixture, Anna, Files(1), limit: 3 * MiB);
        await SaveAsync(fixture, Ben, Files(3, 4), limit: 3 * MiB);

        var wire = RepositoryWire.EncodeError(new RepositoryLimitException("voll"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "put");
        Assert.IsType<RepositoryLimitException>(RepositoryWire.DecodeError(wire));
    }

    [Fact]
    public async Task Deleted_versions_give_their_room_back_but_not_what_a_run_relies_on()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await SaveAsync(fixture, Anna, Files(1, 2));
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        await SaveAsync(fixture, Anna, Files(2, 3));
        await SaveAsync(fixture, Ben, Files(1));
        var before = await UsedAsync(fixture, Anna);
        Assert.InRange(before, 3 * MiB, 4 * MiB);

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await using (var run = await BackupAsync(fixture, Anna, "läuft"))
        {
            // Asked for just now: the run counts on it, although its last version goes.
            Assert.False((await run.MissingAsync([FirstBlock(Files(1)["datei-1.bin"])], default))[0]);
            Assert.Equal(1, (await fixture.MaintainAsync(Keep($"desktop/{Anna}-pc"))).DeletedVersions);
            Assert.False((await run.MissingAsync([FirstBlock(Files(1)["datei-1.bin"])], default))[0]);
            await RepositoryFixture.SaveAsync(run, Files(3), $"desktop/{Anna}-pc", "läuft");
        }

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await fixture.MaintainAsync(new MaintenanceRequest());
        Assert.InRange(await UsedAsync(fixture, Anna), 2 * MiB, 2 * MiB + 100_000);
        Assert.InRange(await UsedAsync(fixture, Ben), MiB, MiB + 100_000);
        await using var anna = await BackupAsync(fixture, Anna, "neu");
        Assert.True((await anna.MissingAsync([FirstBlock(Files(1)["datei-1.bin"])], default))[0]);
    }

    [Fact]
    public async Task An_index_that_is_made_anew_knows_the_owners_again()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await SaveAsync(fixture, Anna, Files(1));
        await SaveAsync(fixture, Ben, Files(2));
        var used = await UsedAsync(fixture, Anna);
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();

        Assert.Equal(used, await UsedAsync(fixture, Anna));
        await using var anna = await BackupAsync(fixture, Anna, "run");
        var missing = await anna.MissingAsync([FirstBlock(Files(1)["datei-1.bin"]), FirstBlock(Files(2)["datei-2.bin"])], default);
        Assert.True(missing is [false, true]);
    }
}
