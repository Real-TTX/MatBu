using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace MatBu.Tests;

/// <summary>The rules and permissions of the backup jobs (BackupTaskLogic) on a store in a temporary folder.</summary>
public sealed class BackupTaskLogicTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "matbu-task-logic-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PersistentStore _store;
    private readonly ServiceProvider _services;
    private readonly AppUser _admin = new() { Id = 1, UserName = "admin", Role = UserRole.Admin };
    private readonly AppUser _operator = new() { Id = 2, UserName = "operator", Role = UserRole.Operator };
    private readonly AppUser _viewer = new() { Id = 3, UserName = "viewer", Role = UserRole.User };
    private const long SourceId = 100;
    private const long TargetId = 101;
    private const long OtherSourceId = 102;
    private const long LabelId = 200;

    public BackupTaskLogicTests()
    {
        Directory.CreateDirectory(_directory);
        var environment = new TestHostEnvironment(_directory);
        _store = new PersistentStore(environment);
        _services = new ServiceCollection().AddSingleton(new GeneralSettingsStore(environment)).BuildServiceProvider();
        var now = DateTimeOffset.UtcNow;
        _store.Update(data =>
        {
            data.Objects.Add(new BackupObject { Id = SourceId, Name = "Daten", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Source, Location = Path.Combine(_directory, "source"), InstanceId = 1, CreateDate = now, UpdateDate = now });
            data.Objects.Add(new BackupObject { Id = TargetId, Name = "Sicherung", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = Path.Combine(_directory, "target"), InstanceId = 1, CreateDate = now, UpdateDate = now });
            data.Objects.Add(new BackupObject { Id = OtherSourceId, Name = "Fotos", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Both, Location = Path.Combine(_directory, "photos"), InstanceId = 1, CreateDate = now, UpdateDate = now });
            data.JobLabels.Add(new JobLabel { Id = LabelId, Name = "Kunde A", Color = "#0b7f8a", CreateDate = now, UpdateDate = now });
        });
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Save_CreatesTheJobWithNormalizedValuesAuditAndNextRun()
    {
        var input = ValidTask();
        input.Name = "  Nachtsicherung  ";
        input.Method = BackupMethod.Full;
        input.Compression = BackupCompression.Balanced;
        input.ChunkSizeMiB = 8;
        input.Schedule = "Daily 03:30";
        input.State = "Läuft";
        input.SourceSelectionJson = """["a/b", "a", "../x"]""";
        input.LabelIds = [LabelId, LabelId];

        var saved = BackupTaskLogic.Save(As(_operator), null, input);

        var stored = _store.Read().Tasks.Single(task => task.Id == saved.Id);
        Assert.Equal("Nachtsicherung", stored.Name);
        Assert.Equal(0, stored.ChunkSizeMiB);
        Assert.Equal(BackupCompression.Balanced, stored.Compression);
        Assert.Equal("Täglich · 03:30", stored.Schedule);
        Assert.Equal("Bereit", stored.State);
        Assert.Equal("""["a"]""", stored.SourceSelectionJson);
        Assert.Equal(_operator.Id, stored.CreateUserId);
        Assert.Equal(_operator.Id, stored.UpdateUserId);
        Assert.NotNull(stored.NextRunDate);
        Assert.Equal(new[] { LabelId }, _store.Read().BackupTaskLabels.Where(item => item.BackupTaskId == saved.Id).Select(item => item.JobLabelId));
        Assert.Equal(new[] { LabelId }, saved.LabelIds);
    }

    [Fact]
    public void Save_ADisabledJobHasNoNextRun_AndBlockMethodsDropTheCompression()
    {
        var input = ValidTask();
        input.Enabled = false;
        input.Method = BackupMethod.ReverseIncremental;
        input.Compression = BackupCompression.Maximum;
        input.ChunkSizeMiB = 16;

        var saved = BackupTaskLogic.Save(As(_admin), null, input);

        Assert.Null(saved.NextRunDate);
        Assert.Equal(BackupCompression.None, saved.Compression);
        Assert.Equal(16, saved.ChunkSizeMiB);
    }

    [Theory]
    [InlineData(nameof(BackupTask.Name))]
    [InlineData(nameof(BackupTask.ChunkSizeMiB))]
    [InlineData(nameof(BackupTask.MaxRetryAttempts))]
    [InlineData(nameof(BackupTask.RetryDelayMinutes))]
    [InlineData(nameof(BackupTask.Schedule))]
    [InlineData(nameof(BackupTask.LabelIds))]
    [InlineData(nameof(BackupTask.SourceId))]
    [InlineData(nameof(BackupTask.TargetId))]
    public void Save_RejectsABrokenRuleAtItsField(string field)
    {
        var input = ValidTask();
        switch (field)
        {
            case nameof(BackupTask.Name): input.Name = "   "; break;
            case nameof(BackupTask.ChunkSizeMiB): input.Method = BackupMethod.Differential; input.ChunkSizeMiB = 5; break;
            case nameof(BackupTask.MaxRetryAttempts): input.MaxRetryAttempts = 21; break;
            case nameof(BackupTask.RetryDelayMinutes): input.RetryDelayMinutes = 0; break;
            case nameof(BackupTask.Schedule): input.Schedule = "irgendwann"; break;
            case nameof(BackupTask.LabelIds): input.LabelIds = [999]; break;
            case nameof(BackupTask.SourceId): input.SourceId = TargetId; input.TargetId = OtherSourceId; break;
            case nameof(BackupTask.TargetId): input.TargetId = SourceId; break;
        }

        var exception = Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(_admin), null, input));

        Assert.Equal(field, exception.Field);
        Assert.Empty(_store.Read().Tasks);
    }

    [Fact]
    public void Save_RejectsTheSameObjectAsSourceAndTarget()
    {
        var input = ValidTask();
        input.SourceId = OtherSourceId;
        input.TargetId = OtherSourceId;

        var exception = Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(_admin), null, input));

        Assert.Equal(nameof(BackupTask.TargetId), exception.Field);
    }

    [Fact]
    public void Save_ChecksTheConsistencyRules()
    {
        var input = ValidTask();
        input.ConsistencyMode = BackupConsistencyMode.DockerExec;
        input.ConsistencyContainerNames = "db";

        var notFull = Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(_admin), null, input));
        Assert.Equal(nameof(BackupTask.ConsistencyMode), notFull.Field);

        input.Method = BackupMethod.Full;
        var noCommand = Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(_admin), null, input));
        Assert.Equal(nameof(BackupTask.PreBackupCommand), noCommand.Field);

        input.PreBackupCommand = " pg_start_backup ";
        var saved = BackupTaskLogic.Save(As(_admin), null, input);
        Assert.Equal("pg_start_backup", saved.PreBackupCommand);
    }

    [Fact]
    public void ARoleUserNeitherSeesNorChangesJobs()
    {
        var id = BackupTaskLogic.Save(As(_admin), null, ValidTask()).Id;
        var viewer = As(_viewer);

        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.All(viewer));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.Get(viewer, id));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.List(viewer, new BackupTaskQuery()));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.Save(viewer, null, ValidTask()));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.Save(viewer, id, ValidTask()));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.RunNow(viewer, id));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.Delete(viewer, id));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.GetForEdit(viewer, id));
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.FormOptions(viewer));
        Assert.Single(_store.Read().Tasks);
    }

    [Fact]
    public void WithoutSignInNothingIsRead()
    {
        var anonymous = As(null);

        Assert.Throws<SignInRequiredException>(() => BackupTaskLogic.All(anonymous));
        Assert.Throws<SignInRequiredException>(() => BackupTaskLogic.List(anonymous, new BackupTaskQuery()));
        Assert.Throws<SignInRequiredException>(() => BackupTaskLogic.Save(anonymous, null, ValidTask()));
    }

    [Fact]
    public void AnOperatorNeitherSeesNorChangesTheConsistencyHooks()
    {
        var input = ValidTask();
        input.Method = BackupMethod.Full;
        input.ConsistencyMode = BackupConsistencyMode.DockerExec;
        input.ConsistencyContainerNames = "db";
        input.PreBackupCommand = "freeze";
        input.PostBackupCommand = "thaw";
        var id = BackupTaskLogic.Save(As(_admin), null, input).Id;
        var operatorBiz = As(_operator);

        var seen = BackupTaskLogic.Get(operatorBiz, id)!;
        Assert.Equal("", seen.PreBackupCommand);
        Assert.Equal("", seen.PostBackupCommand);
        Assert.All(BackupTaskLogic.All(operatorBiz), task => Assert.Equal("", task.PreBackupCommand));
        Assert.Equal("", BackupTaskLogic.GetForEdit(operatorBiz, id)!.Task.PostBackupCommand);
        Assert.Equal("freeze", BackupTaskLogic.Get(As(_admin), id)!.PreBackupCommand);

        // Saving what the operator sees (blank commands, same consistency settings) keeps the commands of the administrator.
        seen.Name = "Umbenannt";
        var saved = BackupTaskLogic.Save(operatorBiz, id, seen);
        Assert.Equal("", saved.PreBackupCommand);
        var stored = _store.Read().Tasks.Single(task => task.Id == id);
        Assert.Equal("Umbenannt", stored.Name);
        Assert.Equal("freeze", stored.PreBackupCommand);
        Assert.Equal("thaw", stored.PostBackupCommand);
        Assert.Equal(_operator.Id, stored.UpdateUserId);

        // Changing the consistency settings is for administrators only.
        seen.ConsistencyMode = BackupConsistencyMode.None;
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.Save(operatorBiz, id, seen));
        var newWithHooks = ValidTask();
        newWithHooks.Method = BackupMethod.Full;
        newWithHooks.ConsistencyMode = BackupConsistencyMode.DockerPause;
        newWithHooks.ConsistencyContainerNames = "db";
        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.Save(operatorBiz, null, newWithHooks));
    }

    [Fact]
    public void AnOperatorCannotSetCommandsOnANewJob()
    {
        var input = ValidTask();
        input.PreBackupCommand = "rm -rf /";

        var saved = BackupTaskLogic.Save(As(_operator), null, input);

        Assert.Equal("", _store.Read().Tasks.Single(task => task.Id == saved.Id).PreBackupCommand);
    }

    [Fact]
    public void Save_ReplacesTheTagsAndKeepsTheOnesThatStay()
    {
        var biz = As(_admin);
        var second = JobLabelLogic.Save(biz, null, "Kunde B", "#aa3300");
        var input = ValidTask();
        input.LabelIds = [LabelId];
        var id = BackupTaskLogic.Save(biz, null, input).Id;
        var firstAssignment = _store.Read().BackupTaskLabels.Single(item => item.BackupTaskId == id);

        input.LabelIds = [LabelId, second];
        BackupTaskLogic.Save(biz, id, input);

        var assignments = _store.Read().BackupTaskLabels.Where(item => item.BackupTaskId == id).ToList();
        Assert.Equal(2, assignments.Count);
        Assert.Contains(assignments, item => item.Id == firstAssignment.Id && item.JobLabelId == LabelId);

        input.LabelIds = [];
        BackupTaskLogic.Save(biz, id, input);
        Assert.DoesNotContain(_store.Read().BackupTaskLabels, item => item.BackupTaskId == id);
    }

    [Fact]
    public void Save_OfAJobThatIsGoneIsABrokenRule()
    {
        Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(_admin), 4711, ValidTask()));
    }

    [Fact]
    public void Delete_RemovesTheJobAndItsTagAssignments()
    {
        var biz = As(_operator);
        var input = ValidTask();
        input.LabelIds = [LabelId];
        var id = BackupTaskLogic.Save(biz, null, input).Id;

        Assert.True(BackupTaskLogic.Delete(biz, id));
        Assert.False(BackupTaskLogic.Delete(biz, id));

        var data = _store.Read();
        Assert.Empty(data.Tasks);
        Assert.Empty(data.BackupTaskLabels);
    }

    [Fact]
    public void RunNow_PlansOnceAndReportsAJobThatIsAlreadyPlannedOrGone()
    {
        var biz = As(_operator);
        var id = BackupTaskLogic.Save(biz, null, ValidTask()).Id;

        Assert.Equal(RunNowResult.Planned, BackupTaskLogic.RunNow(biz, id));
        Assert.Equal(BackupTaskLogic.PlannedState, _store.Read().Tasks.Single().State);
        Assert.Equal(RunNowResult.AlreadyPlanned, BackupTaskLogic.RunNow(biz, id));
        Assert.Equal(RunNowResult.NotFound, BackupTaskLogic.RunNow(biz, 4711));
    }

    [Fact]
    public void List_FiltersSortsAndPages()
    {
        var biz = As(_admin);
        for (var number = 1; number <= 12; number++)
        {
            var input = ValidTask();
            input.Name = $"Job {number:00}";
            input.LabelIds = number % 2 == 0 ? [LabelId] : [];
            BackupTaskLogic.Save(biz, null, input);
        }

        var firstPage = BackupTaskLogic.List(biz, new BackupTaskQuery());
        Assert.Equal(12, firstPage.TotalItems);
        Assert.Equal(2, firstPage.TotalPages);
        Assert.Equal(10, firstPage.Items.Count);
        Assert.Equal("Job 01", firstPage.Items[0].Task.Name);
        Assert.Equal("Daten", firstPage.Items[0].SourceName);
        Assert.Equal("Primary", firstPage.Items[0].TargetInstanceName);

        var secondPage = BackupTaskLogic.List(biz, new BackupTaskQuery(PageNumber: 2));
        Assert.Equal(new[] { "Job 11", "Job 12" }, secondPage.Items.Select(row => row.Task.Name));

        var tagged = BackupTaskLogic.List(biz, new BackupTaskQuery(LabelId: LabelId));
        Assert.Equal(6, tagged.TotalItems);
        Assert.All(tagged.Items, row => Assert.Equal("Kunde A", Assert.Single(row.Labels).Name));

        Assert.Equal("Job 07", Assert.Single(BackupTaskLogic.List(biz, new BackupTaskQuery(Search: " job 07 ")).Items).Task.Name);
        Assert.Equal(0, BackupTaskLogic.List(biz, new BackupTaskQuery(StatusFilter: "Fehler")).TotalItems);
        Assert.Equal(12, BackupTaskLogic.List(biz, new BackupTaskQuery(StatusFilter: "Bereit")).TotalItems);
        Assert.Equal("Job 12", BackupTaskLogic.List(biz, new BackupTaskQuery(Sort: BackupTaskLogic.SortByUpdated)).Items[0].Task.Name);
    }

    [Theory]
    [InlineData("Running", "Wartet auf Standort B", "Wartet auf Standort B")]
    [InlineData("Queued", "Wartet auf Standort B", "Wartet auf Standort B")]
    [InlineData("Running", "Überträgt", null)]
    [InlineData("Fehler", "Wartet auf Standort B", null)]
    public void The_list_says_when_a_run_waits_for_a_site(string state, string phase, string? expected)
    {
        var biz = As(_admin);
        var input = ValidTask();
        input.Name = "Fotos";
        BackupTaskLogic.Save(biz, null, input);
        var id = BackupTaskLogic.List(biz, new BackupTaskQuery()).Items.Single().Task.Id;
        biz.Store.Update(data => data.TransferJobs.Add(new TransferJob { Id = 7, TaskId = id, State = state, Phase = phase, SourceInstanceName = "Standort B", TargetInstanceName = "Primary" }));

        Assert.Equal(expected, BackupTaskLogic.List(biz, new BackupTaskQuery()).Items.Single().WaitingPhase);
    }

    [Fact]
    public void TheFormSavesTheScheduleFromItsParts()
    {
        var biz = As(_admin);
        var edit = BackupTaskLogic.GetForEdit(biz, null)!;
        edit.Task.Name = "Wochenende";
        edit.Task.SourceId = SourceId;
        edit.Task.TargetId = TargetId;
        var weekly = new ScheduleChoice(ScheduleChoice.WeeklyKind, 0, "Hours", "04:15", [nameof(DayOfWeek.Sunday), nameof(DayOfWeek.Saturday)]);

        var saved = BackupTaskLogic.Save(biz, null, edit with { Schedule = weekly, SourcePaths = ["Bilder", "Bilder/2024"] });

        Assert.Equal("Wöchentlich · Sa, So 04:15", saved.Schedule);
        Assert.Equal("""["Bilder"]""", saved.SourceSelectionJson);
        var reloaded = BackupTaskLogic.GetForEdit(biz, saved.Id)!;
        Assert.Equal(ScheduleChoice.WeeklyKind, reloaded.Schedule.Kind);
        Assert.Equal("04:15", reloaded.Schedule.Time);
        Assert.Equal(new[] { nameof(DayOfWeek.Saturday), nameof(DayOfWeek.Sunday) }, reloaded.Schedule.Weekdays);

        var noDays = weekly with { Weekdays = [] };
        Assert.Equal(nameof(BackupTask.Schedule), Assert.Throws<BizException>(() => BackupTaskLogic.Save(biz, saved.Id, reloaded with { Schedule = noDays })).Field);
    }

    [Fact]
    public void ADeduplicatedJobKeepsItsNumberOfVersionsAndItsCopy_AndTheOthersHaveNeither()
    {
        const long copyId = 103;
        _store.Update(data => data.Objects.Add(new BackupObject { Id = copyId, Name = "Kopie", Kind = ObjectKind.Smb, Direction = ObjectDirection.Target, Location = @"\\nas\kopie", InstanceId = 1 }));
        var input = ValidTask();
        (input.Method, input.KeepAtLeast, input.CopyTargetId, input.CopyRetention) = (BackupMethod.Deduplicated, 7, copyId, " 12 Monate ");

        var saved = BackupTaskLogic.Save(As(_operator), null, input);

        Assert.Equal((0, 7, copyId, "12 Monate"), (saved.ChunkSizeMiB, saved.KeepAtLeast, saved.CopyTargetId, saved.CopyRetention));
        Assert.Equal(nameof(BackupTask.KeepAtLeast), Error(task => task.KeepAtLeast = 0));
        Assert.Equal(nameof(BackupTask.CopyTargetId), Error(task => task.CopyTargetId = TargetId));
        Assert.Equal(nameof(BackupTask.CopyTargetId), Error(task => task.CopyTargetId = 999));
        Assert.Equal(nameof(BackupTask.CopyTargetId), Error(task => task.CopyTargetId = SourceId));

        input.Method = BackupMethod.ReverseIncremental;
        input.ChunkSizeMiB = 8;
        var other = BackupTaskLogic.Save(As(_operator), saved.Id, input);
        Assert.Equal((1, 0L, ""), (other.KeepAtLeast, other.CopyTargetId, other.CopyRetention));

        string? Error(Action<BackupTask> change)
        {
            var values = ValidTask();
            (values.Method, values.KeepAtLeast) = (BackupMethod.Deduplicated, 3);
            change(values);
            return Assert.Throws<BizException>(() => BackupTaskLogic.Save(As(_operator), null, values)).Field;
        }
    }

    [Fact]
    public void OnlyAnEditorLetsOldVersionsBeDeletedAgain()
    {
        var id = BackupTaskLogic.Save(As(_operator), null, ValidTask()).Id;
        Assert.False(BackupTaskLogic.ReleaseRetention(As(_operator), id));
        _store.Update(data => data.Tasks.Single(task => task.Id == id).RetentionHold = true);

        Assert.Throws<ForbiddenException>(() => BackupTaskLogic.ReleaseRetention(As(_viewer), id));
        Assert.True(_store.Read().Tasks.Single(task => task.Id == id).RetentionHold);
        Assert.True(BackupTaskLogic.ReleaseRetention(As(_operator), id));
        Assert.False(_store.Read().Tasks.Single(task => task.Id == id).RetentionHold);
    }

    private BackupTask ValidTask() => new()
    {
        Name = "Job",
        SourceId = SourceId,
        TargetId = TargetId,
        Method = BackupMethod.ReverseIncremental,
        ChunkSizeMiB = 8,
        Compression = BackupCompression.None,
        Schedule = "Alle 1 Stunden",
        Retention = "30 Tage",
        MaxRetryAttempts = 3,
        RetryDelayMinutes = 10,
        Enabled = true,
    };

    private Biz As(AppUser? user) => new(_store, user, _services);

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }
}
