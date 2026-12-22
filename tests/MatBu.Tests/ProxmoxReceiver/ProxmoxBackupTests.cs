using System.Net;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;

namespace MatBu.Tests.ProxmoxReceiver;

/// <summary>Backups and restores with a client that speaks the protocol of Proxmox over a real connection.</summary>
public sealed class ProxmoxBackupTests
{
    private const int MiB = 1024 * 1024;
    private const int Block = ProxmoxTestClient.BlockLength;

    /// <summary>Random blocks, zeros in between, and an end that does not fill its block.</summary>
    private static byte[] Disk(int seed = 1)
    {
        var disk = new byte[6 * Block + 3 * 512];
        RepositoryFixture.Random(2 * Block, seed).CopyTo(disk, 0);
        RepositoryFixture.Random(Block + 100, seed + 1).CopyTo(disk, 4 * Block);
        RepositoryFixture.Random(512, seed + 2).CopyTo(disk, disk.Length - 512);
        return disk;
    }

    private static async Task<byte[]> RestoreAsync(ReceiverFixture fixture, long time, string name = "drive-scsi0.img.fidx", string id = "100", string type = "vm")
    {
        await using var reader = await fixture.ReadAsync(time, id, type);
        return await reader.RestoreAsync(name);
    }

    private static void AssertSame(byte[] expected, byte[] actual, string what = "") => Assert.True(expected.AsSpan().SequenceEqual(actual), "other content " + what);

    [Fact]
    public async Task A_disk_comes_back_as_it_was_and_the_second_backup_sends_only_what_changed()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var first = Disk();
        var (time1, sent1) = await fixture.SaveDiskAsync(first);
        // Two random blocks, one of zeros, two that are partly random, and the short end; the zeros are sent once.
        Assert.Equal(5 * Block + 3 * 512, sent1);

        var second = first.ToArray();
        second[3 * Block + 7] = 1;
        var (time2, sent2) = await fixture.SaveDiskAsync(second, reuse: true);
        Assert.Equal(Block, sent2);

        var (time3, sent3) = await fixture.SaveDiskAsync(second, reuse: true);
        Assert.Equal(0, sent3);

        AssertSame(first, await RestoreAsync(fixture, time1));
        AssertSame(second, await RestoreAsync(fixture, time2));
        AssertSame(second, await RestoreAsync(fixture, time3));

