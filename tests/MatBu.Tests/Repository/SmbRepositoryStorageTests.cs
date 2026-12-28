using System.Diagnostics;
using MatBu.Services;
using MatBu.Services.Repository;
using Xunit.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>The rules of <see cref="IRepositoryStorage"/> on a share: in memory, and on the real one of the CI.</summary>
public sealed class SmbRepositoryStorageTests
{
    private const int KiB = 1024;
    private const string Trash = "trash/20261222/alt.damaged";

    /// <summary>Pieces as uneven as those of a pack.</summary>
    private static ReadOnlyMemory<byte>[] Pieces(byte[] content)
    {
        var pieces = new List<ReadOnlyMemory<byte>>();
        for (int start = 0, length = 16; start < content.Length; start += length, length = pieces.Count % 2 == 0 ? 48 : 70_001) pieces.Add(content.AsMemory(start, Math.Min(length, content.Length - start)));
        return [.. pieces, ReadOnlyMemory<byte>.Empty];
    }

    private static Task WriteAsync(IRepositoryStorage storage, string path, byte[] content, string replacedTo = Trash) =>
        storage.WriteAsync(path, Pieces(content), ChunkId.Of(content), replacedTo, default);

    /// <summary>The first file lies in the folder itself, as in a real repository: only that one may create the folder.</summary>
    private static async Task<SmbTestShare> CreateAsync(bool isReal, string folder = @"Ordner ä\tief")
    {
        var share = new SmbTestShare(isReal, folder);
        await WriteAsync(share.Storage, "repository.json", "{}"u8.ToArray());
        return share;
    }

    private static async Task<byte[]> ReadAsync(IRepositoryStorage storage, string path) => await storage.ReadFileAsync(path, 100_000 * KiB, default) ?? throw new FileNotFoundException(path);
    private static async Task AssertContentAsync(byte[] content, IRepositoryStorage storage, string path, string where = "") => Assert.True((await ReadAsync(storage, path)).AsSpan().SequenceEqual(content), path + " " + where);
    private static async Task<string[]> NamesAsync(IRepositoryStorage storage, string folder) => [.. (await storage.ListAsync(folder, default)).Select(entry => entry.Name).Order(StringComparer.Ordinal)];

