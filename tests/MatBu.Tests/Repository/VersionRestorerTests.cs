using System.Formats.Tar;
using System.IO.Enumeration;
using System.Text;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Tests.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

public class VersionRestorerTests
{
    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static ManifestEntry Entry(string path, EntryType type = EntryType.File, string? link = null)
    {
        var (folder, name) = ManifestOrder.Split(path);
        return new ManifestEntry { Folder = folder, Name = name, Type = type, Link = link, Modified = MemorySource.Time };
    }

    /// <summary>Everything about a tree that can be compared.</summary>
    private static List<string> Describe(string root)
    {
        var result = new List<string>();
        // Directory.EnumerateFileSystemEntries would go through links to folders, which may lead back up.
        var entries = new FileSystemEnumerable<string>(root, (ref FileSystemEntry entry) => entry.ToFullPath(), new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
        };
        foreach (var path in entries.Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            var line = $"{Path.GetRelativePath(root, path).Replace('\\', '/')} {info.LastWriteTimeUtc:O}";
            if (OperatingSystem.IsLinux())
            {
                var status = LinuxFile.GetStatus(path)!.Value;
                line += $" {status.Mode:x} {status.UserId} {status.GroupId} {status.LinkCount * (status.Type == LinuxFileStatus.RegularFile ? 1 : 0)} {status.Modified} {status.SpecialDevice}";
                if (status.Type is LinuxFileStatus.RegularFile or LinuxFileStatus.Folder) line += string.Concat((LinuxFile.GetAttributes(path) ?? []).OrderBy(item => item.Key).Select(item => $" {item.Key}={Convert.ToHexString(item.Value)}"));
                if (status.Type == LinuxFileStatus.SymbolicLink) line += " -> " + LinuxFile.ReadLink(path);
                if (status.Type != LinuxFileStatus.RegularFile)
                {
                    result.Add(line);
                    continue;
                }
            }
            else line += $" {info.Attributes}";
            if (!info.Attributes.HasFlag(FileAttributes.Directory)) line += " " + ChunkId.Of(File.ReadAllBytes(path));
            result.Add(line);
        }
        return result;
    }

    // ---- Round trip ---------------------------------------------------------------------------------------------------------------

