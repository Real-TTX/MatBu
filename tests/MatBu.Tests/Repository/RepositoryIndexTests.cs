using System.Reflection;
using MatBu.Models;
using MatBu.Services.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>The index is only a memory, but some things nobody else knows. An older one, a lost commit or a damaged page must neither bring something back nor take something away.</summary>
public sealed class RepositoryIndexTests
{
    private static readonly SessionRequest Manage = new() { Purpose = SessionPurpose.Manage };

    private static Dictionary<string, byte[]> Files(int seed) => new() { ["groß.bin"] = RepositoryFixture.Random(3 * 1024 * 1024, seed), ["klein.txt"] = "Hallo"u8.ToArray() };

    private static string IndexOf(RepositoryFixture fixture) => Path.Combine(fixture.DataFolder, "index.db");

    /// <summary>Closes the repository, keeps the index as it is now, and goes on; <see cref="PutBackAsync"/> makes MatBu forget everything since then, as a power failure can.</summary>
    private static async Task<byte[]> KeepIndexAsync(RepositoryFixture fixture)
    {
        await fixture.Engine.DisposeAsync();
        var index = await File.ReadAllBytesAsync(IndexOf(fixture));
        await fixture.OpenAsync();
        return index;
    }

    private static async Task PutBackAsync(RepositoryFixture fixture, byte[] index)
    {
        await fixture.Engine.DisposeAsync();
        await File.WriteAllBytesAsync(IndexOf(fixture), index);
        await fixture.OpenAsync();
    }

    private static async Task ManageAsync(RepositoryFixture fixture, Func<IRepositorySession, Task> action)
    {
        await using var session = await fixture.Engine.OpenSessionAsync(Manage, default);
        await action(session);
    }

    private static async Task<string[]> WaitForMarksAsync(RepositoryFixture fixture, int count)
    {
        var folder = Path.Combine(fixture.Folder, "marks");
        for (var attempt = 0; attempt < 400 && (!Directory.Exists(folder) || Directory.GetFiles(folder).Length < count); attempt++) await Task.Delay(25);
        return [.. Directory.GetFiles(folder).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_version_stays_deleted_when_the_index_has_forgotten_it(bool freeNow)
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var gone = await fixture.SaveAsync(Files(1));
        var kept = await fixture.SaveAsync(Files(2));
        var index = await KeepIndexAsync(fixture);
        await ManageAsync(fixture, session => session.DeleteSnapshotsAsync([gone.Id], default));
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        if (!freeNow) await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });

