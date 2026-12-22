using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>
/// A pack is named after its content. The same blocks, sent again while cleanup removes the old pack, therefore make a file with the same name: it must not be
/// taken for the old one.
/// </summary>
public sealed class RepositoryPackRaceTests
{
    [Fact]
    public async Task Blocks_that_are_sent_again_while_cleanup_removes_their_old_pack_stay()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var content = RepositoryFixture.Random(100_000, 1);
        await DeleteAsync(fixture, [await fixture.SaveAsync(new Dictionary<string, byte[]> { ["alt.bin"] = content })]);
        fixture.Clock.Advance(TimeSpan.FromDays(20));

        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/b", RunId = "run-1" }, default);
        Task<SnapshotInfo>? saving = null;
        storage.BeforeMove = async path =>
        {
            if (saving is not null || !path.StartsWith("packs/", StringComparison.Ordinal)) return;
            // The index has forgotten the pack, its file is still there. Up to the commit, which waits for the end of the cleanup.
            saving = RepositoryFixture.SaveAsync(session, new Dictionary<string, byte[]> { ["neu.bin"] = content }, "task/b", "run-1");
            await Task.WhenAny(saving, Task.Delay(300));
        };
        Assert.Equal(2, (await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true })).RemovedPacks);
        var version = await saving!;
        Assert.Equal(content, (await fixture.ReadAsync(version.Id))["neu.bin"]);
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Fact]
    public async Task A_damaged_pack_that_is_healed_while_cleanup_is_running_stays()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var versions = new List<SnapshotInfo>();
        // Cleanup works in portions of 64 packs; each version has two.
        for (var number = 0; number < 40; number++) versions.Add(await fixture.SaveAsync(new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(1000, number) }, "task/" + number));
        await DeleteAsync(fixture, versions);
        var last = ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(1000, 39));
        var file = fixture.PackFiles().Single(path => File.ReadAllBytes(path).AsSpan().IndexOf(last.Data.Span) >= 0);
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^40] ^= 1;
        await File.WriteAllBytesAsync(file, bytes);
        Assert.Equal(1, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
        fixture.Clock.Advance(TimeSpan.FromDays(20));

        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/b", RunId = "run-1" }, default);
        var isHealed = false;
        storage.BeforeMove = async path =>
        {
            if (isHealed || !path.StartsWith("packs/", StringComparison.Ordinal)) return;
            isHealed = true;
            Assert.True((await session.MissingAsync([last.Id], default))[0]);
            await session.PutAsync([last], default);
            await session.FlushAsync(default);
        };
        await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });
        Assert.True(isHealed);
        Assert.False((await session.MissingAsync([last.Id], default))[0]);
        Assert.Equal(last.Data.ToArray(), (await session.ReadAsync([last.Id], default))[0].Data.ToArray());
    }

    [Fact]
    public void A_pack_that_is_replaced_by_itself_is_still_known_after_a_restart()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matbu-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            var chunk = ChunkId.Of("Block"u8);
            var pack = ChunkId.Of("Pack"u8);
            IReadOnlyList<PackEntry> entries = [new PackEntry(chunk, 16, 5, 5, ChunkEncoding.Raw)];
            using (var index = new RepositoryIndex(Path.Combine(folder, "index.db")))
            {
                var no = index.AddPack(pack, ChunkKind.Data, 100, entries, DateTimeOffset.UnixEpoch).No;
                // All of its blocks are needed: written anew it is the same file.
                index.ReplacePacks([(pack, ChunkKind.Data, 100, entries)], [no], DateTimeOffset.UnixEpoch);
                Assert.NotNull(index.Find(chunk));
            }
            using (var index = new RepositoryIndex(Path.Combine(folder, "index.db"))) Assert.NotNull(index.Find(chunk));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task DeleteAsync(RepositoryFixture fixture, IReadOnlyList<SnapshotInfo> versions)
    {
        await using var manager = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        Assert.Equal(versions.Count, await manager.DeleteSnapshotsAsync([.. versions.Select(version => version.Id)], default));
    }
}
