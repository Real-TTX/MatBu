using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace MatBu.Tests;

/// <summary>
/// The business layer of the runs (history, run, cancel, protocol, dashboard, restore): who may do what, the filters and the rules of
/// cancelling, on a real store in a temporary folder.
/// </summary>
public sealed class RunsLogicTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "matbu-runs-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PersistentStore _store;
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

    public RunsLogicTests()
    {
        Directory.CreateDirectory(_directory);
        _store = new PersistentStore(new TestHostEnvironment(_directory));
        _store.Update(data =>
        {
            data.Users.Clear();
            data.Users.Add(new AppUser { Id = 1, UserName = "admin", Role = UserRole.Admin });
            data.Users.Add(new AppUser { Id = 2, UserName = "operator", Role = UserRole.Operator });
            data.Users.Add(new AppUser { Id = 3, UserName = "viewer", Role = UserRole.User });
            data.Objects.Clear();
            data.Objects.Add(new BackupObject { Id = 10, Name = "Fotos NAS", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Source, Location = "/src/fotos", InstanceId = 1 });
            data.Objects.Add(new BackupObject { Id = 11, Name = "Archiv", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = "/archive", InstanceId = 1 });
            data.Tasks.Clear();
            data.Tasks.Add(new BackupTask { Id = 20, Name = "Fotos", SourceId = 10, TargetId = 11, State = "Fehler" });
            data.Tasks.Add(new BackupTask { Id = 21, Name = "Akten", SourceId = 10, TargetId = 11 });
            data.JobLabels.Clear();
            data.JobLabels.Add(new JobLabel { Id = 30, Name = "Kunde Müller", Color = "#aa0000" });
            data.JobLabels.Add(new JobLabel { Id = 31, Name = "Intern", Color = "#00aa00" });
            data.BackupTaskLabels.Clear();
            data.BackupTaskLabels.Add(new BackupTaskLabel { Id = 1, BackupTaskId = 21, JobLabelId = 31 });
            data.TransferJobs.Clear();
            data.TransferJobs.Add(Run(100, 20, "Fotos", TransferJobLogic.Completed, Now.AddHours(-3), resolvedDestination: "/archive/fotos-1.tar",
                labels: """[{"Id":30,"Name":"Kunde Müller","Color":"#aa0000"}]"""));
            data.TransferJobs.Add(Run(101, 21, "Akten", TransferJobLogic.Failed, Now.AddHours(-2)));
            data.TransferJobs.Add(Run(102, 20, "Fotos", TransferJobLogic.Running, Now.AddMinutes(-1), transferId: "transfer-102"));
            data.JobSteps.Clear();
            data.JobSteps.Add(Step(1000, 100, 2, "Abschluss", "Completed", "Backup abgeschlossen", Now.AddHours(-3)));
            data.JobSteps.Add(Step(1001, 100, 1, "Start", "Started", "Backup gestartet", Now.AddHours(-3).AddMinutes(-5)));
            data.JobSteps.Add(Step(1002, 101, 1, "Fehler", "Failed", "Ziel nicht erreichbar", Now.AddHours(-2)));
            data.SecondaryCommands.Clear();
            data.SecondaryCommands.Add(new SecondaryCommand { Id = 1, InstanceId = 2, TransferId = "transfer-102", State = "Running" });
            data.SecondaryCommands.Add(new SecondaryCommand { Id = 2, InstanceId = 2, TransferId = "transfer-other", State = "Running" });
        });
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private Biz As(long? userId) => new(_store, userId is null ? null : _store.Read().Users.Single(user => user.Id == userId), _services);

    private Biz Anonymous => As(null);
    private Biz Admin => As(1);
    private Biz Operator => As(2);
    private Biz Viewer => As(3);

    [Fact]
    public async Task ReadingNeedsASignIn()
    {
        Assert.Throws<SignInRequiredException>(() => TransferJobLogic.History(Anonymous, new TransferJobFilter()));
        Assert.Throws<SignInRequiredException>(() => TransferJobLogic.List(Anonymous));
        Assert.Throws<SignInRequiredException>(() => TransferJobLogic.Get(Anonymous, 100));
        Assert.Throws<SignInRequiredException>(() => ProtocolLogic.List(Anonymous, new ProtocolFilter()));
        Assert.Throws<SignInRequiredException>(() => DashboardLogic.Overview(Anonymous));
        await Assert.ThrowsAsync<SignInRequiredException>(() => RestoreLogic.OpenAsync(Anonymous, 100, null, null, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<SignInRequiredException>(() => RestoreLogic.OpenFileAsync(Anonymous, 100, "a.txt", CancellationToken.None));
    }

    [Fact]
    public async Task TheRoleUserSeesNothingButTheRunsOfItsOwnComputers()
    {
        Assert.Equal(3, TransferJobLogic.History(Operator, new TransferJobFilter()).Rows.Count);
        Assert.Empty(TransferJobLogic.History(Viewer, new TransferJobFilter()).Rows);
        Assert.Null(TransferJobLogic.Get(Viewer, 100));
        Assert.Throws<ForbiddenException>(() => ProtocolLogic.List(Viewer, new ProtocolFilter()));
        Assert.Throws<ForbiddenException>(() => DashboardLogic.Overview(Viewer));
        await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenAsync(Viewer, 100, null, null, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenFileAsync(Viewer, 100, "a.txt", CancellationToken.None));

        _store.UpdateJob(100, job => job.OwnerUserId = 3);
        Assert.Equal([100], Ids(TransferJobLogic.History(Viewer, new TransferJobFilter())));
        Assert.Equal([100], TransferJobLogic.List(Viewer).Select(job => job.Id));
        // Where it lies on the server is nothing for people.
        Assert.DoesNotContain("/archive", System.Text.Json.JsonSerializer.Serialize(TransferJobLogic.Get(Viewer, 100)));
        Assert.DoesNotContain("/archive", System.Text.Json.JsonSerializer.Serialize(TransferJobLogic.List(Viewer)));
        Assert.Equal("/archive/fotos-1.tar", TransferJobLogic.Get(Operator, 100)!.ActualDestination);
        Assert.NotNull(TransferJobLogic.Get(Viewer, 100));
        Assert.Throws<ForbiddenException>(() => ProtocolLogic.List(Viewer, new ProtocolFilter()));
    }

    [Fact]
    public async Task TheFilesOfAPersonAreForThatPersonAlone()
    {
        _store.Update(data =>
        {
            data.TransferJobs.Single(job => job.Id == 100).OwnerUserId = 3;
            data.JobSteps.Add(Step(1500, 100, 3, Ownership.HintStage, "Warning", "Nicht lesbar: Tagebuch.docx", Now));
        });

        foreach (var other in new[] { Admin, Operator })
        {
            // That it was backed up is no secret, what is in it is.
            Assert.DoesNotContain(TransferJobLogic.Get(other, 100)!.Steps, step => step.Message.Contains("Tagebuch"));
            Assert.Equal(2, TransferJobLogic.Get(other, 100)!.Steps.Count);
            Assert.DoesNotContain(ProtocolLogic.List(other, new ProtocolFilter()).Entries, entry => entry.Step.Message.Contains("Tagebuch"));
            await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenAsync(other, 100, null, null, null, null, CancellationToken.None));
            await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenAsync(other, 0, 20, null, null, null, CancellationToken.None));
            await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.OpenFileAsync(other, 100, "a.txt", CancellationToken.None));
            await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.RestoreAsync(other, 100, 11, ["a.txt"], null, CancellationToken.None));
        }
        Assert.Contains(TransferJobLogic.Get(Viewer, 100)!.Steps, step => step.Message.Contains("Tagebuch"));
        Assert.NotNull(await RestoreLogic.OpenAsync(Viewer, 100, null, null, null, null, CancellationToken.None));
    }

    [Fact]
    public void TheDashboardShowsWhatRuns()
    {
        Assert.Single(DashboardLogic.Overview(Operator).ActiveJobs);
    }

    [Fact]
    public void History_FiltersByStateTagAndSearch()
    {
        Assert.Equal([101], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(State: "Fehler"))));
        Assert.Equal(3, TransferJobLogic.History(Operator, new TransferJobFilter(State: "Alle")).Rows.Count);
        Assert.Equal(3, TransferJobLogic.History(Operator, new TransferJobFilter(State: "")).Rows.Count);

        // The tag of a run is the one it had when it ran; without a snapshot the job's tags of today.
        Assert.Equal([100], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(LabelId: 30))));
        Assert.Equal([101], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(LabelId: 31))));

        Assert.Equal([101], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(Search: "  akten "))));
        Assert.Equal([100], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(Search: "fotos-1.tar"))));
        Assert.Equal([100], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(Search: "müller"))));
        Assert.Equal([102], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(Search: "#102"))));
        Assert.Equal(3, TransferJobLogic.History(Operator, new TransferJobFilter(Search: "Fotos NAS")).Rows.Count);
    }

    [Fact]
    public void History_SortsByLastChangeOrByJob()
    {
        Assert.Equal([102, 101, 100], Ids(TransferJobLogic.History(Operator, new TransferJobFilter())));
        Assert.Equal([101, 102, 100], Ids(TransferJobLogic.History(Operator, new TransferJobFilter(Sort: "task"))));
        Assert.Equal(["Intern", "Kunde Müller"], TransferJobLogic.History(Operator, new TransferJobFilter()).Labels.Select(label => label.Name));
    }

    [Fact]
    public void List_NarrowsToIdsAndState()
    {
        Assert.Equal([102, 100], TransferJobLogic.List(Operator, ids: [100, 102, 999]).Select(job => job.Id));
        Assert.Equal([102], TransferJobLogic.List(Operator, state: "running").Select(job => job.Id));
        Assert.Equal(3, TransferJobLogic.List(Operator).Count);
    }

    [Fact]
    public void Get_ReturnsTheStepsInTheirOrderAndResolvesTheRoute()
    {
        var run = TransferJobLogic.Get(Operator, 100)!;
        Assert.Equal([1001, 1000], run.Steps.Select(step => step.Id));
        Assert.Equal("Fotos NAS", run.Source.ObjectName);
        Assert.Equal("Archiv", run.Target.ObjectName);
        Assert.Equal("Primary", run.Target.InstanceName);
        Assert.Equal("/archive/fotos-1.tar", run.ActualDestination);
        Assert.False(run.IsCrossInstance);
        Assert.Null(TransferJobLogic.Get(Operator, 999));
    }

    [Fact]
    public void Cancel_IsForEditorsOnly()
    {
        Assert.Throws<SignInRequiredException>(() => TransferJobLogic.Cancel(Anonymous, 102));
        Assert.Throws<ForbiddenException>(() => TransferJobLogic.Cancel(Viewer, 102));
        Assert.False(Job(102).CancelRequested);
    }

    [Fact]
    public void Cancel_AsksARunningRunAndItsSecondaryCommandsToStop()
    {
        Assert.Equal(CancelOutcome.Requested, TransferJobLogic.Cancel(Operator, 102));

        var job = Job(102);
        Assert.True(job.CancelRequested);
        Assert.Equal(JobPhase.Cancelling, job.Phase);
        Assert.Equal(TransferJobLogic.Running, job.State);
        Assert.Equal(2, job.UpdateUserId);
        var commands = _store.Read().SecondaryCommands;
        Assert.True(commands.Single(command => command.Id == 1).CancelRequested);
        Assert.False(commands.Single(command => command.Id == 2).CancelRequested);

        // Asking again changes nothing and is no error.
        Assert.Equal(CancelOutcome.Requested, TransferJobLogic.Cancel(Admin, 102));
    }

    [Fact]
    public void Cancel_AlsoARunThatWaitsForItsSecondary()
    {
        _store.UpdateJob(102, job => job.State = TransferJobLogic.Waiting);
        Assert.Equal(CancelOutcome.Requested, TransferJobLogic.Cancel(Operator, 102));
        Assert.True(Job(102).CancelRequested);
        Assert.Contains(TransferJobLogic.Waiting, TransferJobLogic.States);
    }

    /// <summary>It is no failure, so nothing else would tell the monitoring that there is no backup.</summary>
    [Theory]
    [InlineData(50, "Wartet auf Standort B", true)]
    [InlineData(61, "Wartet auf Standort B", false)]
    [InlineData(61, JobPhase.Queued, true)]
    public void Health_ARunThatWaitsForItsSiteForMoreThanAnHourRaisesAnAlarm(int minutes, string phase, bool isHealthy)
    {
        _store.Update(data =>
        {
            data.Tasks.Clear();
            data.TransferJobs.Clear();
            data.TransferJobs.Add(new TransferJob { Id = 103, TaskId = 20, State = TransferJobLogic.Waiting, Phase = phase, UpdateDate = Now.AddMinutes(-minutes) });
        });

        var (healthy, payload) = MonitoringLogic.Health(Admin, null);

        Assert.Equal(isHealthy, healthy);
        Assert.Equal(isHealthy ? 0 : 1, JsonSerializer.SerializeToElement(payload).GetProperty("jobs").GetProperty("waiting").GetInt32());
    }

    [Fact]
    public void Cancel_OnlyARunningRun()
    {
        Assert.Equal(CancelOutcome.NotRunning, TransferJobLogic.Cancel(Admin, 100));
        Assert.Equal(CancelOutcome.NotRunning, TransferJobLogic.Cancel(Admin, 101));
        Assert.Equal(CancelOutcome.NotFound, TransferJobLogic.Cancel(Admin, 999));
        Assert.False(Job(100).CancelRequested);
        Assert.False(Job(101).CancelRequested);
    }

    [Fact]
    public void RetryTask_IsForEditorsAndSchedulesTheJob()
    {
        Assert.Throws<ForbiddenException>(() => TransferJobLogic.RetryTask(Viewer, 21));
        Assert.Equal("Bereit", _store.Read().Tasks.Single(task => task.Id == 21).State);

        TransferJobLogic.RetryTask(Operator, 21);
        var task = _store.Read().Tasks.Single(item => item.Id == 21);
        Assert.Equal("Geplant", task.State);
        Assert.Null(task.NextRetryDate);
        Assert.Equal(2, task.UpdateUserId);

        Assert.Throws<BizException>(() => TransferJobLogic.RetryTask(Operator, 999));
    }

    [Fact]
    public void Protocol_FiltersAndSorts()
    {
        var all = ProtocolLogic.List(Operator, new ProtocolFilter());
        Assert.Equal([1002, 1000, 1001], all.Entries.Select(entry => entry.Step.Id));
        Assert.Equal(["Abschluss", "Fehler", "Start"], all.Stages);
        Assert.Equal(["Completed", "Failed", "Started"], all.States);

        Assert.Equal([1001, 1000, 1002], ProtocolLogic.List(Operator, new ProtocolFilter(Sort: "oldest")).Entries.Select(entry => entry.Step.Id));
        Assert.Equal([1002], ProtocolLogic.List(Operator, new ProtocolFilter(State: "failed")).Entries.Select(entry => entry.Step.Id));
        Assert.Equal([1001], ProtocolLogic.List(Operator, new ProtocolFilter(Stage: "Start", State: "Alle")).Entries.Select(entry => entry.Step.Id));
        Assert.Equal([1002], ProtocolLogic.List(Operator, new ProtocolFilter(Search: "erreichbar")).Entries.Select(entry => entry.Step.Id));
        Assert.Equal("Akten", ProtocolLogic.List(Operator, new ProtocolFilter(Search: "Akten")).Entries.Single().JobName);
    }

    [Fact]
    public void Dashboard_CountsTheLastDay()
    {
        var overview = DashboardLogic.Overview(Operator);
        Assert.Equal([102], overview.ActiveJobs.Select(job => job.Id));
        Assert.Equal(1, overview.CompletedBackups24Hours);
        Assert.Equal(1, overview.FailedJobs24Hours);
        Assert.Equal(7, overview.ActivityDays.Count);
        Assert.Equal(3, overview.RecentJobs.Count);
        Assert.Equal(2, overview.ObjectCount);
        Assert.Equal(1, overview.OnlineInstances);
        Assert.All(overview.Tasks, task => Assert.True(task.CanBrowse));
        Assert.True(overview.Tasks.Single(task => task.Task.Id == 20).Storage.HasBackup);
    }

    /// <summary>The page asks for exactly the runs it lists; it would reload again and again otherwise.</summary>
    [Fact]
    public void Dashboard_AlsoListsARunThatWaits()
    {
        Operator.Store.UpdateJob(101, job => job.State = TransferJobLogic.Waiting);

        Assert.Equal([102, 101], DashboardLogic.Overview(Operator).ActiveJobs.Select(job => job.Id).OrderDescending());
        Assert.Equal([102, 101], TransferJobLogic.List(Operator, state: "Running,Queued").Select(job => job.Id).OrderDescending());
    }

    [Fact]
    public async Task Restore_IsForEditorsOnly()
    {
        await Assert.ThrowsAsync<ForbiddenException>(() => RestoreLogic.RestoreAsync(Viewer, 100, 11, ["a.txt"], null, CancellationToken.None));
        await Assert.ThrowsAsync<SignInRequiredException>(() => RestoreLogic.RestoreAsync(Anonymous, 100, 11, ["a.txt"], null, CancellationToken.None));
    }

    [Fact]
    public async Task Restore_ChecksVersionTargetAndSelectionBeforeTheEngine()
    {
        var missingVersion = await Assert.ThrowsAsync<BizException>(() => RestoreLogic.RestoreAsync(Operator, 999, 11, ["a.txt"], null, CancellationToken.None));
        Assert.Contains("nicht gefunden", missingVersion.Message);

        // Only a target that is no pure source can take a restore.
        var sourceAsTarget = await Assert.ThrowsAsync<BizException>(() => RestoreLogic.RestoreAsync(Operator, 100, 10, ["a.txt"], null, CancellationToken.None));
        Assert.Equal("RestoreTargetId", sourceAsTarget.Field);

        await Assert.ThrowsAsync<BizException>(() => RestoreLogic.RestoreAsync(Operator, 100, 11, [" "], null, CancellationToken.None));

        _store.Update(data => data.TransferJobs.Single(job => job.Id == 100).RetentionExpired = true);
        var expired = await Assert.ThrowsAsync<BizException>(() => RestoreLogic.RestoreAsync(Admin, 100, 11, ["a.txt"], null, CancellationToken.None));
        Assert.Contains("Retention", expired.Message);
    }

    [Fact]
    public async Task Explorer_ShowsAJobWithoutVersionsAndNothingForAnUnknownOne()
    {
        var explorer = await RestoreLogic.OpenAsync(Operator, 0, 21, null, null, null, CancellationToken.None);
        Assert.NotNull(explorer);
        Assert.Null(explorer.Version);
        Assert.Equal("Akten", explorer.Task.Name);
        Assert.Equal([11], explorer.Targets.Select(target => target.Id));

        Assert.Null(await RestoreLogic.OpenAsync(Operator, 0, 999, null, null, null, CancellationToken.None));
        Assert.Null(await RestoreLogic.OpenAsync(Operator, 101, null, null, null, null, CancellationToken.None));
        Assert.Null(await RestoreLogic.OpenFileAsync(Operator, 999, "a.txt", CancellationToken.None));
    }

    [Fact]
    public void Explorer_SortsFoldersFirst()
    {
        var entries = new List<Services.RestoreBrowserEntry>
        {
            new("b.txt", "b.txt", false, 10, Now.AddDays(-1)),
            new("Ordner", "Ordner", true, 0, Now.AddDays(-5)),
            new("a.txt", "a.txt", false, 500, Now.AddDays(-3)),
        };

        Assert.Equal(["Ordner", "a.txt", "b.txt"], RestoreLogic.Sort(entries, null).Select(entry => entry.Name));
        Assert.Equal(["Ordner", "a.txt", "b.txt"], RestoreLogic.Sort(entries, RestoreLogic.SortBySize).Select(entry => entry.Name));
        Assert.Equal(["Ordner", "b.txt", "a.txt"], RestoreLogic.Sort(entries, RestoreLogic.SortByModified).Select(entry => entry.Name));
        Assert.Equal(["a.txt"], RestoreLogic.Search(entries, " A.T ").Select(entry => entry.Name));
        Assert.Equal(["Backup", "daten", "2026"], RestoreLogic.Breadcrumbs("daten/2026").Select(item => item.Label));
    }

    [Fact]
    public void RunFormat_WritesGermanNumbersWithoutCultureData()
    {
        // MatBu runs with invariant globalization: the format may not depend on culture data (and matches the live scripts).
        Assert.Equal("512 B", RunFormat.Bytes(512));
        Assert.Equal("1,5 KiB", RunFormat.Bytes(1536));
        Assert.Equal("1.023,9 KiB", RunFormat.Bytes(1024 * 1024 - 100));
        Assert.Equal("2,50 GiB", RunFormat.Bytes(2_684_354_560));
        Assert.Equal("1,5 MB/s", RunFormat.Speed(1_572_864));
        Assert.Equal("—", RunFormat.Speed(0));
        Assert.Equal("42,0%", RunFormat.Percent(42));
        Assert.Equal("1Std 2Min", RunFormat.Duration(3725));
        Assert.Equal("Fertig", RunFormat.Remaining(Run(1, 1, "x", TransferJobLogic.Completed, Now)));
        Assert.Equal("offline", RunFormat.StateClass(TransferJobLogic.Cancelled));

        // The overall progress of the run page follows the stage at the front, like job-detail-live.js.
        var reading = Run(2, 1, "x", TransferJobLogic.Running, Now);
        reading.BytesRead = 50;
        reading.EstimatedSourceBytes = 100;
        reading.EstimatedStoredBytes = 60;
        Assert.Equal(50, RunFormat.OverallProgress(reading, isCrossInstance: false));
        reading.BytesWritten = 15;
        Assert.Equal(25, RunFormat.OverallProgress(reading, isCrossInstance: false));
        reading.State = TransferJobLogic.Completed;
        Assert.Equal(100, RunFormat.OverallProgress(reading, isCrossInstance: false));
    }

    [Fact]
    public void A_deduplicated_run_counts_what_it_compared_not_what_was_new()
    {
        // Almost nothing has changed: three quarters are done although hardly anything was written.
        var run = Run(1, 1, "x", TransferJobLogic.Running, Now);
        run.Method = BackupMethod.Deduplicated;
        (run.TotalBytes, run.BytesTransferred, run.BytesRead, run.BytesWritten, run.SpeedBytesPerSecond) = (4000, 3000, 2048, 10, 100);
        Assert.Equal(75, RunFormat.Progress(run));
        Assert.Equal(75, RunFormat.OverallProgress(run, isCrossInstance: true));
        Assert.Equal("10Sek", RunFormat.Remaining(run));
        Assert.Equal("Verglichen 2,9 KiB · gelesen 2,0 KiB · neu gespeichert 10 B", RunFormat.Pipeline(run));

        // The first version while its size is still being added up.
        run.TotalBytes = 0;
        Assert.Equal(("—", "—"), (RunFormat.Percentage(run, RunFormat.Progress(run)), RunFormat.Remaining(run)));
        Assert.Equal("2,9 KiB, der Umfang wird noch gezählt", RunFormat.Compared(run));

        // Nobody counts what Proxmox saves, and once a run has ended nothing follows any more.
        var proxmox = new TransferJob { Method = BackupMethod.Deduplicated, SourceObjectKind = nameof(ObjectKind.Proxmox), State = TransferJobLogic.Running };
        Assert.Equal(RunFormat.Pipeline(proxmox), RunFormat.Compared(proxmox));
        Assert.StartsWith("Proxmox sichert selbst", RunFormat.Pipeline(proxmox));
        (proxmox.State, proxmox.SourceBytes, proxmox.StoredBytes) = (TransferJobLogic.Failed, 3000, 1500);
        Assert.Equal("Verglichen 2,9 KiB · neu gespeichert 1,5 KiB", RunFormat.Pipeline(proxmox));

        // A version Proxmox has sent on its own has no figures of a transfer.
        var sent = Run(2, 0, "x", TransferJobLogic.Completed, Now);
        sent.Method = BackupMethod.Deduplicated;
        (sent.SourceBytes, sent.StoredBytes, sent.WarningCount) = (4096, 1024, 1);
        Assert.Equal("Verglichen 4,0 KiB · neu gespeichert 1,0 KiB", RunFormat.Pipeline(sent));
        Assert.Equal("1 Hinweis", RunFormat.Warnings(sent));
    }

    private TransferJob Job(long id) => _store.Read().TransferJobs.Single(job => job.Id == id);

    private static long[] Ids(TransferJobHistory history) => history.Rows.Select(row => row.Job.Id).ToArray();

    private static TransferJob Run(long id, long taskId, string taskName, string state, DateTimeOffset updated, string resolvedDestination = "", string labels = "[]", string transferId = "") => new()
    {
        Id = id,
        TaskId = taskId,
        TaskName = taskName,
        State = state,
        TransferId = transferId,
        SourceObjectId = 10,
        TargetObjectId = 11,
        SourceInstanceId = 1,
        TargetInstanceId = 1,
        SourceObjectKind = "LocalFolder",
        TargetObjectKind = "LocalFolder",
        ResolvedDestination = resolvedDestination,
        LabelSnapshotJson = labels,
        SourceBytes = 1000,
        CreateDate = updated.AddMinutes(-10),
        UpdateDate = updated,
    };

    private static JobStep Step(long id, long runId, int sequence, string stage, string state, string message, DateTimeOffset created) => new()
    {
        Id = id,
        TransferJobId = runId,
        Sequence = sequence,
        Stage = stage,
        State = state,
        Message = message,
        CreateDate = created,
        UpdateDate = created,
    };

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }
}