    [Theory, Shares, RealShare]
    public async Task Files_are_written_listed_read_moved_and_deleted(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        var storage = share.Storage;
        Assert.EndsWith(@"\Ordner ä\tief\MatBu\repository", storage.Location);
        Assert.DoesNotContain(share.Credential.Password, storage.Location);
        Assert.False(await storage.TargetExistsAsync(default));
        Assert.Empty(await storage.ListAsync("packs", default));
        Assert.Null(await storage.ReadFileAsync("repository.json", 100, default));
        Assert.Null(await storage.HashAsync("repository.json", default));
        Assert.False(await storage.MoveAsync("repository.json", "x/y", default));
        await storage.DeleteFileAsync("packs/ab/x.pack", default);
        await storage.DeleteFolderAsync("packs/ab", default);

        await WriteAsync(storage, "repository.json", "{}"u8.ToArray());
        Assert.True(await storage.TargetExistsAsync(default));
        var content = RepositoryFixture.Random(700 * KiB, 1);
        await WriteAsync(storage, "packs/ab/x.pack", content);
        await WriteAsync(storage, "packs/cd/leer", []);
        Assert.Equal([new StorageEntry("x.pack", content.Length, false)], await storage.ListAsync("packs/ab", default));
        Assert.Equal([new StorageEntry("ab", 0, true), new StorageEntry("cd", 0, true)], (await storage.ListAsync("packs", default)).OrderBy(entry => entry.Name));
        Assert.Equal(["incoming", "packs", "repository.json"], await NamesAsync(storage, ""));
        Assert.Empty(await storage.ListAsync("incoming", default));

        Assert.Equal(content, await ReadAsync(storage, "packs/ab/x.pack"));
        Assert.Empty(await ReadAsync(storage, "packs/cd/leer"));
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.ReadFileAsync("packs/ab/x.pack", content.Length - 1, default));
        Assert.Equal((content.Length, ChunkId.Of(content)), await storage.HashAsync("packs/ab/x.pack", default));
        Assert.Equal((0L, ChunkId.Of([])), await storage.HashAsync("packs/cd/leer", default));
        var range = new byte[300 * KiB];
        await storage.ReadRangeAsync("packs/ab/x.pack", 400 * KiB, range, default);
        Assert.Equal(content[(400 * KiB)..], range);
        await Assert.ThrowsAsync<EndOfStreamException>(() => storage.ReadRangeAsync("packs/ab/x.pack", 400 * KiB + 1, range, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.ReadRangeAsync("packs/ab/y.pack", 0, range, default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.ReadRangeAsync("packs/ef/y.pack", 0, range, default));

        // A name that is taken is never overwritten: the second file gets one of its own.
        await WriteAsync(storage, "packs/ab/z.pack", [1]);
        Assert.True(await storage.MoveAsync("packs/ab/z.pack", "trash/20261222/x.pack", default));
        Assert.True(await storage.MoveAsync("packs/ab/x.pack", "trash/20261222/x.pack", default));
        var trashed = await storage.ListAsync("trash/20261222", default);
        Assert.Equal([1L, content.Length], trashed.Select(entry => entry.Length).Order());
        Assert.All(trashed, entry => Assert.StartsWith("x.pack", entry.Name));

        await storage.DeleteFolderAsync("trash/20261222", default);
        Assert.Equal(2, (await storage.ListAsync("trash/20261222", default)).Count);
        foreach (var entry in trashed) await storage.DeleteFileAsync("trash/20261222/" + entry.Name, default);
        await storage.DeleteFolderAsync("trash/20261222", default);
        Assert.Empty(await storage.ListAsync("trash", default));
        // The folder was known to exist until a moment ago.
        Assert.True(await storage.MoveAsync("packs/cd/leer", "trash/20261222/leer", default));

        Assert.Equal(0, storage.ConnectionLosses);
        foreach (var path in new[] { "", "../x", "a//b", "/a", "a/", @"a\..\b", "." }) await Assert.ThrowsAsync<ArgumentException>(() => storage.HashAsync(path, default));
    }

    [Theory, Shares, RealShare]
    public async Task The_top_folder_of_a_share_works_as_well_as_one_deep_below(bool isReal)
    {
        // For the real one "top" is the folder of the test; the share itself is only asked, not written to.
        await using var share = await CreateAsync(isReal, "");
        Assert.True(await share.Storage.TargetExistsAsync(default));
        Assert.True(await share.NewStorage(share.TestFolder[..share.TestFolder.LastIndexOf('\\')]).TargetExistsAsync(default));
        Assert.Equal(["incoming", "repository.json"], await NamesAsync(share.Storage, ""));
    }

    [Theory, Shares, RealShare]
    public async Task The_same_content_is_accepted_and_a_damaged_file_makes_way(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        var content = RepositoryFixture.Random(600 * KiB, 2);
        await WriteAsync(storage, "packs/ab/x.pack", content);
        share.CountFromHere();
        await WriteAsync(storage, "packs/ab/x.pack", content);
        Assert.Equal((0, 0), (share.Count("write"), share.Count("rename")));

        // Damaged in two ways, twice on the same day: every state goes to the trash under a name of its own.
        for (var length = 600; length > 400; length -= 100)
        {
            await storage.DeleteFileAsync("packs/ab/x.pack", default);
            await WriteAsync(storage, "packs/ab/x.pack", RepositoryFixture.Random(length * KiB, 3));
            await WriteAsync(storage, "packs/ab/x.pack", content);
            Assert.Equal(content, await ReadAsync(storage, "packs/ab/x.pack"));
        }
        Assert.Equal([500L * KiB, 600L * KiB], (await storage.ListAsync("trash/20261222", default)).Select(entry => entry.Length).Order());
        Assert.Equal(["x.pack"], await NamesAsync(storage, "packs/ab"));
        Assert.Empty(await storage.ListAsync("incoming", default));
    }

    public static TheoryData<bool, SmbFault> Faults()
    {
        var data = new TheoryData<bool, SmbFault>();
        foreach (var isReal in string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MATBU_TEST_SMB")) ? new[] { false } : [false, true])
            foreach (var fault in new[] { SmbFault.RequestLost, SmbFault.AnswerLost, SmbFault.DoneLate }) data.Add(isReal, fault);
        return data;
    }

    /// <summary>The heart of it: whichever of the operations of a write loses its connection, the file is complete at the end, and there is exactly one.</summary>
    [Theory, MemberData(nameof(Faults))]
    public async Task A_write_survives_a_lost_connection_at_every_step(bool isReal, SmbFault fault)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        var step = 1;
        for (var hit = true; hit; step++)
        {
            var content = RepositoryFixture.Random(700 * KiB + step, step);
            var path = $"packs/{step:x2}/x.pack";
            // In every second round a damaged file is in the way.
            if (step % 2 == 0) await WriteAsync(storage, path, content[..^1]);
            var losses = storage.ConnectionLosses;
            hit = false;
            share.CountFromHere();
            share.Fault = (_, number) =>
            {
                if (number != step) return SmbFault.None;
                hit = true;
                return fault;
            };
            await WriteAsync(storage, path, content, $"trash/{step}/alt");
            share.Fault = (_, _) => SmbFault.None;

            await AssertContentAsync(content, storage, path, $"step {step}");
            share.DoLate();
            await AssertContentAsync(content, storage, path, $"step {step}, later");
            Assert.Equal(["x.pack"], await NamesAsync(storage, $"packs/{step:x2}"));
            Assert.Empty(await storage.ListAsync("incoming", default));
            Assert.Equal(step % 2 == 0 ? [content.Length - 1] : [], (await storage.ListAsync($"trash/{step}", default)).Select(entry => (int)entry.Length));
            if (hit) Assert.True(storage.ConnectionLosses > losses, $"step {step}");
        }
        Assert.True(step > 18, $"{step} steps");
    }

    [Theory, MemberData(nameof(Faults))]
    public async Task Moving_and_deleting_survive_a_lost_connection_at_every_step(bool isReal, SmbFault fault)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        var step = 1;
        for (var hit = true; hit; step++)
        {
            await WriteAsync(storage, "packs/ab/x.pack", [1, 2, 3]);
            hit = false;
            share.CountFromHere();
            share.Fault = (_, number) =>
            {
                if (number != step) return SmbFault.None;
                hit = true;
                return fault;
            };
            Assert.True(await storage.MoveAsync("packs/ab/x.pack", $"trash/{step}/x.pack", default), $"step {step}");
            Assert.False(await storage.MoveAsync("packs/ab/x.pack", $"trash/{step}/x.pack", default), $"step {step}");
            var files = await storage.ListAsync($"trash/{step}", default);
            Assert.Equal([new StorageEntry("x.pack", 3, false)], files);
            await storage.DeleteFileAsync($"trash/{step}/x.pack", default);
            await storage.DeleteFolderAsync($"trash/{step}", default);
            share.Fault = (_, _) => SmbFault.None;
            share.DoLate();
            // A real server keeps a deleted file until the lost connection has closed it, too; then the folder was not empty yet.
            await storage.DeleteFolderAsync($"trash/{step}", default);
            Assert.Empty(await storage.ListAsync("packs/ab", default));
            Assert.Empty(await storage.ListAsync("trash", default));
        }
        Assert.True(step > 10, $"{step} steps");
    }