    /// <summary>Everything this system can have in a folder.</summary>
    private static void CreateTree(BackupFixture fixture)
    {
        fixture.Write("a.txt", "eins");
        fixture.Write("empty.bin", []);
        fixture.Write("Ordner mit Leerzeichen/Übersicht ä€😀.txt", "zwei");
        fixture.Write("tief/er/und/tiefer.bin", RepositoryFixture.Random(5_000_000, 1));
        // Zeros at the beginning, in the middle and at the end.
        var sparse = new byte[20_000_000];
        RepositoryFixture.Random(100_000, 2).CopyTo(sparse, 9_000_000);
        fixture.Write("sparse.img", sparse);
        fixture.Write("zeros", new byte[9_000_000], new DateTime(1985, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        Directory.CreateDirectory(Path.Combine(fixture.Source, "leer"));
        if (OperatingSystem.IsWindows()) File.SetAttributes(fixture.Write("hidden.ini", "h"), FileAttributes.Hidden | FileAttributes.ReadOnly);
        if (OperatingSystem.IsLinux())
        {
            string PathOf(string path) => Path.Combine(fixture.Source, path);
            File.CreateSymbolicLink(PathOf("relative"), "tief/er");
            File.CreateSymbolicLink(PathOf("dangling"), "/nowhere/ä");
            LinuxFile.CreateHardLink(PathOf("a.txt"), PathOf("leer/second name"));
            LinuxFile.CreateHardLink(PathOf("a.txt"), PathOf("tief/third name"));
            LinuxFile.CreatePipe(PathOf("pipe"), 0x1A0);
            LinuxFile.SetAttribute(PathOf("a.txt"), "user.binary", [.. Enumerable.Range(0, 256).Select(value => (byte)value)]);
            LinuxFile.SetAttribute(PathOf("leer"), "user.empty", []);
            fixture.Write("name with\nnewline and \"quotes\" \\", "n");
            LinuxFile.SetPermissions(PathOf("zeros"), 0x100);
            LinuxFile.SetPermissions(PathOf("empty.bin"), 0x9ED);
            LinuxFile.SetPermissions(PathOf("tief/er/und"), 0x16D);
            LinuxFile.SetModified(PathOf("dangling"), MemorySource.Time + 7);
            LinuxFile.SetModified(PathOf("pipe"), MemorySource.Time + 123_456_789);
            LinuxFile.SetModified(PathOf("sparse.img"), -1);
        }
        foreach (var folder in Directory.GetDirectories(fixture.Source, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (!OperatingSystem.IsLinux() || LinuxFile.GetStatus(folder)!.Value.Permissions != 0x16D) Directory.SetLastWriteTimeUtc(folder, BackupFixture.OldTime);
            else LinuxFile.SetModified(folder, MemorySource.Time + 5);
    }

    private static void MakeDeletable(string root)
    {
        if (OperatingSystem.IsLinux() && Directory.Exists(Path.Combine(root, "tief/er/und"))) LinuxFile.SetPermissions(Path.Combine(root, "tief/er/und"), 0x1ED);
    }

    [Fact]
    public async Task ATreeComesBackAsItWasAndASecondRestoreChangesNothing()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        CreateTree(fixture);
        try
        {
            var version = await fixture.BackupAsync();
            Assert.Empty(version.Warnings);
            var progress = new List<RestoreProgress>();
            var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), progress: new DirectProgress<RestoreProgress>(progress.Add));
            Assert.Empty(report.Errors);
            Assert.Equal(Describe(fixture.Source), Describe(fixture.Restored));
            Assert.Equal((version.Snapshot.Stats.Files, version.Snapshot.Stats.Folders, version.Snapshot.Stats.Bytes, 0), (report.Files, report.Folders, report.Bytes, report.UnchangedFiles));
            Assert.Equal((report.Files, report.Bytes, report.Bytes, report.Bytes), (progress[^1].Files, progress[^1].Bytes, progress[^1].TotalBytes, progress[^1].WrittenBytes));
            if (OperatingSystem.IsLinux())
            {
                // Holes, not zeros on the disk.
                Assert.Equal(LinuxFile.GetStatus(Path.Combine(fixture.Restored, "a.txt"))!.Value.Inode, LinuxFile.GetStatus(Path.Combine(fixture.Restored, "tief/third name"))!.Value.Inode);
                Assert.True(AllocatedBytes(Path.Combine(fixture.Restored, "zeros")) < 1_000_000);
                Assert.True(AllocatedBytes(Path.Combine(fixture.Restored, "sparse.img")) < 9_000_000);
            }

            var read = 0;
            var changed = OperatingSystem.IsLinux() ? LinuxFile.GetStatus(Path.Combine(fixture.Restored, "a.txt"))!.Value.Changed : 0;
            report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
            read = fixture.LastSession.Read.Count;
            Assert.Empty(report.Errors);
            Assert.Equal(version.Snapshot.Stats.Files - (OperatingSystem.IsLinux() ? 2 : 0), report.UnchangedFiles);
            Assert.Equal(Describe(fixture.Source), Describe(fixture.Restored));
            // The manifest lies in the cache, and no block was needed.
            Assert.Equal(0, read);
            if (OperatingSystem.IsLinux()) Assert.Equal(changed, LinuxFile.GetStatus(Path.Combine(fixture.Restored, "a.txt"))!.Value.Changed);
        }
        finally
        {
            MakeDeletable(fixture.Source);
            MakeDeletable(fixture.Restored);
        }
    }

    // "du" without a process: the blocks that belong to a file.
    private static long AllocatedBytes(string path)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("stat", ["-c", "%b", path]) { RedirectStandardOutput = true })!;
        return long.Parse(process.StandardOutput.ReadToEnd()) * 512;
    }

    [Fact]
    public async Task ALongFileInListsComesBack()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Limits = fixture.Limits with { BlocksInEntry = 4, BlocksInList = 4 };
        const int size = 21_000_003;
        var version = await fixture.BackupAsync(new MemorySource().Add("long.bin", size, () => new NoiseStream(size, 1)));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Empty(report.Errors);
        Assert.Equal(NoiseStream.Bytes(size, 1), fixture.ReadRestored("long.bin"));
    }

    [Fact]
    public async Task OnlyDifferencesAreWritten()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const int size = 12_000_000;
        var content = NoiseStream.Bytes(size, 1);
        fixture.Write("long.bin", content);
        fixture.Write("same.txt", "same");
        fixture.Write("time.txt", "time");
        fixture.Write("dir/changed.txt", "right");
        fixture.Write("dir/missing.txt", "missing");
        var version = await fixture.BackupAsync();

        var damaged = content.ToArray();
        damaged[5_000_000] ^= 1;
        BackupFixture.WriteBelow(fixture.Restored, "long.bin", damaged);
        var same = BackupFixture.WriteBelow(fixture.Restored, "same.txt", Text("same"));
        var time = BackupFixture.WriteBelow(fixture.Restored, "time.txt", Text("time"), DateTime.UtcNow);
        BackupFixture.WriteBelow(fixture.Restored, "dir/changed.txt", Text("wrong"));
        BackupFixture.WriteBelow(fixture.Restored, "dir/foreign.txt", Text("stays"));
        // Would be refused if anything wrote to it.
        await using var open = new FileStream(same, FileMode.Open, FileAccess.Read, FileShare.Read);

        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Empty(report.Errors);
        Assert.Equal((5, 2), (report.Files, report.UnchangedFiles));
        Assert.Equal(content, fixture.ReadRestored("long.bin"));
        Assert.Equal("right", Encoding.UTF8.GetString(fixture.ReadRestored("dir/changed.txt")));
        Assert.Equal("stays", Encoding.UTF8.GetString(fixture.ReadRestored("dir/foreign.txt")));
        Assert.Equal(BackupFixture.OldTime, File.GetLastWriteTimeUtc(time));
        // Of the long file only the one block that is wrong comes from the repository.
        Assert.Equal(3, fixture.LastSession.Read.Count);
        Assert.DoesNotContain(Directory.EnumerateFiles(fixture.Restored, "*", SearchOption.AllDirectories), file => file.EndsWith(".partial"));
    }

    [Fact]
    public async Task HalfWrittenFilesOfARestoreThatWasCutOffAreRemoved()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("a.txt", "a");
        fixture.Write("dir/same.txt", "same");
        fixture.Write("dir/deep/b.txt", "b");
        // The backed up folder has such a file as well: it belongs to the version and comes back.
        var saved = "dir/" + RestoreContent.NewPartialName();
        fixture.Write(saved, "saved");
        var version = await fixture.BackupAsync();

        string Leftover(string folder) => BackupFixture.WriteBelow(fixture.Restored, folder + RestoreContent.NewPartialName(), Text("half"));
        string[] gone = [Leftover(""), Leftover("dir/"), Leftover("dir/"), Leftover("dir/deep/")];
        BackupFixture.WriteBelow(fixture.Restored, "dir/same.txt", Text("same"));
        string[] kept = [Leftover("other/"), .. new[] { "dir/.matbu-1.partial", "dir/film.partial", $"dir/.matbu-{new string('x', 32)}.partial" }.Select(name => BackupFixture.WriteBelow(fixture.Restored, name, Text("foreign")))];
        var folder = Path.Combine(fixture.Restored, "dir", RestoreContent.NewPartialName());
        Directory.CreateDirectory(folder);
        // Another restore is still writing this one.
        var busy = Path.Combine(fixture.Restored, "dir", RestoreContent.NewPartialName());
        await using var writing = new FileStream(busy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

        for (var run = 0; run < 2; run++)
        {
            var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
            Assert.Empty(report.Errors);
            Assert.Equal(4, report.Files);
            Assert.All(gone, path => Assert.False(File.Exists(path), path));
            Assert.All([.. kept, busy], path => Assert.True(File.Exists(path), path));
            Assert.True(Directory.Exists(folder));
            Assert.Equal("saved", Encoding.UTF8.GetString(fixture.ReadRestored(saved)));
        }
    }

    [Fact]
    public async Task ALinkThatWasLeftOverIsRemovedButNotWhatItLeadsTo()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("a.txt", "a");
        var version = await fixture.BackupAsync();
        var precious = BackupFixture.WriteBelow(fixture.Restored, "precious/p.txt", Text("p"));
        string[] left = [.. Enumerable.Range(0, 3).Select(_ => Path.Combine(fixture.Restored, RestoreContent.NewPartialName()))];
        File.CreateSymbolicLink(left[0], "precious");
        File.CreateSymbolicLink(left[1], precious);
        LinuxFile.CreatePipe(left[2], 0x180);
        Assert.Empty((await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored))).Errors);
        Assert.All(left, path => Assert.Null(LinuxFile.GetStatus(path)));
        Assert.Equal("p", File.ReadAllText(precious));
    }

    [Fact]
    public async Task FilesFoldersAndLinksReplaceEachOther()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("was-folder", "file now");
        fixture.Write("was-full-folder", "file now");
        fixture.Write("was-file/inside.txt", "folder now");
        fixture.Write("read-only.txt", "new");
        var version = await fixture.BackupAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Restored, "was-folder"));
        BackupFixture.WriteBelow(fixture.Restored, "was-full-folder/precious", Text("p"));
        BackupFixture.WriteBelow(fixture.Restored, "was-file", Text("f"));
        File.SetAttributes(BackupFixture.WriteBelow(fixture.Restored, "read-only.txt", Text("old")), FileAttributes.ReadOnly);
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal("„was-full-folder“: Am Ziel liegt unter diesem Namen ein Ordner, der nicht leer ist", Assert.Single(report.Errors));
        Assert.Equal("p", Encoding.UTF8.GetString(fixture.ReadRestored("was-full-folder/precious")));
        Assert.Equal("file now", Encoding.UTF8.GetString(fixture.ReadRestored("was-folder")));
        Assert.Equal("folder now", Encoding.UTF8.GetString(fixture.ReadRestored("was-file/inside.txt")));
        Assert.Equal("new", Encoding.UTF8.GetString(fixture.ReadRestored("read-only.txt")));
        Assert.Equal(3, report.Files);
    }

    [Fact]
    public async Task ALinkToAFolderThatIsThereAlreadyComesBack()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("lib/x.txt", "x");
        File.CreateSymbolicLink(Path.Combine(fixture.Source, "lib/up"), "..");
        File.CreateSymbolicLink(Path.Combine(fixture.Source, "lib64"), "lib");
        File.CreateSymbolicLink(Path.Combine(fixture.Source, "tmp"), "/tmp");
        var version = await fixture.BackupAsync();
        Assert.Empty((await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored))).Errors);
        Assert.Equal(Describe(fixture.Source), Describe(fixture.Restored));

        // The same once more in the place of something else.
        string lib64 = Path.Combine(fixture.Restored, "lib64"), tmp = Path.Combine(fixture.Restored, "tmp");
        File.Delete(lib64);
        File.CreateSymbolicLink(lib64, "/usr");
        File.Delete(tmp);
        await File.WriteAllTextAsync(tmp, "a file");
        Assert.Empty((await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored))).Errors);
        Assert.Equal(("lib", "/tmp"), (LinuxFile.ReadLink(lib64), LinuxFile.ReadLink(tmp)));
    }

    // ---- Selection ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASelectionBringsItsFoldersAndNothingElse()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource();
        foreach (var path in new[] { "a/1", "a/2", "a/deep/x", "a/deep/y", "a-b/3", "b/4", "c" }) source.Add(path, Text(path));
        var version = await fixture.BackupAsync(source);
        var progress = new List<RestoreProgress>();
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), ["c", "a/deep", "a/2", "a/deep/x", "not/there"], progress: new DirectProgress<RestoreProgress>(progress.Add));
        Assert.Equal(["a", "a/2", "a/deep", "a/deep/x", "a/deep/y", "c"], Directory.EnumerateFileSystemEntries(fixture.Restored, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(fixture.Restored, path).Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.Equal("„not/there“: gibt es in dieser Version nicht", Assert.Single(report.Errors));
        Assert.Equal((4, 2, 1), (report.Files, report.Folders, report.ErrorCount));
        Assert.Equal((20, 20), (progress[^1].TotalBytes, progress[^1].Bytes));
        Assert.Equal("a/deep/y", Encoding.UTF8.GetString(fixture.ReadRestored("a/deep/y")));
    }

    [Fact]
    public async Task HardLinksToWhatIsNotSelectedBecomeAFile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(new MemorySource().Add("a", Text("shared"), id: 5, device: 1).Add("d/b", Text("shared"), id: 5, device: 1).Add("d/c", Text("shared"), id: 5, device: 1));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), ["d"]);
        Assert.Empty(report.Errors);
        Assert.Equal(2, report.Files);
        Assert.False(File.Exists(Path.Combine(fixture.Restored, "a")));
        Assert.Equal("shared", Encoding.UTF8.GetString(fixture.ReadRestored("d/b")));
        Assert.Equal("shared", Encoding.UTF8.GetString(fixture.ReadRestored("d/c")));
        if (OperatingSystem.IsLinux()) Assert.Equal(2u, LinuxFile.GetStatus(Path.Combine(fixture.Restored, "d/c"))!.Value.LinkCount);

        var items = await ReadTarAsync(fixture, version.Snapshot.Id, ["d"]);
        Assert.Equal([("d/", TarItem.Folder, ""), ("d/b", TarItem.File, ""), ("d/c", TarItem.HardLink, "d/b"), ("d/", TarItem.Folder, "")], items.Select(item => (item.Item.Name, item.Item.Type, item.Item.Link)));
    }

    // ---- Hostile and damaged versions ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task NothingIsWrittenOutsideOfTheTarget()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.CommitAsync(
            (Entry(".", EntryType.Folder), null), (Entry("..", EntryType.Folder), null), (Entry("good"), Text("good")), (Entry("link", EntryType.HardLink, "../outside"), null), (Entry("../up"), Text("bad")), (Entry("../../up"), Text("bad")), (Entry("x/ok"), Text("ok")), (Entry("x/../../up"), Text("bad")));
        var outside = Path.Combine(fixture.Repository.Root, "outside");
        await File.WriteAllTextAsync(outside, "secret");
        // The only thing of its own a restore needs besides the target.
        Directory.CreateDirectory(Path.Combine(fixture.Repository.Root, "cache"));
        var before = Directory.GetFileSystemEntries(fixture.Repository.Root);
        var report = await fixture.RestoreAsync(version.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal(6, report.ErrorCount);
        Assert.Equal(before.Append(fixture.Restored).Order(), Directory.GetFileSystemEntries(fixture.Repository.Root).Order());
        Assert.Equal(["good", "x"], Directory.GetFileSystemEntries(fixture.Restored).Select(Path.GetFileName).Order());
        Assert.Equal("ok", Encoding.UTF8.GetString(fixture.ReadRestored("x/ok")));

        var items = await ReadTarAsync(fixture, version.Id, []);
        Assert.Equal(["good", "x/ok"], items.Select(item => item.Item.Name));
    }

    [Fact]
    public async Task NamesThatOnlyDifferInCaseDoNotReplaceEachOther()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(new MemorySource().Add("Bild.jpg", Text("1")).Add("bild.jpg", Text("2"), id: 7, device: 1).Add("link.jpg", Text("2"), id: 7, device: 1)
            .Add("Fotos/a.jpg", Text("3")).Add("fotos/a.jpg", Text("4")).Add("fotos/tief/b.jpg", Text("5")));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal("1", Encoding.UTF8.GetString(fixture.ReadRestored("Bild.jpg")));
        Assert.Equal("2", Encoding.UTF8.GetString(fixture.ReadRestored("link.jpg")));
        Assert.Equal("3", Encoding.UTF8.GetString(fixture.ReadRestored("Fotos/a.jpg")));
        if (OperatingSystem.IsLinux())
        {
            Assert.Empty(report.Errors);
            Assert.Equal("4", Encoding.UTF8.GetString(fixture.ReadRestored("fotos/a.jpg")));
            return;
        }
        Assert.Equal(["bild.jpg", "fotos", "fotos/a.jpg", "fotos/tief", "fotos/tief/b.jpg"], report.Errors.Select(PathOf).Order(StringComparer.Ordinal));
        Assert.Equal((3, 5), (report.Files, report.ErrorCount));
        Assert.Equal(3, Directory.GetFiles(fixture.Restored, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>The path a line of a report begins with.</summary>
    internal static string PathOf(string error) => error[1..error.IndexOf('“')];

    [Theory]
    [InlineData("C:")]
    [InlineData("a:stream")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("dot.")]
    [InlineData("space ")]
    [InlineData("back\\slash")]
    [InlineData("")]
    public void NamesWindowsUnderstandsDifferentlyAreRefusedThere(string name)
    {
        Assert.Throws<InvalidDataException>(() => RestoreContent.EnsureSafe("a/" + name, forWindows: true));
        if (name.Length > 0) RestoreContent.EnsureSafe("a/" + name, forWindows: false);
    }

    [Fact]
    public async Task ALinkInTheTargetIsNotFollowed()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("dir/file.txt", "x");
        fixture.Write("file", "new");
        var version = await fixture.BackupAsync();
        var elsewhere = Path.Combine(fixture.Repository.Root, "elsewhere");
        BackupFixture.WriteBelow(elsewhere, "victim", Text("victim"));
        Directory.CreateDirectory(fixture.Restored);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(fixture.Restored, "dir"), elsewhere);
            File.CreateSymbolicLink(Path.Combine(fixture.Restored, "file"), Path.Combine(elsewhere, "victim"));
        }
        // Windows only lets administrators and developers do this; Linux in CI shows it.
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException) { return; }
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal(2, report.ErrorCount);
        Assert.All(report.Errors, error => Assert.Contains("symbolischer Link", error));
        Assert.Equal(["victim"], Directory.GetFileSystemEntries(elsewhere).Select(Path.GetFileName));
        Assert.Equal("victim", await File.ReadAllTextAsync(Path.Combine(elsewhere, "victim")));
        // A link in the place of a file is replaced by the file.
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(fixture.Restored, "file")));
        Assert.Null(new FileInfo(Path.Combine(fixture.Restored, "file")).LinkTarget);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ADamagedBlockCostsOnlyItsFile(bool isLost, bool isRemote)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const int size = 20_000_000;
        var source = new MemorySource().Add("a", Text("a"), id: 1, device: 1).Add("bad", Text("bad content"), id: 2, device: 1).Add("bad-link", Text("bad content"), id: 2, device: 1).Add("long", size, () => new NoiseStream(size, 1)).Add("z/after", Text("after"));
        var version = await fixture.BackupAsync(source);
        var blocks = (await fixture.EntryAsync(version.Snapshot.Id, "long")).Content;
        void SetUp(TestSession session)
        {
            session.IsRemote = isRemote;
            foreach (var id in new[] { ChunkId.Of(Text("bad content")), blocks[^1].Id }) (isLost ? session.Lost : session.Damaged).Add(id);
        }
        BackupFixture.WriteBelow(fixture.Restored, "bad", Text("what was there"));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), setUp: SetUp);
        Assert.Equal((2, 3), (report.Files, report.ErrorCount));
        Assert.Equal(["bad", "bad-link", "long"], report.Errors.Select(error => error.Split('“')[0][1..]).Order());
        Assert.Equal(["a", "bad", "z"], Directory.GetFileSystemEntries(fixture.Restored).Select(Path.GetFileName).Order());
        Assert.Equal("what was there", Encoding.UTF8.GetString(fixture.ReadRestored("bad")));
        Assert.Equal("after", Encoding.UTF8.GetString(fixture.ReadRestored("z/after")));

        // An archive cannot take back what was written: the long file is complete in length and named as damaged.
        using var tar = new MemoryStream();
        report = await fixture.RestoreAsync(version.Snapshot.Id, new TarRestoreTarget(tar), setUp: SetUp);
        Assert.Equal(3, report.ErrorCount);
        var items = await ReadAllAsync(tar);
        Assert.Equal(["a", "long", "z/", "z/after", "z/"], items.Select(item => item.Item.Name));
        Assert.Equal(size, items[1].Content.Length);
        var expected = NoiseStream.Bytes(size, 1);
        Assert.Equal(expected[..1_000_000], items[1].Content[..1_000_000]);
        Assert.All(items[1].Content[^100..], value => Assert.Equal(0, value));
        Assert.Equal("after", Encoding.UTF8.GetString(items[3].Content));
    }

    [Fact]
    public async Task ADamagedPartOfTheManifestCostsOnlyItsEntries()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource();
        for (var index = 0; index < 3000; index++) source.Add($"d{index / 100:D2}/{index:D4}-{new string('x', 200)}", Text("same"));
        var version = await fixture.BackupAsync(source);
        fixture.Cache = new MetadataCache(Path.Combine(fixture.Repository.Root, "cache-2"));
        var manifest = await fixture.ReadAsync(version.Snapshot.Id, (snapshot, _) => Task.FromResult(snapshot.Manifest));
        Assert.True(manifest.Count > 3);
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), setUp: session => session.Lost.Add(manifest[1].Id));
        Assert.Contains("Inhaltsverzeichnisses beschädigt", Assert.Single(report.Errors));
        Assert.InRange(report.Files, 1000, 2999);
        Assert.Equal(report.Files, Directory.GetFiles(fixture.Restored, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AFileWithoutContentIsNotRestoredAsAnEmptyOne()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource().Add("ok", Text("ok")).Add("unread", Text("content"));
        source["unread"] = source["unread"] with { Error = "Zugriff verweigert" };
        var version = await fixture.BackupAsync(source);
        BackupFixture.WriteBelow(fixture.Restored, "unread", Text("still here"));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal("„unread“: Zugriff verweigert – Inhalt fehlt in dieser Version", Assert.Single(report.Errors));
        Assert.Equal("still here", Encoding.UTF8.GetString(fixture.ReadRestored("unread")));
    }

    internal static RestoreRunner Runner(BackupFixture fixture) =>
        new(null!, new VersionRestorer(NullLogger<VersionRestorer>.Instance), new DockerVolumes(NullLogger<DockerVolumes>.Instance), null!, fixture.State) { KeepAlive = TimeSpan.FromMilliseconds(40) };

    [Fact]
    public async Task ARestoreThatOnlyComparesKeepsItsSession()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(new MemorySource().Add("a", Text("a")));
        await using var session = new TestSession(await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = version.Snapshot.Id }, CancellationToken.None));
        Directory.CreateDirectory(fixture.Restored);
        var order = new RestoreOrder { SnapshotId = version.Snapshot.Id, Target = new GatewayTargetRequest(1, ObjectKind.LocalFolder, fixture.Restored, null, null), FolderName = "zurück" };
        // Nothing is asked of the repository for a while.
        var report = await Runner(fixture).RunAsync(order, session, new DirectProgress<RestoreProgress>(_ => Thread.Sleep(500)), CancellationToken.None);
        Assert.Equal((1, 0), (report.Files, report.ErrorCount));
        Assert.True(session.KeepAlives > 0);
    }

    [Theory]
    [InlineData("20.10.24+dfsg1", false)]
    [InlineData("29.6.2", false)]
    [InlineData("29.7.0-rc.1", true)]
    public async Task ALinkOutOfADockerVolumeCostsOnlyItself(string engine, bool takesLinksOut)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        ManifestEntry Link(string path, string target) => Entry(path, EntryType.SymbolicLink, target);
        var version = await fixture.CommitAsync(
            (Link("absolute", "/etc/hosts"), null), (Entry("app", EntryType.Folder), null), (Link("out", "../../config"), null), (Link("top", "../beside"), null), (Entry("z"), Text("z")),
            (Link("app/inside", "../z"), null), (Link("app/out", "./x/../../../../config"), null), (Entry("app/y"), Text("y")));
        await using var docker = await FakeDocker.StartAsync([]);
        docker.Version = engine;
        await using var session = await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = version.Id }, CancellationToken.None);
        var order = new RestoreOrder { SnapshotId = version.Id, Target = new GatewayTargetRequest(1, ObjectKind.DockerVolume, "daten", null, null), FolderName = "zurück" };
        var report = await Runner(fixture).RunAsync(order, session, null, CancellationToken.None);
        Assert.Equal(takesLinksOut ? [] : ["app/out", "out"], report.Errors.Select(PathOf).Order(StringComparer.Ordinal));
        var expected = new[] { "absolute", "app/", "out", "top", "z", "app/inside", "app/out", "app/y", "app/" }.Where(name => takesLinksOut || !name.EndsWith("out")).Select(name => "zurück/" + name);
        Assert.Equal(expected, (await ReadAllAsync(new MemoryStream(docker.Unpacked))).Select(item => item.Item.Name));
    }

    [Fact]
    public async Task ReadingBackALongFileIsProgressAsWell()
    {
        const int size = 9_000_000;
        await using var fixture = await BackupFixture.CreateAsync();
        await using var share = new SmbTestShare(isReal: false);
        var version = await fixture.BackupAsync(new MemorySource().Add("long", size, () => new NoiseStream(size, 1)));
        var entry = await fixture.EntryAsync(version.Snapshot.Id, "long");
        foreach (var target in new IRestoreTarget[] { new LocalRestoreTarget(fixture.Restored), new SmbRestoreTarget(share.Smb, share.Location, "zurück", share.Credential) })
        {
            var positions = new List<long>();
            ((IRestoreTargetDetails)target).Advanced = (_, position) => positions.Add(position);
            await using (target) Assert.False(await fixture.ReadAsync(version.Snapshot.Id, (_, reader) => target.WriteFileAsync(entry, reader, CancellationToken.None)));
            Assert.Equal(positions.Order(), positions);
            Assert.Equal(entry.Content.Count, positions.Count(position => position > size / 2));
            Assert.Equal(size, positions[^1]);
        }
    }

    [Fact]
    public async Task ALostSessionEndsTheRestore()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource();
        for (var index = 0; index < 50; index++) source.Add($"{index:D2}", Text($"content {index}"));
        var version = await fixture.BackupAsync(source);
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => fixture.ReadAsync(version.Snapshot.Id, async (snapshot, reader) =>
        {
            await using var target = new FailingTarget(new LocalRestoreTarget(fixture.Restored), 10, () => new RepositorySessionLostException("Sitzung verloren"));
            return await new VersionRestorer(NullLogger<VersionRestorer>.Instance).RunAsync(snapshot, reader, [], target, null, CancellationToken.None);
        }));
    }

    [Fact]
    public async Task ALostSessionEndsTheRestoreAlsoWhileSeveralFilesAreWritten()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource();
        for (var index = 0; index < 50; index++) source.Add($"{index:D2}", Text($"content {index}"));
        var version = await fixture.BackupAsync(source);
        await Assert.ThrowsAsync<RepositorySessionLostException>(() => fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored),
            setUp: session => session.BeforeRead = count => { if (count > 20) throw new RepositorySessionLostException("Sitzung verloren"); }));
        // What is there is complete.
        var files = Directory.GetFiles(fixture.Restored);
        Assert.InRange(files.Length, 10, 25);
        Assert.All(files, file => Assert.Equal($"content {int.Parse(Path.GetFileName(file))}", File.ReadAllText(file)));

        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal((50, files.Length, 0), (report.Files, report.UnchangedFiles, report.ErrorCount));
    }

    [Fact]
    public async Task WhatTheTargetCannotTakeIsSaidOnce()
    {
        // Root may do all of this.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.CommitAsync(
            (Entry("device", EntryType.Device) with { Mode = 0x21B6, Device = 1L << 32 | 3 }, null),
            (Entry("dir", EntryType.Folder) with { Mode = 0x1ED, UserId = 54321, GroupId = 54321 }, null),
            (Entry("one") with { Mode = 0x9ED, UserId = 54321, GroupId = 54321 }, Text("1")),
            (Entry("two") with { Mode = 0x1A4, UserId = 54321, GroupId = 54321, ExtendedAttributes = new Dictionary<string, byte[]> { ["user.ok"] = [1], ["trusted.no"] = [2] } }, Text("2")));
        var report = await fixture.RestoreAsync(version.Id, new LocalRestoreTarget(fixture.Restored));
        Assert.Equal((2, 1, 1), (report.Files, report.Folders, report.ErrorCount));
        Assert.Equal(3, report.Errors.Count);
        Assert.Equal("„device“: Zugriff verweigert", report.Errors[0]);
        Assert.Single(report.Errors, error => error.StartsWith("Hinweis: Besitzer"));
        Assert.Single(report.Errors, error => error.StartsWith("Hinweis: Einzelne erweiterte Attribute"));
        // Now it belongs to someone else: it must not run with his rights.
        Assert.Equal(0x1ED, LinuxFile.GetStatus(Path.Combine(fixture.Restored, "one"))!.Value.Permissions);
        Assert.Equal([1], LinuxFile.GetAttributes(Path.Combine(fixture.Restored, "two"))!["user.ok"]);
    }

    private static byte[] AccessList(params (ushort Tag, ushort Rights, uint Id)[] entries) =>
        [2, 0, 0, 0, .. entries.SelectMany(entry => (byte[])[.. BitConverter.GetBytes(entry.Tag), .. BitConverter.GetBytes(entry.Rights), .. BitConverter.GetBytes(entry.Id)])];

    [Fact]
    public async Task AccessListsComeBackAndForeignOnesAreNotInherited()
    {
        if (!OperatingSystem.IsLinux()) return;
        const uint none = uint.MaxValue;
        // user::rw-, user:4711:r--, group::r--, mask::r--, other::---
        var list = AccessList((1, 6, none), (2, 4, 4711), (4, 4, none), (0x10, 4, none), (0x20, 0, none));
        await using var fixture = await BackupFixture.CreateAsync();
        LinuxFile.SetAttribute(fixture.Write("dir/with", "w"), "system.posix_acl_access", list);
        LinuxFile.SetPermissions(fixture.Write("dir/without", "o"), 0x180);
        var version = await fixture.BackupAsync();
        // The folder it is restored to passes a list on to everything new in it.
        Directory.CreateDirectory(Path.Combine(fixture.Restored, "dir"));
        LinuxFile.SetAttribute(Path.Combine(fixture.Restored, "dir"), "system.posix_acl_default", AccessList((1, 7, none), (2, 7, 4712), (4, 5, none), (0x10, 7, none), (0x20, 5, none)));
        Assert.Empty((await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored))).Errors);
        Assert.Equal(Describe(fixture.Source), Describe(fixture.Restored));
        Assert.Equal(list, LinuxFile.GetAttributes(Path.Combine(fixture.Restored, "dir/with"))!["system.posix_acl_access"]);
        Assert.Null(LinuxFile.GetAttributes(Path.Combine(fixture.Restored, "dir/without")));
    }

    [Fact]
    public void AFullDiskIsRecognized()
    {
        Assert.True(FileErrors.IsFull(new IOException("x", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : LinuxFile.NoSpace)));
        Assert.False(FileErrors.IsFull(new IOException("x")));
        Assert.Equal("kein Platz mehr", FileErrors.Explain(new IOException("x", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : LinuxFile.QuotaExceeded)));
    }

    private sealed class FailingTarget(IRestoreTarget inner, int from, Func<Exception> error) : IRestoreTarget
    {
        private int _count;
        public Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken) => inner.WriteFolderAsync(entry, cancellationToken);
        public Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken) => ++_count >= from ? throw error() : inner.WriteFileAsync(entry, reader, cancellationToken);
        public Task WriteLinkAsync(ManifestEntry entry, CancellationToken cancellationToken) => inner.WriteLinkAsync(entry, cancellationToken);
        public Task FinishAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Must not be called after an error.");
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // ---- Archives -----------------------------------------------------------------------------------------------------------------

    private static async Task<List<(TarItem Item, byte[] Content)>> ReadAllAsync(MemoryStream tar)
    {
        tar.Position = 0;
        var reader = new TarItemReader(tar);
        var result = new List<(TarItem, byte[])>();
        while (await reader.ReadNextAsync(CancellationToken.None) is { } item)
        {
            var content = new byte[item.HasData ? item.Size : 0];
            for (var done = 0; done < content.Length;) done += await reader.ReadDataAsync(content.AsMemory(done), CancellationToken.None);
            result.Add((item, content));
        }
        return result;
    }

    private static async Task<List<(TarItem Item, byte[] Content)>> ReadTarAsync(BackupFixture fixture, string snapshotId, string[] selection)
    {
        using var tar = new MemoryStream();
        await fixture.RestoreAsync(snapshotId, new TarRestoreTarget(tar), selection);
        return await ReadAllAsync(tar);
    }

    [Fact]
    public async Task AnArchiveIsReadableForOthersAndComesBackAsTheSameVersion()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var longName = "ordner/" + new string('l', 150) + " ä";
        // Without a line feed: the reader of .NET takes it for the end of the record.
        var binary = Enumerable.Range(0, 256).Where(value => value != 10).Select(value => (byte)value).ToArray();
        var version = await fixture.CommitAsync(
            (Entry("empty") with { Mode = 0x180, UserId = 1000, GroupId = 2_000_000_000 }, []),
            (Entry("link", EntryType.SymbolicLink, "ordner/ziel"), null),
            (Entry("null", EntryType.Device) with { Mode = 0x21B6, Device = 1L << 32 | 3 }, null),
            (Entry("ordner", EntryType.Folder) with { Mode = 0x1C0, Modified = MemorySource.Time + 500 }, null),
            (Entry("pipe", EntryType.Pipe) with { Mode = 0x1B0 }, null),
            (Entry("second", EntryType.HardLink, "empty"), null),
            (Entry(longName) with { Mode = 0x1A4, Modified = MemorySource.Time + 1, ExtendedAttributes = new Dictionary<string, byte[]> { ["user.binary"] = binary } }, RepositoryFixture.Random(18_000_000, 4)));
        using var tar = new MemoryStream();
        var report = await fixture.RestoreAsync(version.Id, new TarRestoreTarget(tar));
        Assert.Empty(report.Errors);
        Assert.Equal((3, 1), (report.Files, report.Folders));

        tar.Position = 0;
        var names = new List<(string, TarEntryType)>();
        await using (var reader = new TarReader(tar, leaveOpen: true))
            while (await reader.GetNextEntryAsync() is { } entry)
            {
                names.Add((entry.Name, entry.EntryType));
                if (entry.Name == longName) Assert.Equal((18_000_000, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead), (entry.Length, entry.Mode));
                if (entry.Name == "null") Assert.Equal((1, 3), (((PosixTarEntry)entry).DeviceMajor, ((PosixTarEntry)entry).DeviceMinor));
            }
        Assert.Equal([("empty", TarEntryType.RegularFile), ("link", TarEntryType.SymbolicLink), ("null", TarEntryType.CharacterDevice), ("ordner/", TarEntryType.Directory), ("pipe", TarEntryType.Fifo), ("second", TarEntryType.HardLink), (longName, TarEntryType.RegularFile), ("ordner/", TarEntryType.Directory)], names);
        Assert.Equal(0, tar.Length % 512);

        tar.Position = 0;
        await using var source = await TarSource.OpenAsync(tar, fixture.Work, [], new SnapshotSourceInfo(), CancellationToken.None);
        var again = await fixture.BackupAsync(source);
        Assert.Empty(again.Warnings);
        // The same blocks, so nothing but the manifest is new.
        Assert.InRange(again.Snapshot.Stats.NewBytes, 0, 100_000);
        var (left, right) = (await fixture.EntriesAsync(version.Id), await fixture.EntriesAsync(again.Snapshot.Id));
        Assert.Equal(left.Select(entry => (entry.Path, entry.Type, entry.Size, entry.Modified, entry.Link, entry.Device)), right.Select(entry => (entry.Path, entry.Type, entry.Size, entry.Modified, entry.Link, entry.Device)));
        Assert.Equal((0x180, 1000, 2_000_000_000), (right[0].Mode, right[0].UserId, right[0].GroupId));
        Assert.Equal(0x21B6, right[2].Mode);
        Assert.Equal(binary, right[^1].ExtendedAttributes!["user.binary"]);
        Assert.Equal(left[^1].Content, right[^1].Content);
    }

    private static async Task RunTarAsync(params string[] arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("tar", arguments) { RedirectStandardError = true })!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
    }

    [Theory]
    [InlineData("gnu")]
    [InlineData("pax")]
    public async Task AFileWithHolesInAnArchiveIsAWarningAndNotGarbage(string format)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Write("a", "a");
        fixture.Write("z", "z");
        // Real holes: tar only looks for them when the file needs less space than it is long.
        using (var sparse = File.OpenHandle(Path.Combine(fixture.Source, "sparse"), FileMode.CreateNew, FileAccess.Write))
        {
            RandomAccess.SetLength(sparse, 4_000_000);
            for (var place = 0; place < 4_000_000; place += 100_000) RandomAccess.Write(sparse, [1], place);
        }
        var archive = Path.Combine(fixture.Repository.Root, "sparse.tar");
        await RunTarAsync("--format=" + format, "-S", "--hole-detection=raw", "-cf", archive, "-C", fixture.Source, "a", "sparse", "z");
        await using var tar = File.OpenRead(archive);
        await using var source = await TarSource.OpenAsync(tar, fixture.Work, [], new SnapshotSourceInfo(), CancellationToken.None);
        var result = await fixture.BackupAsync(source);
        Assert.Contains("„sparse“: Diese Form von Dateien mit Lücken", Assert.Single(result.Warnings));
        Assert.Equal(["a", "sparse", "z"], await fixture.PathsAsync(result.Snapshot.Id));
        Assert.Equal("z", Encoding.UTF8.GetString(await fixture.ContentAsync(result.Snapshot.Id, "z")));
    }

    /// <summary>What GNU tar unpacks from our archive, and what we read from one of GNU tar, is the tree itself.</summary>
    [Fact]
    public async Task GnuTarUnderstandsOurArchivesAndWeItsOwn()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var fixture = await BackupFixture.CreateAsync();
        CreateTree(fixture);
        var unpacked = Path.Combine(fixture.Repository.Root, "unpacked");
        try
        {
            var expected = Describe(fixture.Source);
            var version = await fixture.BackupAsync();
            var ours = Path.Combine(fixture.Repository.Root, "ours.tar");
            await using (var output = File.Create(ours)) Assert.Empty((await fixture.RestoreAsync(version.Snapshot.Id, new TarRestoreTarget(output))).Errors);
            Directory.CreateDirectory(unpacked);
            await RunTarAsync("--xattrs", "--xattrs-include=*", "-xpf", ours, "-C", unpacked);
            Assert.Equal(expected, Describe(unpacked));

            var theirs = Path.Combine(fixture.Repository.Root, "theirs.tar");
            await RunTarAsync("--format=pax", "--xattrs", "-cf", theirs, "-C", fixture.Source, ".");
            await using var tar = File.OpenRead(theirs);
            await using var source = await TarSource.OpenAsync(tar, fixture.Work, [], new SnapshotSourceInfo(), CancellationToken.None);
            var again = await fixture.BackupAsync(source, group: "task/tar");
            Assert.Empty(again.Warnings);
            Assert.Empty((await fixture.RestoreAsync(again.Snapshot.Id, new LocalRestoreTarget(fixture.Restored))).Errors);
            Assert.Equal(expected, Describe(fixture.Restored));
        }
        finally
        {
            MakeDeletable(fixture.Source);
            MakeDeletable(fixture.Restored);
            MakeDeletable(unpacked);
        }
    }

    [Fact]
    public async Task ALongFileInAnArchiveShowsHowFarItIs()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        const int size = 150_000_000;
        var version = await fixture.BackupAsync(new MemorySource().Add("long", size, () => new NoiseStream(size, 1)));
        var places = new List<long>();
        var target = new TarRestoreTarget(Stream.Null) { Advanced = (entry, place) => { Assert.Equal("long", entry.Path); places.Add(place); } };
        await using var session = await fixture.Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = version.Snapshot.Id }, CancellationToken.None);
        await target.WriteFileAsync(await fixture.EntryAsync(version.Snapshot.Id, "long"), new RepositoryReader(session), CancellationToken.None);
        Assert.NotEmpty(places);
        Assert.All(places, place => Assert.InRange(place, 1, size));
        Assert.Equal(places.Order(), places);
    }

    [Fact]
    public async Task ABrokenStreamEndsTheRestore()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(new MemorySource().Add("a", NoiseStream.Bytes(100_000, 1)).Add("b", Text("b")));
        await Assert.ThrowsAsync<RestoreTargetException>(() => fixture.RestoreAsync(version.Snapshot.Id, new TarRestoreTarget(new ClosingStream(50_000))));
    }

    private sealed class ClosingStream(long limit) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Length + buffer.Length > limit ? throw new IOException("Broken pipe") : base.WriteAsync(buffer, cancellationToken);
    }

    [Fact]
    public async Task ATargetThatDisappearsEndsTheRestore()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var source = new MemorySource();
        for (var index = 0; index < 20; index++) source.Add($"d{index:D2}/f", Text($"content {index}"));
        var version = await fixture.BackupAsync(source);
        var target = new LocalRestoreTarget(fixture.Restored);
        var count = 0;
        var error = await Assert.ThrowsAsync<RestoreTargetException>(() => fixture.RestoreAsync(version.Snapshot.Id, target, setUp: session => { },
            progress: new DirectProgress<RestoreProgress>(_ => { if (++count == 1) Directory.Move(fixture.Restored, fixture.Restored + "-moved"); })));
        Assert.Contains("nicht mehr da", error.Message);
        Assert.False(Directory.Exists(fixture.Restored));
    }
}