        await PutBackAsync(fixture, index);
        Assert.Equal((kept.Id, SnapshotState.Ok), Assert.Single((await fixture.VersionsAsync()).Select(item => (item.Id, item.State))));
        Assert.Single(fixture.SnapshotFiles());
        await ManageAsync(fixture, async session => Assert.Equal([gone.Id], await session.ListDeletedSnapshotsAsync(default)));
    }

    [Fact]
    public async Task Every_commit_of_the_index_is_on_the_disk_before_MatBu_goes_on()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var index = typeof(RepositoryEngine).GetField("_index", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(fixture.Engine)!;
        using var command = ((SqliteConnection)index.GetType().GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(index)!).CreateCommand();
        command.CommandText = "PRAGMA synchronous;";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    // ---- Notes and protection -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_protection_comes_back_from_the_target_when_the_index_has_forgotten_it()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files(1));
        await ManageAsync(fixture, session => session.MarkSnapshotAsync(version.Id, "vorher", null, default));
        await WaitForMarksAsync(fixture, 1);
        var index = await KeepIndexAsync(fixture);
        await ManageAsync(fixture, session => session.MarkSnapshotAsync(version.Id, "nicht löschen", true, default));
        await WaitForMarksAsync(fixture, 2);

        await PutBackAsync(fixture, index);
        var info = Assert.Single(await fixture.VersionsAsync());
        Assert.Equal(("nicht löschen", true), (info.Notes, info.Protected));
        // And the next change is a newer one than that.
        await ManageAsync(fixture, session => session.MarkSnapshotAsync(version.Id, null, false, default));
        Assert.EndsWith("-000003.json", (await WaitForMarksAsync(fixture, 3))[^1]);
    }

    [Fact]
    public async Task A_protection_that_never_reached_the_target_is_written_there_later()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var refused = new TaskCompletionSource();
        storage.BeforeWrite = path =>
        {
            if (!path.StartsWith("marks/", StringComparison.Ordinal)) return Task.CompletedTask;
            refused.TrySetResult();
            throw new UnauthorizedAccessException("kein Zugriff");
        };
        var version = await fixture.SaveAsync(Files(1));
        await ManageAsync(fixture, session => session.MarkSnapshotAsync(version.Id, "x", true, default));
        await refused.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await fixture.ReopenAsync();
        Assert.Equal([version.Id + "-000001.json"], await WaitForMarksAsync(fixture, 1));
        // Now it survives the loss of the index as well.
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);
        await fixture.OpenAsync();
        Assert.True(Assert.Single(await fixture.VersionsAsync()).Protected);
    }

    [Fact]
    public async Task A_protection_that_is_set_while_the_marks_are_compared_stays_at_the_target()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var older = await fixture.SaveAsync(Files(1));
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await fixture.SaveAsync(Files(2));
        await ManageAsync(fixture, session => session.MarkSnapshotAsync(newer.Id, "x", null, default));
        await WaitForMarksAsync(fixture, 1);
        // The index knows nothing of this one, so it is read.
        File.Copy(Path.Combine(fixture.Folder, "marks", newer.Id + "-000001.json"), Path.Combine(fixture.Folder, "marks", newer.Id + "-000002.json"));

        var path = $"marks/{older.Id}-000001.json";
        var written = new SemaphoreSlim(0);
        storage.AfterWrite = file => { if (file == path) written.Release(); };
        await using var person = await fixture.Engine.OpenSessionAsync(Manage, default);
        storage.BeforeRead = async file =>
        {
            if (file != $"marks/{newer.Id}-000002.json") return;
            await person.MarkSnapshotAsync(older.Id, null, true, default);
            Assert.True(await written.WaitAsync(TimeSpan.FromSeconds(30)));
        };
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        Assert.True((await fixture.VersionsAsync()).Single(item => item.Id == older.Id).Protected);
        // The comparison did not see the file yet and writes it once more.
        Assert.True(await written.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("true", await File.ReadAllTextAsync(Path.Combine(fixture.Folder, path)));
    }

    // ---- Damage of the index itself -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Who_waits_for_an_index_that_is_closed_meanwhile_is_told_so_and_does_not_wait_for_ever()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var gone = await fixture.SaveAsync(Files(1));
        var kept = await fixture.SaveAsync(Files(2));
        await ManageAsync(fixture, session => session.DeleteSnapshotsAsync([gone.Id], default));
        fixture.Clock.Advance(TimeSpan.FromDays(20));
        await using var reader = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = kept.Id }, default);
        var block = (await reader.GetSnapshotAsync(kept.Id, default))!.Manifest[0].Id;
        var closing = Task.CompletedTask;
        storage.BeforeMove = async path =>
        {
            if (!path.StartsWith("packs/", StringComparison.Ordinal) || closing != Task.CompletedTask) return;
            // As the next one who opens the repository does it when somebody has found the index damaged. It gets its turn when this part of the cleanup is done.
            closing = fixture.Engine.DisposeAsync().AsTask();
            await Task.Delay(50);
        };
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true, CheckPart = 1 }).WaitAsync(TimeSpan.FromSeconds(20)));
        await closing.WaitAsync(TimeSpan.FromSeconds(20));
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => reader.ReadAsync([block], default));
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => fixture.VersionsAsync());
    }

    /// <summary>Random bytes in place of the first page of a table.</summary>
    private static void DamageTable(string path, string table)
    {
        long page, size;
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT rootpage FROM sqlite_schema WHERE name='{table}';";
            page = (long)command.ExecuteScalar()!;
            command.CommandText = "PRAGMA page_size;";
            size = (long)command.ExecuteScalar()!;
        }
        using var file = File.OpenWrite(path);
        file.Position = (page - 1) * size;
        file.Write(RepositoryFixture.Random((int)size, 5));
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("pack")]
    [InlineData("meta")]
    [InlineData("deleted_snapshot")]
    [InlineData("chunk")]
    public async Task A_damaged_page_anywhere_leads_to_a_new_index_and_not_to_an_error_in_every_run(string table)
    {
        var root = Path.Combine(Path.GetTempPath(), "matbu-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "ziel"));
        var target = new RepositoryTarget { Kind = ObjectKind.LocalFolder, Location = Path.Combine(root, "ziel") };
        try
        {
            string gone, kept;
            await using (var host = NewHost())
            {
                gone = await SaveAsync(host, 1);
                kept = await SaveAsync(host, 2);
                await using var session = await host.OpenSessionAsync(target, Manage, default);
                await session.DeleteSnapshotsAsync([gone], default);
            }
            DamageTable(Assert.Single(Directory.GetFiles(root, "index.db", SearchOption.AllDirectories)), table);

            await using (var host = NewHost())
            {
                // Only a look at a block shows this one: that run is over, the next one works.
                if (table == "chunk") Assert.Contains("neu aufgebaut", (await Assert.ThrowsAsync<RepositorySessionLostException>(() => SaveAsync(host, 3))).Message);
                var added = await SaveAsync(host, 3);
                await using var session = await host.OpenSessionAsync(target, Manage, default);
                var versions = await session.ListSnapshotsAsync(null, default);
                Assert.Equal(new[] { added, kept }.Order(), versions.Select(item => item.Id).Order());
                Assert.All(versions, item => Assert.Equal(SnapshotState.Ok, item.State));
                if (table != "deleted_snapshot") Assert.Equal([gone], await session.ListDeletedSnapshotsAsync(default));
                Assert.Equal(0, (await session.MaintainAsync(new MaintenanceRequest { CheckPart = 1, Cleanup = true }, default)).DamagedPacks);
            }
            Assert.Empty(Directory.GetFiles(root, "*.damaged", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }

        RepositoryHost NewHost() => new(Path.Combine(root, "data"), "Test", place => new LocalRepositoryStorage(place.Location), NullLoggerFactory.Instance);

        async Task<string> SaveAsync(RepositoryHost host, int seed)
        {
            var run = Guid.NewGuid().ToString("N");
            await using var session = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = run }, default);
            return (await RepositoryFixture.SaveAsync(session, Files(seed), "task/a", run)).Id;
        }
    }

    [Fact]
    public async Task A_damaged_copy_of_a_version_in_the_index_never_replaces_the_good_file_at_the_target()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files(1));
        await fixture.Engine.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={IndexOf(fixture)};Pooling=False"))
        {
            connection.Open();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE snapshot SET document=CAST(replace(CAST(document AS TEXT), 'task/a', 'task/b') AS BLOB);";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var file = await File.ReadAllBytesAsync(Assert.Single(fixture.SnapshotFiles()));
        await fixture.OpenAsync();

        await Assert.ThrowsAsync<RepositorySessionLostException>(() => fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }));
        Assert.True(fixture.Engine.IsIndexLost);
        Assert.Equal(file, await File.ReadAllBytesAsync(Assert.Single(fixture.SnapshotFiles())));
        await fixture.ReopenAsync();
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1 });
        Assert.Equal(Files(1)["groß.bin"], (await fixture.ReadAsync(version.Id))["groß.bin"]);
    }

    [Theory]
    [InlineData(5, false)] // busy
    [InlineData(6, false)] // locked
    [InlineData(8, false)] // read-only
    [InlineData(10, false)] // input/output
    [InlineData(13, false)] // full
    [InlineData(14, false)] // cannot open
    [InlineData(11, true)]
    [InlineData(26, true)]
    public void The_index_is_thrown_away_only_when_it_is_damaged(int code, bool isDamage) => Assert.Equal(isDamage, RepositoryIndex.IsDamage(new SqliteException("x", code)));

    // ---- A share the system has mounted -------------------------------------------------------------------------------------------

    [Fact]
    public async Task After_an_error_that_went_away_the_packs_are_looked_at_before_a_version_is_called_complete()
    {
        FaultyStorage storage = null!;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner));
        var run = Guid.NewGuid().ToString("N");
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = run }, default))
        {
            await session.PutAsync([ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(500_000, 1))], default);
            await session.FlushAsync(default);
            fixture.Clock.Advance(TimeSpan.FromMinutes(1));
            // The NAS restarts while the next pack is written, and the pack it had confirmed was only in its memory.
            var lost = Assert.Single(fixture.PackFiles());
            var gate = new Lock();
            storage.BeforeWrite = path =>
            {
                // The pack with the content and the one with the folders are written at the same time.
                lock (gate)
                    if (File.Exists(lost))
                    {
                        storage.TransientFailures = 1;
                        File.Move(lost, Path.Combine(fixture.Folder, "incoming", "lost.partial"));
                    }
                return Task.CompletedTask;
            };
            var files = new Dictionary<string, byte[]> { ["a"] = RepositoryFixture.Random(500_000, 1), ["b"] = RepositoryFixture.Random(500_000, 2) };
            await Assert.ThrowsAsync<RepositoryDamagedException>(() => RepositoryFixture.SaveAsync(session, files, "task/a", run));
            Assert.Empty(await fixture.VersionsAsync());
            // The same run sends again what is missing.
            storage.BeforeWrite = null;
            var version = await RepositoryFixture.SaveAsync(session, files, "task/a", run);
            Assert.Equal(files["a"], (await fixture.ReadAsync(version.Id))["a"]);
        }
    }

    [Theory]
    [InlineData("marks/")]
    [InlineData("snapshots/")]
    public async Task A_file_that_stays_unreadable_is_no_reason_to_look_at_all_packs_again_and_again(string folder)
    {
        FaultyStorage storage = null!;
        string? unreadable = null;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner) { Unreadable = unreadable });
        if (folder == "marks/") await fixture.SaveAsync(Files(1));
        var index = await KeepIndexAsync(fixture);
        if (folder == "marks/") await ManageAsync(fixture, async session => await session.MarkSnapshotAsync((await session.ListSnapshotsAsync(null, default))[0].Id, "x", null, default));
        else await fixture.SaveAsync(Files(1));
        if (folder == "marks/") await WaitForMarksAsync(fixture, 1);
        unreadable = Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(fixture.Folder, folder))));
        await PutBackAsync(fixture, index);

        int lists = 0, reads = 0;
        storage.BeforeList = name => { if (name == "packs") lists++; };
        storage.BeforeRead = path =>
        {
            if (path.StartsWith(folder, StringComparison.Ordinal)) reads++;
            return Task.CompletedTask;
        };
        for (var time = 0; time < 3; time++) Assert.Single(await fixture.VersionsAsync());
        Assert.Equal((0, 0), (lists, reads));
        // After an hour it is tried once more, without the patience for a target that does not answer.
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        for (var time = 0; time < 3; time++) Assert.Single(await fixture.VersionsAsync());
        Assert.Equal((1, 1), (lists, reads));
    }
}
