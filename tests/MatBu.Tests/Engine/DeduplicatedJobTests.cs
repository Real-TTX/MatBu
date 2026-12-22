using System.Security.Cryptography;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Tests.Engine;

/// <summary>The deduplicating method through the real executor: on one MatBu, and with source, repository or both behind a Secondary.</summary>
public sealed class DeduplicatedJobTests
{
    private static byte[] Random(int seed, int length)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    private static void Fill(string folder, int seed = 1)
    {
        Write(folder, "groß/film.bin", Random(seed, 9_000_000));
        Write(folder, "brief.txt", "Hallo Welt"u8.ToArray());
        Write(folder, "leer.txt", []);
        Write(folder, "bilder/urlaub/strand.jpg", Random(seed + 1, 700_000));
    }

    private static void Write(string folder, string path, byte[] content)
    {
        var file = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    /// <summary>With the folder of the target, because MatBu creates everything but that: a missing one means the disk is not mounted.</summary>
    private static BackupRig CreateRig()
    {
        var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        return rig;
    }

    /// <summary>Waits for a restore that runs in the background.</summary>
    private static async Task<TransferJob> EndOfAsync(PersistentStore store, long id)
    {
        for (var end = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < end; await Task.Delay(50))
            if (store.FindJob(id) is { State: not "Running" } job) return job;
        throw new TimeoutException("The restore did not end: " + store.FindJob(id)?.Phase);
    }

    private static async Task RestoreAndCompareAsync(PersistentStore store, RepositoryRestoreService restores, TransferJob version, long instance, string folder, SortedDictionary<string, byte[]> expected)
    {
        Directory.CreateDirectory(folder);
        var target = new BackupObject { Id = 50 + instance, InstanceId = instance, Name = "Rücksicherung", Kind = ObjectKind.LocalFolder, Location = folder };
        var job = await EndOfAsync(store, restores.Start(version, target, [], "zurück", 0));
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        BackupRig.AssertSame(expected, BackupRig.ReadFolder(Path.Combine(folder, "zurück")));
        // Once more into the same folder: everything is there already.
        job = await EndOfAsync(store, restores.Start(version, target, [], "zurück", 0));
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        Assert.Contains(store.ReadRun(job.Id).JobSteps, step => step.TransferJobId == job.Id && step.Message.Contains($"{expected.Count:N0} davon lagen schon dort"));
    }

    [Fact]
    public async Task Only_what_is_new_is_stored_and_every_version_comes_back()
    {
        using var rig = CreateRig();
        Fill(rig.Source);
        var before = rig.SourceContent();
        var first = await rig.RunSuccessfullyAsync();
        Assert.True(first.StoredBytes > 9_700_000, $"{first.StoredBytes} stored");
        Assert.Equal(before.Values.Sum(content => (long)content.Length), first.SourceBytes);

        // A renamed file, a copy and one byte in the middle of the large one.
        File.Move(Path.Combine(rig.Source, "bilder", "urlaub", "strand.jpg"), Path.Combine(rig.Source, "bilder", "strand-2026.jpg"));
        var film = Path.Combine(rig.Source, "groß", "film.bin");
        File.Copy(film, Path.Combine(rig.Source, "kopie.bin"));
        using (var file = File.OpenWrite(film))
        {
            file.Position = 4_500_000;
            file.WriteByte(0x55);
        }
        var after = rig.SourceContent();
        var second = await rig.RunSuccessfullyAsync();
        Assert.True(second.StoredBytes < 5_000_000, $"{second.StoredBytes} stored");
        Assert.True(second.ReusedBytes > 13_000_000, $"{second.ReusedBytes} reused");

        var restores = rig.Get<RepositoryRestoreService>();
        await RestoreAndCompareAsync(rig.Store, restores, first, 1, rig.DataPath + "-restore1", before);
        await RestoreAndCompareAsync(rig.Store, restores, second, 1, rig.DataPath + "-restore2", after);

        // Nothing is packed or copied for that on the way.
        var cache = Path.Combine(rig.DataPath, "transfer-cache");
        Assert.True(!Directory.Exists(cache) || Directory.GetFiles(cache, "*", SearchOption.AllDirectories).Length == 0);
    }

    [Fact]
    public async Task Only_files_that_are_really_gone_hold_the_old_versions_and_the_run_says_how_many()
    {
        using var rig = CreateRig();
        for (var index = 0; index < 60; index++) rig.Write($"{(index < 40 ? "fotos" : "briefe")}/{index}.txt", BitConverter.GetBytes(index));
        await rig.RunSuccessfullyAsync();
        Directory.Move(Path.Combine(rig.Source, "fotos"), Path.Combine(rig.Source, "bilder"));
        await rig.RunSuccessfullyAsync();
        Assert.False(rig.Store.Query(data => data.Tasks.Single().RetentionHold));

        Directory.Delete(Path.Combine(rig.Source, "briefe"), recursive: true);
        var job = await rig.RunSuccessfullyAsync();
        Assert.True(rig.Store.Query(data => data.Tasks.Single().RetentionHold));
        Assert.Contains(rig.Store.ReadRun(job.Id).JobSteps, step => step.TransferJobId == job.Id && step.Message.StartsWith("20 von 60 Dateien der letzten Version fehlen"));
        // A Secondary that does not count them yet.
        Assert.StartsWith("Viele Dateien", BackupTaskExecutor.ExplainShrunkenSource(new SnapshotRunResult { SourceShrank = true, ParentFiles = 60 }));
    }

    [Fact]
    public async Task The_explorer_shows_the_folders_and_hands_out_single_files()
    {
        using var rig = CreateRig();
        Fill(rig.Source);
        var job = await rig.RunSuccessfullyAsync();
        var restores = rig.Get<RepositoryRestoreService>();

        var top = await restores.BrowseAsync(job, "", CancellationToken.None);
        Assert.Equal(["bilder", "brief.txt", "groß", "leer.txt"], top.Select(entry => entry.Name).Order(StringComparer.Ordinal));
        Assert.Equal("bilder/urlaub", Assert.Single(await restores.BrowseAsync(job, "bilder", CancellationToken.None)).FullPath);

        var file = await restores.OpenFileAsync(job, "groß/film.bin", 0, CancellationToken.None);
        using var content = new MemoryStream();
        await using (file.Stream) await file.Stream.CopyToAsync(content);
        Assert.Equal(file.Length, content.Length);
        Assert.True(content.ToArray().AsSpan().SequenceEqual(Random(1, 9_000_000)));
        await Assert.ThrowsAsync<FileNotFoundException>(() => restores.OpenFileAsync(job, "groß/fehlt.bin", 0, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restores.OpenFileAsync(job, "groß", 0, CancellationToken.None));
    }

    [Fact]
    public async Task The_explorer_says_which_folders_could_not_be_read()
    {
        using var rig = CreateRig();
        Fill(rig.Source);
        TransferJob job;
        using (Forbid(Path.Combine(rig.Source, "bilder"))) job = await rig.RunSuccessfullyAsync();

        var top = await rig.Get<RepositoryRestoreService>().BrowseAsync(job, "", CancellationToken.None);
        Assert.Contains("fehlt in dieser Version", Assert.Single(top, entry => entry.Name == "bilder").Note);
        Assert.Null(Assert.Single(top, entry => entry.Name == "groß").Note);
    }

    /// <summary>Nobody can list the folder until the result is disposed.</summary>
    private static Forbidden Forbid(string folder) => new(folder);

    private sealed class Forbidden : IDisposable
    {
        private readonly DirectoryInfo _folder;

        public Forbidden(string folder)
        {
            _folder = new DirectoryInfo(folder);
            if (OperatingSystem.IsWindows()) Change(_folder, isForbidden: true);
            else _folder.UnixFileMode = UnixFileMode.None;
        }

        public void Dispose()
        {
            if (OperatingSystem.IsWindows()) Change(_folder, isForbidden: false);
            else _folder.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static void Change(DirectoryInfo folder, bool isForbidden)
        {
            var security = folder.GetAccessControl();
            var rule = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            if (isForbidden) security.AddAccessRule(rule);
            else security.RemoveAccessRule(rule);
            folder.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task ASecondaryThatIsRestartedGoesOnWithTheSameRun()
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, targetInstance: 1);
        Directory.CreateDirectory(rig.TargetFolder);
        for (var file = 0; file < 12; file++) File.WriteAllBytes(Path.Combine(rig.Source, $"{file}.bin"), RandomNumberGenerator.GetBytes(8_000_000));
        var run = rig.RunAsync();
        var sessions = rig.OnPrimary<RepositorySessionRegistry>();
        for (var end = DateTime.UtcNow.AddSeconds(30); (sessions.Count == 0 || !Directory.EnumerateFiles(rig.TargetFolder, "*", SearchOption.AllDirectories).Any(path => new FileInfo(path).Length > 1_000_000)) && !run.IsCompleted && DateTime.UtcNow < end;) await Task.Delay(5);
        await rig.OnSecondary<SecondaryConnectionWorker>().StopAsync(CancellationToken.None);
        await rig.OnSecondary<SecondaryConnectionWorker>().StartAsync(CancellationToken.None);

        var job = await run;
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        Assert.Equal((1, 96_000_000L), (job.Attempt, job.SourceBytes));
        Assert.Equal(0, sessions.Count);
    }

    /// <summary>1 = Primary, 2 = Secondary. (2, 1) and (1, 2) send the data over the line, (2, 2) nothing but progress and result.</summary>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(1, 2)]
    public async Task Source_and_repository_may_be_at_different_sites(long sourceInstance, long targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        var expected = BackupRig.ReadFolder(rig.Source);
        var first = await rig.RunSuccessfullyAsync();
        Assert.True(first.StoredBytes > 9_700_000, $"{first.StoredBytes} stored");

        Write(rig.Source, "neu.txt", "neu"u8.ToArray());
        var second = await rig.RunSuccessfullyAsync();
        Assert.True(second.StoredBytes < 100_000, $"{second.StoredBytes} stored");
        Assert.Equal(first.SourceBytes + 3, second.SourceBytes);

        var restores = rig.OnPrimary<RepositoryRestoreService>();
        Assert.Contains(await restores.BrowseAsync(second, "", CancellationToken.None), entry => entry.Name == "neu.txt");
        await RestoreAndCompareAsync(rig.Store, restores, first, 1, rig.SecondaryData + "-restore1", expected);
        await RestoreAndCompareAsync(rig.Store, restores, first, 2, rig.SecondaryData + "-restore2", expected);
    }

    /// <summary>The test plays the Secondary: its line breaks in every attempt.</summary>
    [Theory]
    [InlineData(100L * 1024 * 1024, true)]
    [InlineData(1024L * 1024, false)]
    public async Task A_long_first_backup_of_a_Secondary_does_not_run_out_of_attempts_as_long_as_it_gets_further(long storedPerAttempt, bool goesOn)
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        rig.Store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true, Capabilities = MatBuCapabilities.All });
            rig.Store.SetInstanceToken(data, 2, "secondary-test-token");
            data.Objects.First(item => item.Id == 1).InstanceId = 2;
            data.Tasks.First().MaxRetryAttempts = 2;
        });
        var commands = rig.Get<SecondaryCommandService>();
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var run = rig.RunAsync();
            SecondaryCommandEnvelope? command;
            while ((command = commands.LeaseNext("secondary-test-token", "", MatBuCapabilities.All)) is null) await Task.Delay(20);
            Assert.True(commands.UpdateProgress("secondary-test-token", command.Id, new SecondaryCommandProgress(storedPerAttempt, 0, 0, "groß.bin", storedPerAttempt, storedPerAttempt)));
            commands.Complete("secondary-test-token", command.Id, false, "", "Die Leitung ist weg.");
            Assert.Equal("Fehler", (await run).State);
            var isLast = !goesOn && attempt == 2;
            Assert.Equal(isLast ? "Fehler" : BackupScheduler.RetryWaitingState, rig.Store.Query(data => data.Tasks.First().State));
            if (isLast) return;
        }
        Assert.True(goesOn);
    }

    /// <summary>A share whose connections hang like a frozen mount: in a call that no cancellation ends.</summary>
    private static ManualResetEventSlim Freeze(SmbClientService client, string folder)
    {
        var isThawed = new ManualResetEventSlim();
        client.Sessions.Open = key =>
        {
            isThawed.Wait();
            return new SmbSession(key, new FolderShare(folder), () => true, () => { }, () => { });
        };
        return isThawed;
    }

    /// <summary>1 = Primary, 2 = Secondary.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task A_source_that_hangs_ends_the_run_and_is_saved_as_soon_as_it_answers_again(long sourceInstance, long targetInstance)
    {
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, new BackupObject { Kind = ObjectKind.Smb, Location = @"\\frozen.test\daten" }, sourceInstance: sourceInstance, targetInstance: targetInstance);
        Directory.CreateDirectory(rig.TargetFolder);
        Fill(rig.Source);
        using var isThawed = Freeze(sourceInstance == 1 ? rig.OnPrimary<SmbClientService>() : rig.OnSecondary<SmbClientService>(), rig.Source);
        rig.OnPrimary<BackupTaskExecutor>().StallWindow = rig.OnSecondary<SecondaryConnectionWorker>().StallWindow = TimeSpan.FromSeconds(3);
        rig.OnPrimary<BackupTaskExecutor>().CancelPatience = rig.OnSecondary<SecondaryConnectionWorker>().CancelPatience = TimeSpan.FromSeconds(1);
        try
        {
            var job = await rig.RunAsync();
            Assert.Equal("Fehler", job.State);
            Assert.Contains("kommen keine Daten mehr", job.Error);
            // The run that hangs still holds the state of this job; a second one must not begin beside it.
            job = await rig.RunAsync();
            Assert.Equal("Fehler", job.State);
            Assert.Contains("hängt noch", job.Error);
        }
        finally { isThawed.Set(); }

        TransferJob last;
        for (var end = DateTime.UtcNow.AddSeconds(30); (last = await rig.RunAsync()).State != "Completed" && DateTime.UtcNow < end;) await Task.Delay(200);
        Assert.True(last.State == "Completed", $"{last.State}: {last.Error}");
        Assert.Equal(9_700_010, last.SourceBytes);
    }

    [Fact]
    public async Task A_run_whose_source_hangs_can_be_cancelled()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated, source: new BackupObject { Kind = ObjectKind.Smb, Location = @"\\frozen.test\daten" });
        Directory.CreateDirectory(rig.Target.Location);
        using var isThawed = Freeze(rig.Get<SmbClientService>(), rig.Source);
        rig.Get<BackupTaskExecutor>().CancelPatience = TimeSpan.FromSeconds(1);
        using var cancel = new CancellationTokenSource();
        try
        {
            var run = rig.Get<BackupTaskExecutor>().ExecuteAsync(rig.Task, cancel.Token);
            await Task.Delay(1000);
            Assert.False(run.IsCompleted);
            rig.Store.UpdateJob(rig.Store.ReadOverview().TransferJobs.Single().Id, job => job.CancelRequested = true);
            cancel.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("Abgebrochen", rig.Store.ReadOverview().TransferJobs.Single().State);
        }
        finally { isThawed.Set(); }
    }

    [Fact]
    public async Task A_target_that_is_not_mounted_is_an_error_and_never_a_new_repository()
    {
        using var rig = CreateRig();
        Fill(rig.Source);
        await rig.RunSuccessfullyAsync();
        await rig.Get<RepositoryHost>().DisposeAsync();
        Directory.Move(rig.Target.Location, rig.Target.Location + "-weg");
        Directory.CreateDirectory(rig.Target.Location);
        var job = await rig.RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Empty(Directory.GetFileSystemEntries(rig.Target.Location));
    }
}
