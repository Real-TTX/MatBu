using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public class RepositoryCommandLineTests
{
    private static async Task<(int Code, string Output, string Error)> RunAsync(params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await RepositoryCommandLine.RunAsync(arguments, output, error, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>Every file of the target with its length and time.</summary>
    private static List<string> StateOf(string folder) =>
        [.. new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Select(file => $"{file.FullName} {file.Length} {file.LastWriteTimeUtc:O}").Order(StringComparer.Ordinal)];

    private static Dictionary<string, byte[]> Files() => new()
    {
        ["brief.txt"] = Encoding.UTF8.GetBytes("Hallo"),
        ["fotos/a.jpg"] = RepositoryFixture.Random(3_000_000, 1),
        ["fotos/sommer/b.jpg"] = RepositoryFixture.Random(500_000, 2)
    };

    /// <summary>A real backup of these files, with an entry for every folder.</summary>
    private static async Task<SnapshotInfo> BackUpAsync(BackupFixture fixture)
    {
        foreach (var (path, content) in Files()) fixture.Write(path, content);
        return (await fixture.BackupAsync()).Snapshot;
    }

    [Fact]
    public async Task A_version_is_found_looked_into_and_restored_while_MatBu_has_the_repository_open_and_the_target_stays_as_it_is()
    {
        await using var backup = await BackupFixture.CreateAsync();
        var fixture = backup.Repository;
        var version = await BackUpAsync(backup);
        var before = StateOf(fixture.Target);
        var to = Path.Combine(fixture.Root, "ausgabe");

        var list = await RunAsync("ls", fixture.Target);
        var content = await RunAsync("ls", fixture.Target, "--version", version.Id[..8], "--path", "fotos");
        var check = await RunAsync("verify", fixture.Target);
        var restored = await RunAsync("restore", fixture.Target, "--version", version.Id, "--to", to, "--work", fixture.Root);
        var again = await RunAsync("restore", fixture.Target, "--version", version.Id, "--to", to);

        Assert.Equal((0, 0, 0, 0, 0), (list.Code, content.Code, check.Code, restored.Code, again.Code));
        Assert.Contains(version.Id, list.Output);
        Assert.Contains("fotos/a.jpg", content.Output);
        Assert.Contains("fotos/sommer/", content.Output);
        Assert.DoesNotContain("b.jpg", content.Output);
        Assert.Contains("3 davon lagen schon dort", again.Output);
        foreach (var (path, bytes) in Files()) Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(to, path)));
        Assert.Equal(before, StateOf(fixture.Target));
        Assert.Empty(Directory.GetDirectories(fixture.Root, "matbu-index-*"));
    }

    [Fact]
    public async Task An_encrypted_repository_is_read_with_its_key_from_a_file_or_a_variable_and_without_it_says_what_is_missing()
    {
        await using var backup = await BackupFixture.CreateAsync(RepositoryKey.Create());
        var fixture = backup.Repository;
        var version = await BackUpAsync(backup);
        var before = StateOf(fixture.Target);
        // As the page of the repository hands it out.
        var file = Path.Combine(fixture.Root, "schluessel.txt");
        await File.WriteAllTextAsync(file, $"# Wiederherstellungsschlüssel für das Ziel „NAS“\r\n{fixture.Key!.ToRecoveryText()}\r\n");
        var other = Path.Combine(fixture.Root, "anderer.txt");
        await File.WriteAllTextAsync(other, RepositoryKey.Create().ToRecoveryText());
        var typo = Path.Combine(fixture.Root, "tippfehler.txt");
        await File.WriteAllTextAsync(typo, fixture.Key.ToRecoveryText()[1..]);
        var to = Path.Combine(fixture.Root, "ausgabe");

        foreach (var verb in new[] { new[] { "ls", fixture.Target }, ["verify", fixture.Target], ["restore", fixture.Target, "--version", version.Id, "--to", to] })
        {
            var without = await RunAsync(verb);
            Assert.Equal(1, without.Code);
            Assert.Contains("--key-file", without.Error);
            Assert.Contains("MATBU_REPOSITORY_KEY", without.Error);
        }
        Assert.Contains("passt nicht", (await RunAsync("ls", fixture.Target, "--key-file", other)).Error);
        Assert.Contains("55", (await RunAsync("ls", fixture.Target, "--key-file", typo)).Error);
        Assert.Equal(1, (await RunAsync("ls", fixture.Target, "--key-file", Path.Combine(fixture.Root, "fehlt.txt"))).Code);
        Assert.False(Directory.Exists(to));

        Assert.Contains("fotos/a.jpg", (await RunAsync("ls", fixture.Target, "--version", version.Id, "--path", "fotos", "--key-file", file)).Output);
        Assert.Equal(0, (await RunAsync("verify", fixture.Target, "--key-file", file)).Code);
        Environment.SetEnvironmentVariable("MATBU_REPOSITORY_KEY", fixture.Key.ToRecoveryText());
        try { Assert.Equal(0, (await RunAsync("restore", fixture.Target, "--version", version.Id, "--to", to)).Code); }
        finally { Environment.SetEnvironmentVariable("MATBU_REPOSITORY_KEY", null); }
        foreach (var (path, bytes) in Files()) Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(to, path)));
        Assert.Equal(before, StateOf(fixture.Target));
    }

    [Theory]
    [InlineData("")]
    [InlineData("MatBu")]
    [InlineData("MatBu/repository")]
    public async Task The_folder_may_be_named_on_every_level(string below)
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var version = await fixture.SaveAsync(Files());

        var (code, output, _) = await RunAsync("ls", Path.Combine(fixture.Target, below));

        Assert.Equal(0, code);
        Assert.Contains(version.Id, output);
    }

    [Fact]
    public async Task Only_the_chosen_folder_is_restored()
    {
        await using var backup = await BackupFixture.CreateAsync();
        var fixture = backup.Repository;
        var version = await BackUpAsync(backup);
        var to = Path.Combine(fixture.Root, "ausgabe");

        Assert.Equal(0, (await RunAsync("restore", fixture.Target, "--version", version.Id, "--to", to, "--path", "fotos/sommer")).Code);
        var missing = await RunAsync("restore", fixture.Target, "--version", version.Id, "--to", to, "--path", "gibt/es/nicht");

        Assert.Equal(["b.jpg"], Directory.GetFiles(to, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.Equal(1, missing.Code);
        Assert.Contains("gibt/es/nicht", missing.Error);
    }

    [Fact]
    public async Task Damage_is_named_and_everything_else_still_comes_back()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var first = await fixture.SaveAsync(new Dictionary<string, byte[]> { ["alt.bin"] = RepositoryFixture.Random(2_000_000, 3) });
        var known = fixture.PackFiles();
        var second = await fixture.SaveAsync(new Dictionary<string, byte[]> { ["alt.bin"] = RepositoryFixture.Random(2_000_000, 3), ["neu.bin"] = RepositoryFixture.Random(2_000_000, 4) }, "task/b");
        // The data of the second version alone: its largest new pack.
        var pack = fixture.PackFiles().Except(known).MaxBy(file => new FileInfo(file).Length)!;
        var bytes = await File.ReadAllBytesAsync(pack);
        bytes[bytes.Length / 3] ^= 0xFF;
        await File.WriteAllBytesAsync(pack, bytes);
        var to = Path.Combine(fixture.Root, "ausgabe");

        var check = await RunAsync("verify", fixture.Target);
        var restored = await RunAsync("restore", fixture.Target, "--version", second.Id, "--to", to);

        Assert.Equal((1, 1), (check.Code, restored.Code));
        Assert.Contains(second.Id, check.Output);
        Assert.DoesNotContain(first.Id, check.Output);
        Assert.Contains("neu.bin", restored.Error);
        Assert.Equal(["alt.bin"], Directory.GetFiles(to).Select(Path.GetFileName));
    }

    [Fact]
    public async Task The_disks_of_a_guest_come_out_as_raw_images_and_never_replace_a_file()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        var disk = new byte[12 * 1024 * 1024];
        RepositoryFixture.Random(4 * 1024 * 1024, 5).CopyTo(disk, 4 * 1024 * 1024);
        string id;
        await using (var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "pve/x/vm/100", RunId = "r1" }, CancellationToken.None))
        {
            var blocks = disk.Chunk(4 * 1024 * 1024).Select(block => ChunkCodec.Encode(ChunkKind.Data, block)).ToList();
            var list = ChunkCodec.Encode(ChunkKind.Metadata, ChunkList.Encode([.. blocks.Select(block => new ChunkRef(block.Id, block.RawLength))]));
            await session.PutAsync([.. blocks.DistinctBy(block => block.Id), list], CancellationToken.None);
            id = (await session.CommitAsync(new SnapshotDocument
            {
                Kind = SnapshotDocument.ProxmoxKind, Group = "pve/x/vm/100", RunId = "r1",
                Proxmox = new ProxmoxSnapshotInfo { Type = "vm", Id = "100", Archives = [new ProxmoxArchive { Name = "drive-scsi0.img.fidx", Form = "fixed", Size = disk.Length, ChunkSize = 4 * 1024 * 1024, Lists = [list.Id] }] }
            }, CancellationToken.None)).Id;
        }
        var to = Path.Combine(fixture.Root, "ausgabe");

        var content = await RunAsync("ls", fixture.Target, "--version", id);
        var first = await RunAsync("restore", fixture.Target, "--version", id, "--to", to, "--path", "drive-scsi0.img");
        var second = await RunAsync("restore", fixture.Target, "--version", id, "--to", to);

        Assert.Contains("drive-scsi0.img ", content.Output);
        Assert.Equal((0, 1), (first.Code, second.Code));
        Assert.Contains("gibt es schon", second.Error);
        Assert.Equal(disk, await File.ReadAllBytesAsync(Path.Combine(to, "drive-scsi0.img")));
        Assert.Single(Directory.GetFiles(to));
    }

    [Theory]
    [InlineData]
    [InlineData("hilf")]
    [InlineData("ls")]
    [InlineData("ls", "x", "y")]
    [InlineData("ls", "x", "--version")]
    [InlineData("ls", "x", "--unbekannt", "y")]
    [InlineData("restore", "x", "--to", "y")]
    [InlineData("restore", "x", "--version", "y")]
    public async Task Wrong_use_explains_the_commands(params string[] arguments)
    {
        var (code, output, error) = await RunAsync(arguments);

        Assert.Equal((2, ""), (code, output));
        Assert.Contains("repository restore <Ziel>", error);
    }

    [Fact]
    public async Task A_folder_without_a_repository_stays_without_one()
    {
        var folder = Directory.CreateTempSubdirectory("matbu-empty-").FullName;
        try
        {
            var (code, _, error) = await RunAsync("ls", folder);
            Assert.Equal(1, code);
            Assert.Contains("kein Repository", error);
            Assert.Empty(Directory.GetFileSystemEntries(folder));
        }
        finally { Directory.Delete(folder); }
    }
}