        var versions = await fixture.Repository.VersionsAsync("pve/store1/vm/100");
        Assert.Equal([time3, time2, time1], versions.Select(version => version.BackupTime));
        Assert.All(versions, version => Assert.Equal((ReceiverFixture.TokenId, "vm/100", SnapshotDocument.ProxmoxKind), (version.TokenId, version.Name, version.Kind)));
        Assert.All(versions, version => Assert.InRange(version.Stats.Bytes, first.Length, first.Length + 2000));
        Assert.InRange(versions[1].Stats.ReadBytes, Block, Block + 2000);
        Assert.InRange(versions[1].Stats.NewBytes, Block, Block + 2000);
        Assert.InRange(versions[0].Stats.NewBytes, 0, 2000);
        for (var count = 0; count < 3; count++)
        {
            var report = await fixture.NextReportAsync();
            Assert.Equal(("store1", "vm/100", null), (report.Datastore, report.Guest, report.Error));
            Assert.Equal(versions[2 - count].Id, report.Snapshot!.Id);
        }
        // A guest stands still while its backup begins: nothing may look at the target then.
        Assert.All(fixture.Opened, request => Assert.True(request.Quick));
    }

    [Fact]
    public async Task Without_a_dirty_bitmap_known_blocks_are_only_named()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = Disk();
        await fixture.SaveDiskAsync(disk);
        disk[Block] ^= 1;
        var (time, sent) = await fixture.SaveDiskAsync(disk, reuse: false);
        Assert.Equal(Block, sent);
        AssertSame(disk, await RestoreAsync(fixture, time));
    }

    [Fact]
    public async Task The_index_of_the_last_version_is_the_same_file_every_time()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var (time, _) = await fixture.SaveDiskAsync(Disk());
        fixture.Repository.Clock.Advance(TimeSpan.FromHours(1));
        await using var reader = await fixture.ReadAsync(time);
        await using var backup = await fixture.BackupAsync();
        Assert.Equal(time, await backup.PreviousTimeAsync());
        foreach (var name in new[] { "drive-scsi0.img.fidx", "qemu-server.conf.blob", "index.json.blob" })
            Assert.Equal(await reader.DownloadAsync(name), await backup.PreviousAsync(name));
        Assert.Equal("name: vm100\n"u8.ToArray(), ProxmoxTestClient.Unpack(await backup.PreviousAsync("qemu-server.conf.blob")));
        Assert.Contains("\"backup-id\":\"100\"", System.Text.Encoding.UTF8.GetString(ProxmoxTestClient.Unpack(await backup.PreviousAsync("index.json.blob"))));
        await Assert.ThrowsAsync<RefusedException>(() => backup.PreviousAsync("drive-scsi1.img.fidx"));
    }

    private sealed class CountingSession(IRepositorySession inner, Action read) : ForwardingSession(inner)
    {
        public override Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
        {
            read();
            return base.ReadAsync(ids, cancellationToken);
        }
    }

    [Fact]
    public async Task With_a_repository_far_away_the_last_version_comes_from_this_computer()
    {
        var folder = Directory.CreateTempSubdirectory("mbpve-").FullName;
        try
        {
            await using var fixture = await ReceiverFixture.CreateAsync(options => options with { CacheFolder = folder });
            var reads = 0;
            fixture.Wrap = (session, _) => new CountingSession(session, () => Interlocked.Increment(ref reads));
            await fixture.SaveDiskAsync(Disk());
            await using var client = await fixture.BackupAsync(time: fixture.Now + 60);
            foreach (var name in new[] { "drive-scsi0.img.fidx", "qemu-server.conf.blob", "index.json.blob" }) await client.PreviousAsync(name);
            Assert.Equal(0, reads);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task A_container_archive_with_blocks_of_any_length_comes_back()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var random = new Random(5);
        // More than one list of blocks, and one block as large as the protocol allows.
        var blocks = Enumerable.Range(0, 4500).Select(index => RepositoryFixture.Random(random.Next(1, 300), index)).ToList();
        blocks[70] = new byte[16 * MiB];
        blocks[71] = RepositoryFixture.Random(5 * MiB, 71);
        var time1 = fixture.Now;
        await using (var client = await fixture.BackupAsync("200", "ct"))
        {
            Assert.Null(await client.PreviousTimeAsync());
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RefusedException>(() => client.PreviousAsync("index.json.blob"))).Status);
            await client.SendArchiveAsync("root.pxar.didx", blocks);
            await client.SendFileAsync("pct.conf.blob", "arch: amd64"u8.ToArray());
            await client.FinishAsync();
        }
        AssertSame([.. blocks.SelectMany(block => block)], await RestoreAsync(fixture, time1, "root.pxar.didx", "200", "ct"));

        // A file in the middle has changed; the rest is known from the last version.
        blocks[2000] = "neu"u8.ToArray();
        fixture.Repository.Clock.Advance(TimeSpan.FromDays(1));
        var time2 = fixture.Now;
        await using (var client = await fixture.BackupAsync("200", "ct"))
        {
            Assert.Equal(3, await client.SendArchiveAsync("root.pxar.didx", blocks, await client.PreviousAsync("root.pxar.didx")));
            await client.FinishAsync();
        }
        AssertSame([.. blocks.SelectMany(block => block)], await RestoreAsync(fixture, time2, "root.pxar.didx", "200", "ct"));
    }

    [Fact]
    public async Task A_large_configuration_archive_is_cut_into_pieces()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var content = RepositoryFixture.Random(9 * MiB, 3);
        var time = fixture.Now;
        await using (var client = await fixture.BackupAsync("server", "host"))
        {
            await client.SendFileAsync("etc.conf.blob", content);
            await client.FinishAsync();
        }
        await using var reader = await fixture.ReadAsync(time, "server", "host");
        AssertSame(content, ProxmoxTestClient.Unpack(await reader.DownloadAsync("etc.conf.blob")));
    }

    [Fact]
    public async Task A_disk_whose_size_is_only_known_at_the_end_is_accepted()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = RepositoryFixture.Random(Block + 1000, 8);
        var time = fixture.Now;
        await using (var client = await fixture.BackupAsync())
        {
            var writer = await client.CreateFixedAsync("pipe.img.fidx", null);
            byte[][] blocks = [disk[..Block], disk[Block..]];
            foreach (var block in blocks) await client.SendBlockAsync("fixed", writer, block);
            await client.AppendAsync("fixed", writer, (ProxmoxTestClient.Hex(blocks[0]), 0), (ProxmoxTestClient.Hex(blocks[1]), Block));
            var checksum = ProxmoxTestClient.Hex([.. blocks.SelectMany(block => Convert.FromHexString(ProxmoxTestClient.Hex(block)))]);
            await client.CloseAsync("fixed", writer, 2, disk.Length, checksum);
            client.AddFile("pipe.img.fidx", disk.Length, checksum);
            await client.FinishAsync();
        }
        AssertSame(disk, await RestoreAsync(fixture, time, "pipe.img.fidx"));
    }

    [Fact]
    public async Task Six_guests_at_once_with_little_memory_all_succeed()
    {
        // Less memory than a single session wants at a time, and random blocks: each one is as long as the window of a stream could be.
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { MemoryLimit = 16 * MiB });
        var time = fixture.Now;
        await Parallel.ForEachAsync(Enumerable.Range(1, 6), new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (guest, _) =>
        {
            var disk = RepositoryFixture.Random(9 * Block, guest);
            await using var client = await fixture.BackupAsync(guest.ToString(), time: time);
            await client.SendFileAsync("qemu-server.conf.blob", "x"u8.ToArray());
            await client.SendDiskAsync("drive-scsi0.img.fidx", disk);
            await client.FinishAsync();
        });
        foreach (var guest in Enumerable.Range(1, 6))
            AssertSame(RepositoryFixture.Random(9 * Block, guest), await RestoreAsync(fixture, time, id: guest.ToString()), $"guest {guest}");
        Assert.Equal(6, fixture.Reports.Count(report => report.Snapshot is not null));
    }

    [Fact]
    public async Task A_hundred_blocks_at_once_with_memory_for_one_do_not_lock_each_other_out()
    {
        // The blocks that wait keep what has arrived of them. If that fills the window of the connection, the one block that may go on gets no more data.
        await using var fixture = await ReceiverFixture.CreateAsync(options => options with { MemoryLimit = 8 * MiB });
        await using var client = await fixture.BackupAsync();
        var writer = await client.CreateFixedAsync("disk.fidx", 200L * Block);
        var block = RepositoryFixture.Random(Block, 1);
        var (blob, digest) = (ProxmoxTestClient.Blob(block), ProxmoxTestClient.Hex(block));
        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => client.SendBlockAsync("fixed", writer, block, blob, digest))).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_damaged_last_version_is_not_offered_and_the_next_backup_heals_the_repository()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = Disk();
        await fixture.SaveDiskAsync(disk);
        var pack = fixture.Repository.PackFiles().MaxBy(path => new FileInfo(path).Length)!;
        await using (var file = File.OpenWrite(pack))
        {
            file.Position = file.Length / 2;
            file.WriteByte(1);
            file.WriteByte(2);
        }
        await fixture.Repository.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });

        fixture.Repository.Clock.Advance(TimeSpan.FromHours(1));
        await using (var client = await fixture.BackupAsync()) Assert.Null(await client.PreviousTimeAsync());
        await fixture.WaitForEndAsync();
        var (time, _) = await fixture.SaveDiskAsync(disk);
        AssertSame(disk, await RestoreAsync(fixture, time));
    }

    [Fact]
    public async Task A_reader_gets_only_blocks_of_what_it_has_opened_and_keeps_its_version()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = Disk();
        var (time, _) = await fixture.SaveDiskAsync(disk);
        var digest = ProxmoxTestClient.Hex(disk[..Block]);
        await using (var reader = await fixture.ReadAsync(time))
        {
            await Assert.ThrowsAsync<RefusedException>(() => reader.BlockAsync(digest));
            await reader.DownloadAsync("drive-scsi0.img.fidx");
            AssertSame(disk[..Block], await reader.BlockAsync(digest));
            await Assert.ThrowsAsync<RefusedException>(() => reader.BlockAsync(new string('a', 64)));
            Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<RefusedException>(() => reader.DownloadAsync("drive-scsi9.img.fidx"))).Status);
            Assert.Equal(MiB, (await reader.SendAsync(HttpMethod.Get, "/speedtest")).Length);

            var version = Assert.Single(await fixture.Repository.VersionsAsync());
            await using var manage = await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
            await Assert.ThrowsAsync<RepositoryException>(() => manage.DeleteSnapshotsAsync([version.Id], default));
        }
        await Assert.ThrowsAsync<RefusedException>(() => fixture.ReadAsync(time + 1));
    }

    [Fact]
    public async Task A_block_that_is_damaged_at_the_target_is_an_error_in_the_restore()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        var disk = Disk();
        var (time, _) = await fixture.SaveDiskAsync(disk);
        await using (var file = File.OpenWrite(fixture.Repository.PackFiles().MaxBy(path => new FileInfo(path).Length)!))
        {
            file.Position = 2 * MiB;
            file.WriteByte(1);
            file.WriteByte(2);
        }
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => RestoreAsync(fixture, time));
        Assert.Contains("beschädigt", refused.ToString());
    }

    [Fact]
    public async Task A_speed_test_stores_nothing()
    {
        await using var fixture = await ReceiverFixture.CreateAsync();
        await using (var client = await fixture.BackupAsync("benchmark", "host", more: "&benchmark=true"))
        {
            for (var count = 0; count < 3; count++) await client.SendAsync(HttpMethod.Post, "/speedtest", new byte[4 * MiB]);
            await Assert.ThrowsAsync<RefusedException>(() => client.CommitAsync());
        }
        await fixture.WaitForEndAsync();
        Assert.Empty(fixture.Reports);
        Assert.Empty(fixture.Opened);
        Assert.Empty(fixture.Repository.PackFiles());
    }
}