    [Theory, Shares, RealShare]
    public async Task Reading_continues_after_lost_connections(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        var content = RepositoryFixture.Random(3000 * KiB + 5, 4);
        await WriteAsync(storage, "packs/ab/x.pack", content);
        // Every third piece is lost: with five repeats that only ends well because what has arrived counts.
        var reads = 0;
        share.Fault = (operation, _) => operation == "read" && ++reads % 3 == 0 ? SmbFault.AnswerLost : SmbFault.None;
        Assert.Equal(content, await ReadAsync(storage, "packs/ab/x.pack"));
        Assert.Equal(ChunkId.Of(content), (await storage.HashAsync("packs/ab/x.pack", default))!.Value.Hash);
        var range = new byte[2500 * KiB];
        await storage.ReadRangeAsync("packs/ab/x.pack", 5, range, default);
        Assert.True(content.AsSpan(5, range.Length).SequenceEqual(range));
        Assert.True(storage.ConnectionLosses > 10);
    }

    [Theory, Shares, RealShare]
    public async Task Connections_that_are_cut_at_random_harm_nothing(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var random = new Random(5);
        using var done = new CancellationTokenSource();
        var cutter = Task.Run(async () =>
        {
            for (var cut = 0; cut == 0 || cut < 12 && !done.IsCancellationRequested; cut++)
            {
                await Task.Delay(random.Next(5, 60));
                foreach (var session in share.Sessions.TakeLast(3)) session.Abandon();
            }
        });
        await Task.WhenAll(Enumerable.Range(0, 3).Select(async writer =>
        {
            for (var number = 0; number < 4; number++)
            {
                var content = RepositoryFixture.Random(2000 * KiB + number, writer * 10 + number);
                await WriteAsync(share.Storage, $"packs/{writer}{number}/x.pack", content);
                await AssertContentAsync(content, share.Storage, $"packs/{writer}{number}/x.pack");
            }
        }));
        await done.CancelAsync();
        await cutter;
        await WriteAsync(share.Storage, "packs/ff/x.pack", [1]);
        Assert.True(share.Storage.ConnectionLosses > 0);
        Assert.Empty(await share.Storage.ListAsync("incoming", default));
    }

