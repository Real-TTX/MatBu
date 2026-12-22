using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public class LocalFolderSourceTests
{
    private static async Task<List<SourceEntry>> ScanAsync(ISnapshotSource source)
    {
        var entries = new List<SourceEntry>();
        await foreach (var entry in source.ScanAsync(CancellationToken.None)) entries.Add(entry);
        return entries;
    }

    [Fact]
    public async Task EntriesComeInTheOrderOfAManifest()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        foreach (var path in new[] { "b/2", "b/10", "b/c/x", "b-c/y", "b c/z", "a", "Z", "ä/ö", "b/c/d/e/f", "zz" }) fixture.Write(path, path);
        await using var source = fixture.LocalSource();
        var entries = await ScanAsync(source);
        Assert.Equal(17, entries.Count);
        Assert.All(entries.Zip(entries.Skip(1)), pair => Assert.True(ManifestOrder.Compare(pair.First.Entry, pair.Second.Entry) < 0));
        Assert.Equal(["Z", "a", "b", "b c", "b-c", "zz", "ä", "b/10"], entries.Take(8).Select(entry => entry.Entry.Path));
        Assert.Equal((EntryType.File, 1, FileTimes.From(BackupFixture.OldTime)), (entries[1].Entry.Type, entries[1].Entry.Size, entries[1].Entry.Modified));
    }

    [Fact]
    public async Task TheRepositoryItselfAndTheOldMethodAreLeftOut()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("MatBu/repository/repository.json", "{}");
        fixture.Write("MatBu/repository/packs/x", "x");
        fixture.Write("MatBu/other", "o");
        fixture.Write(".matbu/snapshots/1", "1");
        fixture.Write("deep/.matbu/x", "x");
        fixture.Write("deep/MatBu/repository/only-the-name", "n");
        fixture.Write("deep/file.matbu", "f");
        await using var source = fixture.LocalSource();
        Assert.Equal(["MatBu", "deep", "MatBu/other", "deep/MatBu", "deep/file.matbu", "deep/MatBu/repository", "deep/MatBu/repository/only-the-name"], (await ScanAsync(source)).Select(entry => entry.Entry.Path));

        // The real one of this very test, when target and source are the same folder.
        await using var target = new LocalFolderSource(fixture.Repository.Target, [], new SnapshotSourceInfo());
        Assert.Equal(["MatBu"], (await ScanAsync(target)).Select(entry => entry.Entry.Path));
    }

    [Fact]
    public async Task ASelectionLeavesOutTheRest()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        foreach (var path in new[] { "a/1", "a/2", "a/b/3", "a/b/4", "c", "d/5" }) fixture.Write(path, path);
        await using var source = fixture.LocalSource("a/b", "a/2", "c", "x/y");
        var entries = await ScanAsync(source);
        Assert.Equal(["a", "c", "x", "a/2", "a/b", "a/b/3", "a/b/4"], entries.Select(entry => entry.Entry.Path));
        Assert.Equal("Der ausgewählte Pfad ist nicht da", Assert.Single(entries, entry => entry.Error is not null).Error);
    }

    /// <summary>Another system or program wrote them; Windows itself cuts off the dot and the blank, and would look for another file.</summary>
    [Fact]
    public async Task NamesThatEndWithADotOrABlankAreReadAsTheyAre()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var root = OperatingSystem.IsWindows() ? @"\\?\" + fixture.Source : fixture.Source;
        fixture.Write("Angebot", "without");
        await File.WriteAllTextAsync(Path.Join(root, "Angebot."), "with a dot");
        Directory.CreateDirectory(Path.Join(root, "Bilder "));
        await File.WriteAllTextAsync(Path.Join(root, "Bilder ", "a.jpg"), "a");
        try
        {
            var result = await fixture.BackupAsync();
            Assert.Empty(result.Warnings);
            Assert.Equal(["Angebot", "Angebot.", "Bilder ", "Bilder /a.jpg"], await fixture.PathsAsync(result.Snapshot.Id));
            Assert.Equal("with a dot", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "Angebot.")));
            Assert.Equal("without", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "Angebot")));
        }
        finally
        {
            File.Delete(Path.Join(root, "Angebot."));
            Directory.Delete(Path.Join(root, "Bilder "), recursive: true);
        }
    }

    [Fact]
    public async Task AFileInUseIsAWarning()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        var path = fixture.Write("locked.db", "db");
        await using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal("„locked.db“: von einem anderen Programm gesperrt – Inhalt fehlt in dieser Version", Assert.Single((await fixture.BackupAsync()).Warnings));
    }

    // ---- Linux --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task LinuxTellsEverythingAboutAnEntry()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        var file = fixture.Write("file", "content");
        LinuxFile.SetPermissions(file, 0x1E8);
        LinuxFile.SetModified(file, MemorySource.Time + 987_654_321);
        LinuxFile.SetAttribute(file, "user.note", Encoding.UTF8.GetBytes("ä"));
        LinuxFile.CreateHardLink(file, Path.Combine(fixture.Source, "second"));
        LinuxFile.CreatePipe(Path.Combine(fixture.Source, "pipe"), 0x180);
        LinuxFile.CreateSymbolicLink("nowhere", Path.Combine(fixture.Source, "link"));
        // A socket is nothing that can be saved.
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(fixture.Source, "socket")));

        await using var source = fixture.LocalSource();
        var entries = (await ScanAsync(source)).ToDictionary(entry => entry.Entry.Path, entry => entry.Entry);
        Assert.Equal(["file", "link", "pipe", "second"], entries.Keys);
        var entry = entries["file"];
        Assert.Equal((7, 0x1E8, MemorySource.Time + 987_654_321), (entry.Size, entry.Mode, entry.Modified));
        Assert.True(entry.Changed > MemorySource.Time);
        Assert.NotEqual(0ul, entry.FileId);
        Assert.NotNull(entry.Device);
        Assert.Equal((entry.FileId, entry.Device), (entries["second"].FileId, entries["second"].Device));
        Assert.Equal(Encoding.UTF8.GetBytes("ä"), entry.ExtendedAttributes!["user.note"]);
        Assert.Equal(("nowhere", EntryType.SymbolicLink), (entries["link"].Link, entries["link"].Type));
        Assert.Equal(EntryType.Pipe, entries["pipe"].Type);
        // The same numbers "stat" shows.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("stat", ["-c", "%i %u %g %a %s", file]) { RedirectStandardOutput = true })!;
        Assert.Equal($"{entry.FileId} {entry.UserId} {entry.GroupId} {Convert.ToString(entry.Mode!.Value, 8)} {entry.Size}", (await process.StandardOutput.ReadToEndAsync()).Trim());
    }

    [Fact]
    public async Task DevicesKeepTheirNumberAndMountPointsTheirs()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var source = new LocalFolderSource("/", ["dev/null", "dev/shm"], new SnapshotSourceInfo());
        var entries = new List<ManifestEntry>();
        await foreach (var entry in source.ScanAsync(CancellationToken.None))
        {
            entries.Add(entry.Entry);
            if (entry.Entry.Path == "dev/shm") break;
        }
        Assert.Equal(["dev", "dev/null", "dev/shm"], entries.Select(entry => entry.Path));
        Assert.NotNull(entries[0].Device);
        Assert.Equal((EntryType.Device, 1L << 32 | 3, LinuxFileStatus.CharacterDevice), (entries[1].Type, entries[1].Device, entries[1].Mode & LinuxFileStatus.TypeMask));
        Assert.NotNull(entries[2].Device);
        Assert.NotEqual(entries[0].Device, entries[2].Device);
    }

    [Fact]
    public async Task AFolderWithoutRightsKeepsItsLastContent()
    {
        // Root may read everything.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("open/a", "a");
        fixture.Write("secret/b", "b");
        fixture.Write("secret/deep/c", "c");
        var file = fixture.Write("file", "f");
        await fixture.BackupAsync();
        var secret = Path.Combine(fixture.Source, "secret");
        LinuxFile.SetPermissions(secret, 0);
        LinuxFile.SetPermissions(file, 0);
        try
        {
            File.WriteAllText(Path.Combine(fixture.Source, "open", "a"), "changed");
            var result = await fixture.BackupAsync();
            Assert.Equal(["„secret“: Zugriff verweigert – Stand der letzten Version", "„file“: Zugriff verweigert – Stand der letzten Version"], result.Warnings.OrderDescending(StringComparer.Ordinal));
            Assert.Equal(["file", "open", "secret", "open/a", "secret/b", "secret/deep", "secret/deep/c"], await fixture.PathsAsync(result.Snapshot.Id));
            Assert.Equal("c", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "secret/deep/c")));
        }
        finally { LinuxFile.SetPermissions(secret, 0x1ED); }
    }

    [Fact]
    public async Task ANameThatIsNoTextIsAWarning()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("good", "g");
        // .NET itself cannot create such a name.
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("bash", ["-c", "printf x > \"$1\"/$'bad-\\xff'", "bash", fixture.Source]))!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        var result = await fixture.BackupAsync();
        Assert.Contains("kein gültiger Text", Assert.Single(result.Warnings));
        Assert.Equal(2, result.Snapshot.Stats.Files);
    }
}
