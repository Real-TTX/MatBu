using System.IO.Compression;
using System.Text;
using MatBu.Services.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>An encrypted repository from its first backup to a new MatBu that takes it over, and what happens when the key is not the right one.</summary>
public sealed class EncryptedRepositoryTests
{
    private const string FileName = "Kündigung Müller.docx", FolderName = "Personalakten", Content = "Hiermit kündigen wir das Arbeitsverhältnis";
    private static readonly MaintenanceRequest CheckAll = new() { CheckPart = 1 };
    private static readonly MaintenanceRequest FreeNow = new() { Cleanup = true, FreeNow = true };

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static void WriteFiles(BackupFixture fixture)
    {
        fixture.Write($"{FolderName}/{FileName}", Text(Content));
        fixture.Write($"{FolderName}/Fotos/groß.bin", RepositoryFixture.Random(9 * 1024 * 1024, 1));
        fixture.Write("leer.txt", []);
        for (var index = 0; index < 50; index++) fixture.Write($"viele/{index:D3} {FileName}", Text($"{Content} {index}"));
    }

    /// <summary>A note and a protection, until they have arrived at the target as well.</summary>
    private static async Task MarkAsync(RepositoryFixture fixture, string id, string notes)
    {
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        await session.MarkSnapshotAsync(id, notes, true, default);
        var folder = Path.Combine(fixture.Folder, "marks");
        for (var end = DateTime.UtcNow.AddSeconds(30); !Directory.Exists(folder) || Directory.GetFiles(folder).Length == 0; await Task.Delay(10)) Assert.True(DateTime.UtcNow < end);
    }

    private static async Task DeleteAsync(RepositoryFixture fixture, string id)
    {
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        Assert.Equal(1, await session.DeleteSnapshotsAsync([id], default));
    }

    [Fact]
    public async Task Backups_come_back_and_neither_the_target_nor_this_computer_shows_a_name_a_content_or_the_key()
    {
        var key = RepositoryKey.Create();
        await using var backup = await BackupFixture.CreateAsync(key);
        var fixture = backup.Repository;
        WriteFiles(backup);
        var first = (await backup.BackupAsync()).Snapshot;
        backup.Write($"{FolderName}/{FileName}", Text(Content + " fristlos"));
        File.Delete(Path.Combine(backup.Source, "leer.txt"));
        var second = await backup.BackupAsync();
        // The second run knows what has not changed, although all it has kept is sealed.
        Assert.InRange(second.Snapshot.Stats.ReadBytes, 1, 1000);
        await MarkAsync(fixture, first.Id, "Notiz zu Müller");

        await backup.RestoreAsync(first.Id, new LocalRestoreTarget(backup.Restored));
        Assert.Equal(Content, Encoding.UTF8.GetString(backup.ReadRestored($"{FolderName}/{FileName}")));
        Assert.Equal(RepositoryFixture.Random(9 * 1024 * 1024, 1), backup.ReadRestored($"{FolderName}/Fotos/groß.bin"));
        Assert.Equal(Content + " fristlos", Encoding.UTF8.GetString(await backup.ContentAsync(second.Snapshot.Id, $"{FolderName}/{FileName}")));
        var check = await fixture.MaintainAsync(CheckAll);
        Assert.Equal((0, fixture.PackFiles().Length), (check.DamagedPacks, check.CheckedPacks));

        // An interrupted run leaves the most behind: how far it came, and what it knows of the files.
        backup.CheckpointInterval = TimeSpan.Zero;
        for (var index = 0; index < 50; index++) backup.Write($"später/{index:D3} {FileName}", RepositoryFixture.Random(1024 * 1024, 100 + index));
        await Assert.ThrowsAsync<RepositoryException>(() => backup.BackupAsync(setUp: session => session.FailAtPut(20)));
        var names = Secrets.FormsOf("Personalakten", "Müller", "Kündigung", "später", "Hiermit", "Notiz zu", "groß.bin");
        var places = new[] { fixture.Target, fixture.DataFolder, backup.State, Path.GetDirectoryName(backup.State)! }.Where(folder => folder != fixture.Root).Concat(Directory.GetDirectories(fixture.Root, "cache*")).ToList();
        Assert.Equal(4, places.Count);
        Secrets.AssertNone(places, names, Secrets.FormsOf(key));
        // The search finds what is there.
        Assert.NotEmpty(Secrets.Find([backup.Source], names));
    }