    [Theory, Shares, RealShare]
    public async Task A_connection_that_breaks_while_nobody_uses_it_counts_and_one_that_expires_does_not(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        // Several at once, so that more than one connection waits afterwards.
        using (var together = new Barrier(3))
        {
            share.CountFromHere();
            share.Fault = (_, number) =>
            {
                if (number <= 3) together.SignalAndWait(TimeSpan.FromSeconds(5));
                return SmbFault.None;
            };
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => storage.ListAsync("packs", default)));
            share.Fault = (_, _) => SmbFault.None;
        }
        Assert.Equal((3, 0L), (share.Sessions.Count, storage.ConnectionLosses));
        // Every one of them is noticed at once, not only the one that would be used next, and each counts once.
        share.Sessions.ElementAt(0).Abandon();
        Assert.Equal((1L, 1L), (storage.ConnectionLosses, storage.ConnectionLosses));
        share.Sessions.ElementAt(1).Abandon();
        await storage.ListAsync("packs", default);
        Assert.Equal((3, 2L), (share.Sessions.Count, storage.ConnectionLosses));

        share.Smb.Sessions.IdleLimit = TimeSpan.FromMilliseconds(1);
        for (var round = 1; round <= 3; round++)
        {
            await Task.Delay(50);
            await storage.ListAsync("packs", default);
            Assert.Equal((3 + round, 2L), (share.Sessions.Count, storage.ConnectionLosses));
        }
    }

    [Theory, Shares, RealShare]
    public async Task Two_writers_of_the_same_file_leave_one_file(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        for (var round = 0; round < 5; round++)
        {
            var content = RepositoryFixture.Random(400 * KiB, 20 + round);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => WriteAsync(share.Storage, $"packs/0{round}/x.pack", content)));
            Assert.Equal(content, await ReadAsync(share.Storage, $"packs/0{round}/x.pack"));
            Assert.Equal(["x.pack"], await NamesAsync(share.Storage, $"packs/0{round}"));
        }
        Assert.Empty(await share.Storage.ListAsync("incoming", default));
        Assert.Empty(await share.Storage.ListAsync("trash", default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bytes_a_restarted_server_has_lost_are_written_again(bool leaveZeros)
    {
        await using var share = await CreateAsync(false);
        var content = RepositoryFixture.Random(1500 * KiB, 6);
        // After every operation of the write in turn: the connection breaks and the server forgets what it has not flushed.
        for (var step = 1; step < 25; step++)
        {
            share.CountFromHere();
            share.Fault = (_, number) =>
            {
                if (number != step) return SmbFault.None;
                share.Memory.LoseUnflushed(leaveZeros);
                return SmbFault.RequestLost;
            };
            await WriteAsync(share.Storage, $"packs/{step:x2}/x.pack", content);
            share.Fault = (_, _) => SmbFault.None;
            share.Memory.LoseUnflushed(leaveZeros);
            await AssertContentAsync(content, share.Storage, $"packs/{step:x2}/x.pack", $"step {step}");
            Assert.Empty(await share.Storage.ListAsync("incoming", default));
        }
    }

    [Fact]
    public async Task What_does_not_arrive_as_it_was_sent_is_never_published()
    {
        await using var share = await CreateAsync(false);
        var storage = share.Storage;
        var content = RepositoryFixture.Random(600 * KiB, 7);
        var damages = 2;
        share.Memory.Damage = (_, data) => { if (damages-- > 0) data[^1] ^= 1; };
        await WriteAsync(storage, "packs/ab/x.pack", content);
        Assert.Equal(content, await ReadAsync(storage, "packs/ab/x.pack"));

        share.Memory.Damage = (_, data) => data[0] ^= 1;
        var error = await Assert.ThrowsAsync<SmbOperationException>(() => WriteAsync(storage, "packs/cd/x.pack", content));
        Assert.Contains("kam nicht so auf der Freigabe an", error.Message);
        Assert.True(storage.IsTransient(error));
        Assert.Null(await storage.HashAsync("packs/cd/x.pack", default));
        // Only the last attempt may still lie there, not one per attempt; the next write removes it.
        Assert.Single(await storage.ListAsync("incoming", default));
        share.Memory.Damage = null;
        await WriteAsync(storage, "packs/cd/x.pack", content);
        Assert.Empty(await storage.ListAsync("incoming", default));

        // The caller's own memory was wrong: repeating does not help.
        var own = await Assert.ThrowsAsync<InvalidDataException>(() => storage.WriteAsync("packs/ef/x.pack", [content], ChunkId.Of("anders"u8), Trash, default));
        Assert.False(storage.IsTransient(own));
        Assert.Empty(await storage.ListAsync("incoming", default));
    }

    [Fact]
    public async Task A_full_target_a_refused_flush_and_a_bad_sector_are_told_apart()
    {
        await using var share = await CreateAsync(false);
        var storage = share.Storage;
        var content = RepositoryFixture.Random(900 * KiB, 8);
        share.Memory.Room = 600 * KiB;
        var full = await Assert.ThrowsAsync<SmbOperationException>(() => WriteAsync(storage, "packs/ab/x.pack", content));
        Assert.False(storage.IsTransient(full));
        Assert.Contains("Das SMB-Ziel ist voll", full.Message);
        Assert.Empty(await storage.ListAsync("incoming", default));
        Assert.Empty(await storage.ListAsync("packs", default));

        share.Memory.Room = long.MaxValue;
        share.Memory.RefusesFlush = true;
        var refused = await Assert.ThrowsAsync<SmbOperationException>(() => WriteAsync(storage, "packs/ab/x.pack", content));
        Assert.Contains("nicht bestätigt", refused.Message);
        Assert.Null(await storage.HashAsync("packs/ab/x.pack", default));
        share.Memory.RefusesFlush = false;
        await WriteAsync(storage, "packs/ab/x.pack", content);

        var damaged = Assert.Single(share.Memory.Files("x.pack"));
        var trash = "";
        share.Memory.IsUnreadable = path => path == damaged && trash.Length == 0;
        var unreadable = await Assert.ThrowsAsync<SmbOperationException>(() => storage.HashAsync("packs/ab/x.pack", default));
        Assert.Equal((false, true), (storage.IsTransient(unreadable), storage.IsUnreadable(unreadable)));
        // The file cannot be read, but it can be replaced.
        share.Memory.IsUnreadable = path => path == damaged && share.Memory.Files("alt.damaged").Length == 0;
        await WriteAsync(storage, "packs/ab/x.pack", content);
        Assert.Equal(content, await ReadAsync(storage, "packs/ab/x.pack"));
        Assert.Single(share.Memory.Files("alt.damaged"));
    }

    [Fact]
    public async Task A_server_that_is_gone_is_a_transient_error_and_nothing_is_left_behind_afterwards()
    {
        await using var share = await CreateAsync(false);
        var storage = share.Storage;
        var content = RepositoryFixture.Random(600 * KiB, 9);
        share.CountFromHere();
        share.Fault = (_, number) =>
        {
            if (number == 5) share.IsDown = true;
            return SmbFault.None;
        };
        var losses = storage.ConnectionLosses;
        var gone = await Assert.ThrowsAsync<SmbOperationException>(() => WriteAsync(storage, "packs/ab/x.pack", content));
        Assert.True(storage.IsTransient(gone));
        Assert.True(storage.ConnectionLosses > losses);
        Assert.True(storage.IsTransient(await Assert.ThrowsAsync<SmbOperationException>(() => storage.ListAsync("packs", default))));
        Assert.Null(await storage.GetSpaceAsync(default));

        share.Fault = (_, _) => SmbFault.None;
        share.IsDown = false;
        Assert.Single(await storage.ListAsync("incoming", default));
        await WriteAsync(storage, "packs/ab/x.pack", content);
        Assert.Empty(await storage.ListAsync("incoming", default));
        Assert.Equal(content, await ReadAsync(storage, "packs/ab/x.pack"));
        foreach (var other in new Exception[] { new IOException(), new EndOfStreamException(), new FileNotFoundException(), new InvalidDataException(), new SmbOperationException("x", false) }) Assert.False(storage.IsTransient(other));
    }

    [Theory, Shares, RealShare]
    public async Task A_cancelled_write_ends_at_once_and_leaves_nothing(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        using var cancelled = new CancellationTokenSource();
        share.CountFromHere();
        share.Fault = (operation, _) =>
        {
            if (operation == "write" && share.Count("write") == 3) cancelled.Cancel();
            return SmbFault.None;
        };
        var content = RepositoryFixture.Random(2000 * KiB, 10);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => share.Storage.WriteAsync("packs/ab/x.pack", [content], ChunkId.Of(content), Trash, cancelled.Token));
        Assert.Equal(3, share.Count("write"));
        Assert.Empty(await share.Storage.ListAsync("incoming", default));
        Assert.Empty(await share.Storage.ListAsync("packs", default));
    }

    [Fact]
    public async Task Nothing_is_written_beside_a_disk_that_is_not_mounted()
    {
        await using var share = await CreateAsync(false);
        var storage = share.Storage;
        await WriteAsync(storage, "packs/ab/x.pack", [1]);
        using (share.Memory.Unmount())
        {
            Assert.False(await storage.TargetExistsAsync(default));
            // Also with the folders still in mind, and with a storage that has never seen them.
            foreach (var item in new[] { storage, share.NewStorage() })
            {
                var error = await Assert.ThrowsAsync<SmbOperationException>(() => WriteAsync(item, "packs/ab/y.pack", [2]));
                Assert.Contains("Datenträger", error.Message);
                Assert.True(item.IsTransient(error));
            }
            Assert.Empty(share.Memory.Files(""));
            Assert.False(await storage.TargetExistsAsync(default));
        }
        await WriteAsync(storage, "packs/ab/y.pack", [2]);
        Assert.Equal(["x.pack", "y.pack"], await NamesAsync(storage, "packs/ab"));
    }

    [Theory, Shares, RealShare]
    public async Task Folders_are_asked_for_once_and_made_again_when_they_vanish(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        await WriteAsync(storage, "packs/ab/a.pack", [1]);
        share.CountFromHere();
        await WriteAsync(storage, "packs/ab/b.pack", [2]);
        // The final name (is it taken?) and the partial file.
        Assert.Equal(2, share.Count("open"));

        await storage.DeleteFileAsync("packs/ab/a.pack", default);
        await storage.DeleteFileAsync("packs/ab/b.pack", default);
        // Someone else tidies up: this storage does not hear of it.
        var other = share.NewStorage();
        await other.DeleteFolderAsync("packs/ab", default);
        await other.DeleteFolderAsync("packs", default);
        await other.DeleteFolderAsync("incoming", default);
        Assert.Equal(["repository.json"], await NamesAsync(storage, ""));
        await WriteAsync(storage, "packs/ab/c.pack", [3]);
        Assert.Equal([3], await ReadAsync(storage, "packs/ab/c.pack"));
    }

    [Theory, Shares, RealShare]
    public async Task A_list_is_complete_or_an_error(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var storage = share.Storage;
        // Names of 200 characters: far more than fit in one answer of the server (1 MiB).
        const int Count = 2600;
        var filler = new string('n', 195);
        await Parallel.ForEachAsync(Enumerable.Range(0, Count), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (number, token) =>
            await share.Smb.EnsureDirectoryAsync(share.Location, $"MatBu/repository/packs/{number:D5}{filler}", share.Credential, token));
        var names = await NamesAsync(storage, "packs");
        Assert.Equal(Count, names.Length);
        Assert.Equal(Enumerable.Range(0, Count).Select(number => $"{number:D5}{filler}"), names);

        share.Fault = (operation, _) => operation == "list" ? SmbFault.AnswerLost : SmbFault.None;
        Assert.True(storage.IsTransient(await Assert.ThrowsAsync<SmbOperationException>(() => storage.ListAsync("packs", default))));
    }

    [Theory, Shares, RealShare]
    public async Task Free_space_is_known_or_null(bool isReal)
    {
        await using var share = await CreateAsync(isReal);
        var space = await share.Storage.GetSpaceAsync(default);
        Assert.NotNull(space);
        Assert.InRange(space.Value.FreeBytes, 1, space.Value.TotalBytes);
        if (isReal)
        {
            // Without the wrapper of the tests the folder itself is asked, not the share.
            using var smb = new SmbClientService(Microsoft.Extensions.Logging.Abstractions.NullLogger<SmbClientService>.Instance);
            var direct = await new SmbRepositoryStorage(smb, share.Location, share.Credential).GetSpaceAsync(default);
            Assert.Equal(space.Value.TotalBytes, direct!.Value.TotalBytes);
            return;
        }
        Assert.Equal(new StorageSpace(500L << 30, 1000L << 30), space);
        share.Memory.Space = new StorageSpace(0, 0);
        Assert.Null(await share.Storage.GetSpaceAsync(default));
        share.Memory.Space = null;
        Assert.Null(await share.Storage.GetSpaceAsync(default));
    }

    [SmbFact]
    public async Task A_wrong_password_and_a_wrong_share_are_no_transient_errors()
    {
        await using var share = new SmbTestShare(isReal: true);
        share.Smb.Sessions.Open = SmbSession.Open;
        var storage = new SmbRepositoryStorage(share.Smb, share.Location, (share.Credential.Username, "Gehe1mnis"));
        var error = await Assert.ThrowsAsync<SmbOperationException>(() => storage.TargetExistsAsync(default));
        Assert.Contains("Passwort", error.Message);
        Assert.False(storage.IsTransient(error));
        Assert.DoesNotContain("Gehe1mnis", error.Message + storage.Location);
        storage = new SmbRepositoryStorage(share.Smb, share.TestFolder[..share.TestFolder.LastIndexOf('\\')] + "-gibt-es-nicht", share.Credential);
        Assert.False(storage.IsTransient(await Assert.ThrowsAsync<SmbOperationException>(() => storage.TargetExistsAsync(default))));
    }
}

