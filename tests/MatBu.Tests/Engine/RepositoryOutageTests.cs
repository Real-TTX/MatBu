using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Tests.Engine;

/// <summary>Backups and restores of the deduplicated method when the line or the target is away in the middle of them.</summary>
public sealed class RepositoryOutageTests
{
    private const string WaitsForB = "Wartet auf Standort B";

    /// <summary>The line between the two, which a test can cut.</summary>
    private sealed class Line : DelegatingHandler
    {
        private volatile bool _isDown;

        public Line() : base(new SocketsHttpHandler()) { }

        public bool IsDown { get => _isDown; set => _isDown = value; }
        /// <summary>The request that cuts it.</summary>
        public Func<HttpRequestMessage, bool>? CutsAt { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (CutsAt?.Invoke(request) == true) (_isDown, CutsAt) = (true, null);
            return _isDown ? Task.FromException<HttpResponseMessage>(new HttpRequestException("The line is cut.")) : base.SendAsync(request, cancellationToken);
        }
    }

    private static SecondaryRig CreateRig(Line line)
    {
        var rig = new SecondaryRig(BackupMethod.Deduplicated, targetInstance: 1, network: line);
        Directory.CreateDirectory(rig.TargetFolder);
        for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(rig.Source, $"{i}.txt"), new string((char)('a' + i), 1000 + i));
        rig.OnSecondary<SecondaryConnectionWorker>().PollPause = rig.OnSecondary<SecondaryConnectionWorker>().RetryPause = TimeSpan.FromMilliseconds(100);
        rig.OnPrimary<SecondaryCommandService>().AwayAfter = TimeSpan.FromSeconds(2);
        return rig;
    }

    private static BackupObject Folder(SecondaryRig rig, long instance) => new()
    {
        Id = 60, InstanceId = instance, Name = "Rücksicherung", Kind = ObjectKind.LocalFolder, Location = Directory.CreateDirectory(rig.TargetFolder + "-restore").FullName
    };

    [Fact]
    public async Task A_backup_whose_line_is_cut_for_long_waits_and_goes_on_as_the_same_attempt()
    {
        var line = new Line();
        using var rig = CreateRig(line);
        rig.OnPrimary<SecondaryCommandService>().Patience = TimeSpan.FromSeconds(3);
        line.CutsAt = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/repository/v1/sessions/", StringComparison.Ordinal);

        var job = await rig.RunAsync();
        Assert.Equal(("Queued", WaitsForB, 1), (job.State, job.Phase, job.Attempt));
        Assert.Equal("Geplant", rig.Store.Query(data => data.Tasks.Single().State));

        line.IsDown = false;
        await LoneSecondary.UntilAsync(() => rig.OnPrimary<SecondaryCommandService>().IsInContact(rig.Store.Query(data => data.Instances.Single(item => item.Id == 2))), "It does not come back.");
        var again = await rig.RunSuccessfullyAsync();
        Assert.Equal((job.Id, 1), (again.Id, again.Attempt));
    }

    [Fact]
    public async Task A_restore_at_a_secondary_waits_for_the_line_and_goes_on_by_itself()
    {
        var line = new Line();
        using var rig = CreateRig(line);
        var version = await rig.RunSuccessfullyAsync();
        rig.OnPrimary<SecondaryCommandService>().Patience = TimeSpan.FromSeconds(3);
        line.IsDown = true;

        var id = rig.OnPrimary<RepositoryRestoreService>().Start(version, Folder(rig, 2), [], "zurück", 0);
        await LoneSecondary.UntilAsync(() => rig.Store.FindJob(id)!.Phase == WaitsForB, "It does not say what it waits for.");
        await LoneSecondary.UntilAsync(() => rig.Store.Query(data => data.JobSteps.Any(step => step.TransferJobId == id && step.Stage == "Verbindung")), "It does not wait.");
        Assert.Equal("Running", rig.Store.FindJob(id)!.State);

        line.IsDown = false;
        await LoneSecondary.UntilAsync(() => rig.Store.FindJob(id)!.State != "Running", "It does not go on.");
        Assert.Equal(("Completed", ""), (rig.Store.FindJob(id)!.State, rig.Store.FindJob(id)!.Error));
        BackupRig.AssertSame(BackupRig.ReadFolder(rig.Source), BackupRig.ReadFolder(Path.Combine(rig.TargetFolder + "-restore", "zurück")));
    }

    [Fact]
    public async Task A_restore_that_waits_can_be_cancelled()
    {
        var line = new Line();
        using var rig = CreateRig(line);
        var version = await rig.RunSuccessfullyAsync();
        rig.OnPrimary<SecondaryCommandService>().Patience = TimeSpan.FromSeconds(1);
        line.IsDown = true;

        var id = rig.OnPrimary<RepositoryRestoreService>().Start(version, Folder(rig, 2), [], "zurück", 0);
        await LoneSecondary.UntilAsync(() => rig.Store.FindJob(id)!.Phase == WaitsForB, "It does not wait.");
        rig.Store.UpdateJob(id, job => job.CancelRequested = true);

        await LoneSecondary.UntilAsync(() => rig.Store.FindJob(id)!.State == "Abgebrochen", "It still waits.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restore_on_the_primary_into_a_share_that_is_frozen_ends(bool isCancelled)
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        Directory.CreateDirectory(rig.Target.Location);
        rig.Write("a.txt", "eins"u8.ToArray());
        var version = await rig.RunSuccessfullyAsync();
        var target = new BackupObject { Id = 60, InstanceId = 1, Name = "Rücksicherung", Kind = ObjectKind.Smb, Location = @"\\frozen.test\daten" };
        using var isThawed = new ManualResetEventSlim();
        rig.Get<SmbClientService>().Sessions.Open = _ =>
        {
            isThawed.Wait();
            throw new IOException("gone");
        };
        var restores = rig.Get<RepositoryRestoreService>();
        restores.CancelPatience = TimeSpan.FromSeconds(1);
        if (!isCancelled) restores.StallWindow = TimeSpan.FromSeconds(2);
        try
        {
            var job = await RunAsync();
            if (isCancelled) Assert.Equal("Abgebrochen", job.State);
            else Assert.Equal(("Fehler", true), (job.State, job.Error.Contains("kommen keine Daten mehr")));
            // What was left behind may still write into this folder.
            restores.StallWindow = TimeSpan.FromSeconds(2);
            Assert.Contains("hängt noch", (await RunAsync(cancels: false)).Error);
        }
        finally { isThawed.Set(); }

        async Task<TransferJob> RunAsync(bool cancels = true)
        {
            var id = restores.Start(version, target, [], "zurück", 0);
            if (isCancelled && cancels)
            {
                await Task.Delay(1000);
                rig.Store.UpdateJob(id, job => job.CancelRequested = true);
            }
            await LoneSecondary.UntilAsync(() => rig.Store.FindJob(id)!.State != "Running", "It hangs.");
            return rig.Store.FindJob(id)!;
        }
    }
}