    [Fact]
    public async Task A_version_is_deleted_and_its_space_freed()
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        var kept = new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(100_000, 1) };
        var first = await fixture.SaveAsync(new Dictionary<string, byte[]>(kept) { ["b.bin"] = RepositoryFixture.Random(5_000_000, 2) }, "task/a");
        var second = await fixture.SaveAsync(kept, "task/b");
        await DeleteAsync(fixture, first.Id);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var result = await fixture.MaintainAsync(FreeNow);
        Assert.Empty(result.Messages);
        Assert.True(fixture.PackFiles().Sum(path => new FileInfo(path).Length) < 200_000);
        Assert.Equal(kept, await fixture.ReadAsync(second.Id));
        Assert.Equal(0, (await fixture.MaintainAsync(CheckAll)).DamagedPacks);
    }

    /// <summary>An encrypted pack can only be read by the segment of 64 KiB: one read for every small block would fetch the pack many times.</summary>
    [Fact]
    public async Task Freeing_space_between_small_files_reads_a_pack_about_once()
    {
        FaultyStorage? storage = null;
        await using var fixture = await RepositoryFixture.CreateAsync(inner => storage = new FaultyStorage(inner), RepositoryKey.Create());
        var files = Enumerable.Range(0, 1500).ToDictionary(index => $"{index:D4}.txt", index => RepositoryFixture.Random(3000, index));
        var first = await fixture.SaveAsync(files, "task/a");
        var kept = files.Where((_, index) => index % 2 == 0).ToDictionary();
        var second = await fixture.SaveAsync(kept, "task/b");
        await DeleteAsync(fixture, first.Id);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var before = fixture.PackFiles().Sum(path => new FileInfo(path).Length);
        storage!.ReadBytes = 0;

        Assert.Empty((await fixture.MaintainAsync(FreeNow)).Messages);
        Assert.True(fixture.PackFiles().Sum(path => new FileInfo(path).Length) < before * 2 / 3);
        Assert.InRange(storage.ReadBytes, 1, before * 2);
        Assert.Equal(kept.OrderBy(file => file.Key), (await fixture.ReadAsync(second.Id)).OrderBy(file => file.Key));
    }

    [Fact]
    public async Task A_new_MatBu_with_the_key_takes_over_everything()
    {
        await using var backup = await BackupFixture.CreateAsync(RepositoryKey.Create());
        var fixture = backup.Repository;
        WriteFiles(backup);
        var version = (await backup.BackupAsync()).Snapshot;
        await MarkAsync(fixture, version.Id, "bleibt");
        await fixture.Engine.DisposeAsync();

        fixture.DataFolder = Path.Combine(fixture.Root, "anderer-server");
        fixture.Key = RepositoryKey.Parse(fixture.Key!.ToRecoveryText());
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => fixture.OpenAsync("instance-b"));
        await fixture.OpenAsync("instance-b", takeOver: true);
        var found = Assert.Single(await fixture.VersionsAsync());
        Assert.Equal((version.Id, "bleibt", true, SnapshotState.Ok), (found.Id, found.Notes, found.Protected, found.State));
        Assert.Equal(Content, Encoding.UTF8.GetString(await backup.ContentAsync(version.Id, $"{FolderName}/{FileName}")));
        await backup.BackupAsync();
        Assert.Equal(2, (await fixture.VersionsAsync()).Count);
    }

    // ---- The key ------------------------------------------------------------------------------------------------------------------

    public static TheoryData<string> WrongKeys() => ["another", "none"];

    [Theory, MemberData(nameof(WrongKeys))]
    public async Task Without_the_right_key_nothing_happens_at_the_target(string which)
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        await fixture.SaveAsync(new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(100_000, 1) });
        var id = fixture.Key!.Id;
        await fixture.Engine.DisposeAsync();
        var (target, data) = (Secrets.StateOf(fixture.Target), Secrets.StateOf(fixture.DataFolder));

        fixture.Key = which == "none" ? null : RepositoryKey.Create();
        foreach (var folder in new[] { fixture.DataFolder, Path.Combine(fixture.Root, "neu") })
        {
            foreach (var takeOver in new[] { false, true })
            {
                var error = await Assert.ThrowsAsync<RepositoryKeyException>(() => fixture.OpenAsync("instance-a", takeOver, folder));
                Assert.Equal(id, error.KeyId);
                Assert.Contains(which == "none" ? "ist verschlüsselt" : "passt nicht", error.Message);
            }
        }
        Assert.Equal(target, Secrets.StateOf(fixture.Target));
        Assert.Equal(data, Secrets.StateOf(fixture.DataFolder));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "neu")));
    }

    [Fact]
    public async Task Nothing_readable_is_written_where_everything_should_be_encrypted()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        // An encrypted one as well when all tests run with one.
        if (fixture.Key is not null) return;
        await fixture.SaveAsync(new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(100_000, 1) });
        await fixture.Engine.DisposeAsync();
        var before = Secrets.StateOf(fixture.Target);
        fixture.Key = RepositoryKey.Create();
        var error = await Assert.ThrowsAsync<RepositoryKeyException>(() => fixture.OpenAsync());
        Assert.Equal("", error.KeyId);
        Assert.Contains("ohne Verschlüsselung", error.Message);
        Assert.Equal(before, Secrets.StateOf(fixture.Target));
    }

    /// <summary>"repository.json" alone is gone. A new one would forget the key, and then every encrypted pack would look damaged and be put away.</summary>
    [Theory, MemberData(nameof(WrongKeys))]
    public async Task No_new_repository_is_begun_over_encrypted_files_without_their_key(string which)
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        var files = new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(3_000_000, 1) };
        var version = await fixture.SaveAsync(files);
        await fixture.Engine.DisposeAsync();
        var file = Path.Combine(fixture.Folder, "repository.json");
        var description = await File.ReadAllBytesAsync(file);
        File.Delete(file);
        var before = Secrets.StateOf(fixture.Target);

        Task<RepositoryDescription> BeginAsync(RepositoryKey? key) => RepositoryEngine.CreateAsync(new LocalRepositoryStorage(fixture.Target), "Neu", fixture.Clock.GetUtcNow(), default, key);
        var error = await Assert.ThrowsAsync<RepositoryException>(() => BeginAsync(which == "none" ? null : RepositoryKey.Create()));
        Assert.Contains("„repository.json“ fehlt", error.Message);
        Assert.Equal(before, Secrets.StateOf(fixture.Target));

        await File.WriteAllBytesAsync(file, description);
        await fixture.OpenAsync();
        Assert.Equal(files, await fixture.ReadAsync(version.Id));
        await fixture.Engine.DisposeAsync();
        // With the key they are taken in, like readable ones.
        File.Delete(file);
        await BeginAsync(fixture.Key);
        await fixture.OpenAsync(takeOver: true, dataFolder: Path.Combine(fixture.Root, "neu"));
        Assert.Equal(files, await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task No_encrypted_repository_is_begun_over_readable_files()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        if (fixture.Key is not null) return;
        await fixture.SaveAsync(new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(100_000, 1) });
        await fixture.Engine.DisposeAsync();
        File.Delete(Path.Combine(fixture.Folder, "repository.json"));
        var before = Secrets.StateOf(fixture.Target);
        var error = await Assert.ThrowsAsync<RepositoryKeyException>(() => RepositoryEngine.CreateAsync(new LocalRepositoryStorage(fixture.Target), "Neu", fixture.Clock.GetUtcNow(), default, RepositoryKey.Create()));
        Assert.Contains("ohne Verschlüsselung", error.Message);
        Assert.Equal(before, Secrets.StateOf(fixture.Target));
    }

    /// <summary>An older MatBu, or somebody by hand, has begun a readable repository over an encrypted one.</summary>
    [Fact]
    public async Task Encrypted_packs_in_a_readable_repository_stay_where_they_are()
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        await fixture.SaveAsync(new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(3_000_000, 1) });
        await fixture.Engine.DisposeAsync();
        var plain = Path.Combine(fixture.Root, "lesbar");
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(Directory.CreateDirectory(plain).FullName), "Neu", fixture.Clock.GetUtcNow(), default);
        File.Copy(Path.Combine(plain, "MatBu", "repository", "repository.json"), Path.Combine(fixture.Folder, "repository.json"), overwrite: true);
        var packs = Secrets.StateOf(Path.Combine(fixture.Folder, "packs"));

        fixture.Key = null;
        await fixture.OpenAsync(takeOver: true, dataFolder: Path.Combine(fixture.Root, "neu"));
        var files = new Dictionary<string, byte[]> { ["b.bin"] = RepositoryFixture.Random(100_000, 2) };
        var version = await fixture.SaveAsync(files);
        await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1, Cleanup = true, FreeNow = true });
        fixture.Clock.Advance(TimeSpan.FromDays(100));
        await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });
        var after = Secrets.StateOf(Path.Combine(fixture.Folder, "packs"));
        Assert.All(packs, pack => Assert.Equal(pack.Value, after[pack.Key]));
        Assert.Equal(files, await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task An_older_MatBu_is_told_that_it_is_too_old_and_a_plain_repository_looks_as_it_always_did()
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKeyTests.Known);
        var json = await File.ReadAllTextAsync(Path.Combine(fixture.Folder, "repository.json"));
        // Every version refuses a repository whose "minReaderVersion" is above the one it knows, before it reads anything else.
        Assert.Contains("\"formatVersion\":2,\"minReaderVersion\":2", json);
        Assert.Contains("\"encryption\":{\"method\":\"aes-256-gcm-64k-v1\",\"keyId\":\"f4af743801306fa5ec41cccbdfcf426a\"}", json);

        var folder = Path.Combine(fixture.Root, "lesbar");
        Directory.CreateDirectory(folder);
        var storage = new LocalRepositoryStorage(folder);
        var plain = await RepositoryEngine.CreateAsync(storage, "Test", new DateTimeOffset(2026, 12, 22, 1, 0, 0, TimeSpan.Zero), default);
        using var old = ZipFile.OpenRead(OldRepository);
        foreach (var name in new[] { "repository.json", "LIESMICH.txt" })
        {
            using var reader = new StreamReader(old.GetEntry("target/MatBu/repository/" + name)!.Open());
            var (before, now) = (await reader.ReadToEndAsync(), await File.ReadAllTextAsync(Path.Combine(folder, "MatBu", "repository", name)));
            // Each repository has its own id, and with it comes another checksum in the second line.
            if (name == "repository.json") (before, now) = (before.Split('\n')[0].Replace("ec4366346c094ee69caeb8af7c6d949a", plain.Id), now.Split('\n')[0]);
            // With little memory the files are smaller since then.
            else before = before.Replace("von etwa 32 MB", "von 16 bis 32 MB");
            // The text in the source has the line ends of the computer it was checked out on.
            Assert.Equal(before.ReplaceLineEndings("\n"), now.ReplaceLineEndings("\n"));
        }
    }

    [Fact]
    public async Task A_method_of_a_later_MatBu_is_refused()
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        await fixture.Engine.DisposeAsync();
        var file = Path.Combine(fixture.Folder, "repository.json");
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Split('\n')[0].Replace("aes-256-gcm-64k-v1", "aes-256-gcm-64k-v2"));
        Assert.Contains("neueren MatBu-Version", (await Assert.ThrowsAsync<RepositoryException>(() => fixture.OpenAsync())).Message);
    }

    // ---- Damage -------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether the bytes are damaged or somebody plays with them: MatBu says so and leaves every file where it is.</summary>
    [Fact]
    public async Task Changed_files_are_reported_and_stay_where_they_are()
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        var files = new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(3_000_000, 1) };
        var version = await fixture.SaveAsync(files);
        await MarkAsync(fixture, version.Id, "eine Notiz");
        await fixture.Engine.DisposeAsync();
        Directory.Delete(fixture.DataFolder, recursive: true);

        var good = Directory.EnumerateFiles(fixture.Folder, "*", SearchOption.AllDirectories).Where(path => Path.GetFileName(path) is not ("repository.json" or "LIESMICH.txt")).ToDictionary(path => path, File.ReadAllBytes);
        Assert.Equal(["marks", "owner", "packs", "snapshots"], good.Keys.Select(path => Path.GetRelativePath(fixture.Folder, path).Replace('\\', '/').Split('/')[0]).Distinct().Order());
        var bad = good.ToDictionary(file => file.Key, file => file.Value.Select((value, index) => index == file.Value.Length - 20 ? (byte)(value ^ 4) : value).ToArray());
        foreach (var (path, content) in bad) await File.WriteAllBytesAsync(path, content);
        await fixture.OpenAsync(takeOver: true);
        Assert.Equal(SnapshotState.Damaged, Assert.Single(await fixture.VersionsAsync()).State);
        var check = await fixture.MaintainAsync(new MaintenanceRequest { CheckPart = 1, Cleanup = true, FreeNow = true });
        Assert.Equal(0, check.RemovedPacks);
        fixture.Clock.Advance(TimeSpan.FromDays(100));
        await fixture.MaintainAsync(new MaintenanceRequest { Cleanup = true });
        Assert.All(bad, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));

        // It was the memory of the NAS.
        foreach (var (path, content) in good) await File.WriteAllBytesAsync(path, content);
        await fixture.Engine.DisposeAsync();
        await fixture.OpenAsync();
        await fixture.MaintainAsync(CheckAll);
        var healed = Assert.Single(await fixture.VersionsAsync());
        Assert.Equal((SnapshotState.Ok, "eine Notiz", true), (healed.State, healed.Notes, healed.Protected));
        Assert.Equal(files, await fixture.ReadAsync(version.Id));
    }

    [Fact]
    public async Task A_damaged_value_in_the_index_costs_only_the_index()
    {
        await using var fixture = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        var files = new Dictionary<string, byte[]> { ["a.bin"] = RepositoryFixture.Random(300_000, 1) };
        var version = await fixture.SaveAsync(files);
        await fixture.Engine.DisposeAsync();
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(fixture.DataFolder, "index.db")};Pooling=False"))
        {
            connection.Open();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE snapshot SET info=zeroblob(200);";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var before = Secrets.StateOf(Path.Combine(fixture.Folder, "snapshots"));
        try
        {
            await fixture.OpenAsync();
            await fixture.VersionsAsync();
        }
        catch (RepositorySessionLostException) { await fixture.ReopenAsync(); }
        Assert.Equal(version.Id, Assert.Single(await fixture.VersionsAsync()).Id);
        Assert.Equal(files, await fixture.ReadAsync(version.Id));
        Assert.Equal(before, Secrets.StateOf(Path.Combine(fixture.Folder, "snapshots")));
    }

    // ---- The second copy ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_plain_repository_is_copied_into_an_encrypted_one_and_back()
    {
        await using var home = await RepositoryFixture.CreateAsync();
        await using var away = await RepositoryFixture.CreateAsync(key: RepositoryKey.Create());
        await using var back = await RepositoryFixture.CreateAsync();
        var versions = new List<(string Id, Dictionary<string, byte[]> Files)>();
        for (var number = 1; number <= 3; number++)
        {
            var files = new Dictionary<string, byte[]> { [FileName] = Text($"{Content} {number}"), ["groß.bin"] = RepositoryFixture.Random(5_000_000, 1), [$"{number}.bin"] = RepositoryFixture.Random(400_000, number + 10) };
            versions.Add(((await home.SaveAsync(files)).Id, files));
        }

        Task<CopyResult> CopyAsync(RepositoryFixture from, RepositoryFixture to) => new RepositoryCopier(NullLogger<RepositoryCopier>.Instance).RunAsync("task/a", new RetentionRule(100_000, 10),
            async request => await from.Engine.OpenSessionAsync(request, default), async request => await to.Engine.OpenSessionAsync(request, default), progress: null, default);

        Assert.Equal(3, (await CopyAsync(home, away)).Copied);
        Assert.Equal(0, (await CopyAsync(home, away)).Copied);
        Assert.Equal(3, (await CopyAsync(away, back)).Copied);
        foreach (var fixture in new[] { away, back })
        {
            foreach (var (id, files) in versions) Assert.Equal(files.OrderBy(file => file.Key, StringComparer.Ordinal), (await fixture.ReadAsync(id)).OrderBy(file => file.Key, StringComparer.Ordinal));
            Assert.Equal(0, (await fixture.MaintainAsync(CheckAll)).DamagedPacks);
        }
        // The large file lies there once, whichever way it came.
        Assert.InRange(away.PackFiles().Sum(path => new FileInfo(path).Length), 6_200_000, 6_300_000);
        Secrets.AssertNone([away.Target, away.DataFolder], Secrets.FormsOf("Kündigung", "Hiermit"), Secrets.FormsOf(away.Key!));
        Assert.NotEmpty(Secrets.Find([home.Target], Secrets.FormsOf("Hiermit")));
    }

    // ---- What was there before ----------------------------------------------------------------------------------------------------

    private static string OldRepository => Path.Combine(AppContext.BaseDirectory, "Repository", "Fixtures", "repository-0.7.48.zip");

    /// <summary>A repository and the data folder beside it as MatBu 0.7.48 has left them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repository_of_an_older_MatBu_opens_and_stays_as_it_is(bool isIndexThere)
    {
        var root = Path.Combine(Path.GetTempPath(), "matbu-old-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(OldRepository, root);
            var target = Path.Combine(root, "target");
            var before = Secrets.StateOf(target);
            if (!isIndexThere) Directory.Delete(Path.Combine(root, "data"), recursive: true);
            var storage = new LocalRepositoryStorage(target);
            var description = (await RepositoryEngine.DescribeAsync(storage, default))!;
            await using (var engine = await RepositoryEngine.OpenAsync(storage, description, new RepositoryOptions { DataFolder = Path.Combine(root, "data"), InstanceId = "instance-a", InstanceName = "instance-a" }, NullLogger.Instance, default))
            {
                Assert.False(engine.IsEncrypted);
                await using (var session = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default))
                {
                    var versions = await session.ListSnapshotsAsync(null, default);
                    Assert.Equal(["8effb1a575c0449eb82f7e4a2e8a120b", "8c6d510746c04a5690843f225e903f9a"], versions.Select(version => version.Id));
                    Assert.All(versions, version => Assert.Equal(SnapshotState.Ok, version.State));
                    if (isIndexThere) Assert.Equal(("die erste", true), (versions[1].Notes, versions[1].Protected));
                    Assert.Equal(0, (await session.MaintainAsync(CheckAll, default)).DamagedPacks);
                }
                var files = await RepositoryFixture.ReadAsync(engine, "8effb1a575c0449eb82f7e4a2e8a120b");
                Assert.Equal("Hallo aus 0.7.48", Encoding.UTF8.GetString(files["brief.txt"]));
                Assert.Equal([.. Enumerable.Range(0, 60000).Select(value => (byte)(value * 7 + (value >> 8)))], files["Ordner/zahlen.bin"]);
                Assert.Equal("zweite Fassung", Encoding.UTF8.GetString(files["neu.txt"]));
                await RepositoryFixture.SaveAsync(engine, new Dictionary<string, byte[]> { ["brief.txt"] = Text("Hallo aus 0.7.48") });
            }
            var after = Secrets.StateOf(target);
            Assert.All(before.Where(file => !file.Key.Contains("/owner/")), file => Assert.Equal(file.Value, after[file.Key]));
            Assert.Equal("{"u8[0], File.ReadAllBytes(Directory.GetFiles(Path.Combine(target, "MatBu", "repository", "snapshots")).Max(StringComparer.Ordinal)!)[0]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>A restore that is killed leaves no names of folders behind in the temporary files of this computer.</summary>
    [Fact]
    public void The_list_of_folders_of_a_restore_has_no_name_on_the_disk()
    {
        using var folders = new FolderList();
        foreach (var name in new[] { "Personalakten", "2026" }) folders.Add(new ManifestEntry { Name = name, Type = EntryType.Folder });
        Assert.Equal(["2026", "Personalakten"], folders.Backwards().Select(entry => entry.Name));
        // Windows deletes the file also when the process is killed, but shows it until then.
        if (!OperatingSystem.IsWindows()) Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "matbu-folders-*"));
    }
}