/// <summary>The store of blocks on a share: what matters of <see cref="RepositoryEngineTests"/> once more, over SMB.</summary>
public sealed class SmbRepositoryEngineTests(ITestOutputHelper output)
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

    private static async Task<RepositoryFixture> OpenAsync(SmbTestShare share)
    {
        await RepositoryEngine.CreateAsync(share.Storage, "Test", DateTimeOffset.UtcNow, default);
        return await RepositoryFixture.CreateAsync(_ => share.NewStorage());
    }

    private static async Task<List<StorageEntry>> PacksAsync(IRepositoryStorage storage)
    {
        var packs = new List<StorageEntry>();
        foreach (var folder in await storage.ListAsync("packs", default)) packs.AddRange((await storage.ListAsync("packs/" + folder.Name, default)).Select(pack => pack with { Name = $"packs/{folder.Name}/{pack.Name}" }));
        return packs;
    }

    [Theory, Shares, RealShare]
    public async Task Versions_come_back_only_new_blocks_are_sent_and_a_lost_index_is_built_again(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var fixture = await OpenAsync(share);
        Assert.Contains(@"\MatBu\repository", fixture.Engine.Location);
        var first = Files();
        var version1 = await fixture.SaveAsync(first);
        var stored = (await PacksAsync(share.Storage)).Sum(pack => pack.Length);
        var second = new Dictionary<string, byte[]>(first) { ["groß.bin"] = [1, .. first["groß.bin"]], ["neu.txt"] = "neu"u8.ToArray() };
        var version2 = await fixture.SaveAsync(second);
        Assert.InRange((await PacksAsync(share.Storage)).Sum(pack => pack.Length) - stored, 1, 5 * MiB);
        AssertSame(first, await fixture.ReadAsync(version1.Id));
        AssertSame(second, await fixture.ReadAsync(version2.Id));
        Assert.Empty(await share.Storage.ListAsync("incoming", default));

        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();
        Assert.Equal([version2.Id, version1.Id], (await fixture.VersionsAsync()).Select(item => item.Id));
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        AssertSame(first, await fixture.ReadAsync(version1.Id));
        AssertSame(second, await fixture.ReadAsync(version2.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        Assert.True((await session.GetStatusAsync(default)).FreeBytes > 0);
    }

    [Theory, Shares, RealShare]
    public async Task An_encrypted_repository_works_on_a_share_as_well(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        var key = RepositoryKey.Create();
        await RepositoryEngine.CreateAsync(share.Storage, "Test", DateTimeOffset.UtcNow, default, key);
        await using var fixture = await RepositoryFixture.CreateAsync(_ => share.NewStorage(), key);
        var version1 = await fixture.SaveAsync(Files(1));
        var version2 = await fixture.SaveAsync(Files(2), group: "task/b");
        AssertSame(Files(1), await fixture.ReadAsync(version1.Id));
        foreach (var pack in await PacksAsync(share.Storage)) Assert.True((await share.Storage.ReadFileAsync(pack.Name, (int)pack.Length, default)).AsSpan().StartsWith("MBCRYPT1"u8), pack.Name);
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default)) await session.DeleteSnapshotsAsync([version1.Id], default);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await fixture.MaintainAsync(new MaintenanceRequest { FreeNow = true, Cleanup = true })).RemovedPacks > 0);

        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();
        Assert.Equal(version2.Id, Assert.Single(await fixture.VersionsAsync()).Id);
        AssertSame(Files(2), await fixture.ReadAsync(version2.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Theory, Shares, RealShare]
    public async Task A_damaged_pack_is_found_and_healed_by_the_next_run(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var fixture = await OpenAsync(share);
        var version = await fixture.SaveAsync(Files());
        var pack = (await PacksAsync(share.Storage)).MaxBy(item => item.Length);
        // One bit turned over, the length is the same.
        var content = (await share.Storage.ReadFileAsync(pack.Name, (int)pack.Length, default))!;
        content[content.Length / 2] ^= 1;
        await share.Storage.DeleteFileAsync(pack.Name, default);
        await share.Storage.WriteAsync(pack.Name, [content], ChunkId.Of(content), "trash/x", default);

        var result = await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal((1, version.Id), (result.DamagedPacks, Assert.Single(result.DamagedVersions)));
        var again = await fixture.SaveAsync(Files());
        AssertSame(Files(), await fixture.ReadAsync(again.Id));
        await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
    }

    [Fact]
    public async Task A_bad_sector_on_the_server_costs_only_the_pack_it_lies_in()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var fixture = await OpenAsync(share);
        var bad = await fixture.SaveAsync(Files(1));
        var pack = share.Memory.Files(".pack").MaxBy(path => share.Memory[path].Length)!;
        var good = await fixture.SaveAsync(new Dictionary<string, byte[]> { ["anderes.bin"] = RepositoryFixture.Random(MiB, 7) }, group: "task/b");
        share.Memory.IsUnreadable = path => path == pack;

        await Assert.ThrowsAsync<RepositoryDamagedException>(() => fixture.ReadAsync(bad.Id));
        var check = await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal([bad.Id], check.DamagedVersions);
        Assert.Equal(share.Memory.Files(".pack").Length, check.CheckedPacks);
        Assert.Single(await fixture.ReadAsync(good.Id));

        // Nor does it keep MatBu from reading the repository in anew.
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();
        Assert.Equal((SnapshotState.Damaged, SnapshotState.Ok), ((await fixture.VersionsAsync("task/a")).Single().State, (await fixture.VersionsAsync("task/b")).Single().State));
        Assert.Contains(pack, share.Memory.Files(".pack"));

        share.Memory.IsUnreadable = _ => false;
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        AssertSame(Files(1), await fixture.ReadAsync(bad.Id));
    }

    [Theory, Shares, RealShare]
    public async Task Cleanup_writes_sparse_packs_anew_and_empties_the_trash(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var fixture = await OpenAsync(share);
        var big = Files();
        for (var index = 0; index < 20; index++) big[$"wechselnd/{index:D2}.bin"] = RepositoryFixture.Random(MiB, 1000 + index);
        await fixture.SaveAsync(big);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        var kept = big.Where(file => file.Key is "ordner/klein.txt" or "wechselnd/03.bin" or "wechselnd/17.bin").ToDictionary();
        var version = await fixture.SaveAsync(kept);
        fixture.Clock.Advance(TimeSpan.FromDays(40));
        Assert.True((await PacksAsync(share.Storage)).Sum(pack => pack.Length) > 25 * MiB);

        var cleanup = new MaintenanceRequest { Retention = new Dictionary<string, RetentionRule> { ["task/a"] = new(10, 1) }, Cleanup = true };
        var result = await fixture.MaintainAsync(cleanup);
        Assert.Equal(1, result.DeletedVersions);
        Assert.True(result.RewrittenPacks >= 1);
        Assert.InRange((await PacksAsync(share.Storage)).Sum(pack => pack.Length), 2 * MiB, 3 * MiB);
        Assert.NotEmpty(await share.Storage.ListAsync("trash", default));
        AssertSame(kept, await fixture.ReadAsync(version.Id));

        fixture.Clock.Advance(TimeSpan.FromDays(5));
        await fixture.MaintainAsync(cleanup);
        Assert.Empty(await share.Storage.ListAsync("trash", default));
        await fixture.ReopenAsync();
        AssertSame(kept, await fixture.ReadAsync(version.Id));
    }

    [Theory, Shares, RealShare]
    public async Task Two_backups_at_once_over_a_line_that_breaks_again_and_again(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var fixture = await OpenAsync(share);
        // Every 97th operation loses its connection, one way or the other. (A file is read back in one go, here with about 40 operations.)
        share.Fault = (_, number) => number % 97 == 0 ? number % 2 == 0 ? SmbFault.AnswerLost : SmbFault.RequestLost : SmbFault.None;
        await Task.WhenAll(Enumerable.Range(0, 2).Select(group => Task.Run(async () =>
        {
            for (var run = 0; run < 3; run++)
            {
                var files = new Dictionary<string, byte[]>(Files(group)) { [$"{run}.bin"] = RepositoryFixture.Random(MiB, 100 * group + run) };
                var version = await fixture.SaveAsync(files, group: "task/" + group);
                AssertSame(files, await fixture.ReadAsync(version.Id));
            }
        })));
        Assert.True(share.Storage.ConnectionLosses > 3);
        share.Fault = (_, _) => SmbFault.None;
        Assert.Equal(6, (await fixture.VersionsAsync()).Count);
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        Assert.Equal(0, (await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 })).DamagedPacks);
        await fixture.ReopenAsync();
        Assert.Empty(await share.Storage.ListAsync("incoming", default));
        output.WriteLine($"{share.Storage.ConnectionLosses} lost connections");
    }

    [Fact]
    public async Task A_share_without_its_disk_is_an_error_and_marks_nothing_as_damaged()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var fixture = await OpenAsync(share);
        var version = await fixture.SaveAsync(Files());
        using (share.Memory.Unmount())
        {
            await Assert.ThrowsAsync<RepositoryNotFoundException>(() => fixture.ReadAsync(version.Id));
            await Assert.ThrowsAnyAsync<RepositoryException>(() => fixture.SaveAsync(Files(2)));
            fixture.Clock.Advance(TimeSpan.FromHours(2));
            await Assert.ThrowsAsync<RepositoryNotFoundException>(() => fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true, CheckPart = 1 }));
            Assert.Empty(share.Memory.Files(""));
        }
        AssertSame(Files(), await fixture.ReadAsync(version.Id));
        Assert.All(await fixture.VersionsAsync(), item => Assert.Equal(SnapshotState.Ok, item.State));
        AssertSame(Files(2), await fixture.ReadAsync((await fixture.SaveAsync(Files(2))).Id));
    }

    [SmbFact]
    public async Task Speed_of_full_packs_and_of_a_listing()
    {
        await using var share = new SmbTestShare(isReal: true);
        var storage = share.Storage;
        await storage.WriteAsync("repository.json", [new byte[2]], ChunkId.Of(new byte[2]), "trash/x", default);
        const int Packs = 12;
        var contents = Enumerable.Range(0, 3).Select(seed => RepositoryFixture.Random(32 * MiB, seed)).ToArray();
        var hashes = contents.Select(content => ChunkId.Of(content)).ToArray();
        foreach (var writers in new[] { 1, 2 })
        {
            var watch = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, Packs), new ParallelOptions { MaxDegreeOfParallelism = writers }, async (number, token) =>
                await storage.WriteAsync($"packs/{writers}{number:x}/{hashes[number % 3]}.pack", [contents[number % 3]], hashes[number % 3], "trash/x", token));
            output.WriteLine($"{writers} writer(s): {Packs / watch.Elapsed.TotalSeconds:0.00} packs/s = {Packs * 32 / watch.Elapsed.TotalSeconds:0} MiB/s, written, flushed, read back and named");
        }

        await Parallel.ForEachAsync(Enumerable.Range(0, 256), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (number, token) =>
        {
            for (var file = 0; file < 4; file++) await storage.WriteAsync($"liste/{number:x2}/{file}.pack", [new byte[1]], ChunkId.Of(new byte[1]), "trash/x", token);
        });
        foreach (var readers in new[] { 1, 4 })
        {
            var watch = Stopwatch.StartNew();
            var found = 0;
            await Parallel.ForEachAsync(await storage.ListAsync("liste", default), new ParallelOptions { MaxDegreeOfParallelism = readers }, async (folder, token) =>
                Interlocked.Add(ref found, (await storage.ListAsync("liste/" + folder.Name, token)).Count));
            Assert.Equal(1024, found);
            output.WriteLine($"{readers} reader(s): 256 folders listed in {watch.ElapsedMilliseconds} ms");
        }
    }
}
