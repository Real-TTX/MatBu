using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace MatBu.Tests;

/// <summary>The store writes only what a change really changed, and reads only the tables it touches.</summary>
public sealed class StoreChangeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "matbu-store-" + Guid.NewGuid().ToString("N"));
    private readonly PersistentStore _store;

    public StoreChangeTests()
    {
        Directory.CreateDirectory(_directory);
        _store = new PersistentStore(new TestHostEnvironment(_directory));
        _store.Update(data =>
        {
            data.JobLabels.Add(new JobLabel { Id = 1, Name = "Eins" });
            data.JobLabels.Add(new JobLabel { Id = 2, Name = "Zwei" });
            data.TransferJobs.Add(new TransferJob { Id = 10, TaskId = 5, TransferId = "ABCDEF", State = "Running", Method = BackupMethod.Full });
            data.JobSteps.Add(new JobStep { Id = 20, TransferJobId = 10, Sequence = 1, Stage = "Quelle", State = "Started" });
        });
    }

    [Fact]
    public void Update_leaves_untouched_rows_alone()
    {
        using var watch = Watch("JobStep", "TransferJob", "JobLabel");

        _store.Update(data => data.JobLabels.Single(label => label.Id == 2).Name = "Zwei neu");

        Assert.Equal(["update JobLabel 2"], watch.Changes());
        Assert.Equal(["Eins", "Zwei neu"], _store.Read().JobLabels.OrderBy(label => label.Id).Select(label => label.Name));
    }

    [Fact]
    public void Update_adds_removes_and_replaces_rows()
    {
        _store.Update(data =>
        {
            data.JobLabels.RemoveAll(label => label.Id == 1);
            data.JobLabels.Add(new JobLabel { Id = 1, Name = "Ersatz" });
            data.JobLabels.Add(new JobLabel { Id = 3, Name = "Drei" });
        });
        Assert.Equal(["Ersatz", "Zwei", "Drei"], _store.Read().JobLabels.OrderBy(label => label.Id).Select(label => label.Name));

        _store.Update(data => data.JobLabels = data.JobLabels.Where(label => label.Id != 2).ToList());
        Assert.Equal([1L, 3L], _store.Read().JobLabels.Select(label => label.Id).Order());
        Assert.Single(_store.Read().JobSteps);
    }

    [Fact]
    public void A_failed_change_changes_nothing()
    {
        Assert.Throws<InvalidOperationException>(() => _store.Update(data =>
        {
            data.JobLabels.Clear();
            throw new InvalidOperationException();
        }));
        Assert.Equal(2, _store.Read().JobLabels.Count);
    }

    [Fact]
    public void A_job_can_take_over_another_method()
    {
        _store.Update(data => data.TransferJobs.Single().Method = BackupMethod.Differential);
        Assert.Equal(BackupMethod.Differential, _store.FindJob(10)!.Method);

        Assert.True(_store.UpdateJob(10, job => job.Method = BackupMethod.ReverseIncremental));
        Assert.Equal(BackupMethod.ReverseIncremental, _store.FindJob(10)!.Method);
        Assert.False(_store.UpdateJob(11, _ => { }));
    }

    [Fact]
    public void Jobs_are_found_by_transfer_in_any_case()
    {
        Assert.Equal(10, _store.FindJobByTransferId("abcdef")!.Id);
        Assert.Null(_store.FindJobByTransferId("abcde"));
    }

    [Fact]
    public void Protocol_entries_are_numbered_per_job()
    {
        _store.AppendStep(10, "Ziel", "Started", "läuft", "Primary", "/ziel", 5, 10);
        _store.AppendStep(11, "Quelle", "Started", "läuft", "Primary", "/quelle");

        var steps = _store.Read().JobSteps;
        Assert.Equal([1, 2], steps.Where(step => step.TransferJobId == 10).OrderBy(step => step.Sequence).Select(step => step.Sequence));
        Assert.Equal(1, steps.Single(step => step.TransferJobId == 11).Sequence);
        Assert.Equal(3, steps.Select(step => step.Id).Distinct().Count());
    }

    [Fact]
    public void Trimming_removes_old_entries_but_no_runs_and_nothing_of_a_job_that_runs_or_waits()
    {
        var now = DateTimeOffset.UtcNow;
        _store.Update(data =>
        {
            data.TransferJobs.Add(new TransferJob { Id = 12, TransferId = "done", State = "Completed", CreateDate = now.AddDays(-300) });
            data.JobSteps.Single().CreateDate = now.AddDays(-200);
            data.TransferJobs.Add(new TransferJob { Id = 13, TransferId = "waits", State = "Queued", CreateDate = now.AddDays(-300) });
            data.JobSteps.Add(new JobStep { Id = 23, TransferJobId = 13, Sequence = 1, CreateDate = now.AddDays(-200) });
            data.JobSteps.Add(new JobStep { Id = 21, TransferJobId = 12, Sequence = 1, CreateDate = now.AddDays(-200) });
            data.JobSteps.Add(new JobStep { Id = 22, TransferJobId = 12, Sequence = 2, CreateDate = now.AddDays(-100) });
            data.SecondaryCommands.Add(new SecondaryCommand { Id = 1, State = "Completed", UpdateDate = now.AddDays(-8) });
            data.SecondaryCommands.Add(new SecondaryCommand { Id = 2, State = "Queued", UpdateDate = now.AddDays(-8) });
            data.SecondaryCommands.Add(new SecondaryCommand { Id = 3, State = "Failed", UpdateDate = now.AddDays(-6) });
        });

        Assert.Equal((1, 1), _store.TrimHistory(now.AddDays(-180), now.AddDays(-7)));

        var data = _store.Read();
        Assert.Equal([20L, 22L, 23L], data.JobSteps.Select(step => step.Id).Order());
        Assert.Equal([2L, 3L], data.SecondaryCommands.Select(command => command.Id).Order());
        Assert.Equal(3, data.TransferJobs.Count);
    }

    [Fact]
    public void A_new_command_ends_the_one_of_the_interrupted_run()
    {
        var commands = new SecondaryCommandService(_store);
        var first = commands.Queue(2, SecondaryCommandKind.ExportSource, "transfer", new { });
        var other = commands.Queue(2, SecondaryCommandKind.ExportSource, "other", new { });
        var second = commands.Queue(2, SecondaryCommandKind.ExportSource, "transfer", new { });

        Assert.True(commands.IsCancelRequested(first));
        Assert.Equal(["Cancelled", "Queued", "Queued"], new[] { first, other, second }.Select(id => commands.Get(id)!.State));
    }

    [Fact]
    public async Task A_command_without_progress_is_ended_so_the_secondary_stops()
    {
        var commands = new SecondaryCommandService(_store);
        var id = commands.Queue(2, SecondaryCommandKind.ExportSource, "transfer", new { });
        _store.UpdateCommand(id, command => { command.State = "Running"; command.UpdateDate = DateTimeOffset.UtcNow.AddMinutes(-5); });

        await Assert.ThrowsAsync<TimeoutException>(() => commands.WaitForCompletionAsync(id, TimeSpan.FromSeconds(30), CancellationToken.None));

        Assert.Equal("Failed", commands.Get(id)!.State);
        Assert.True(commands.IsCancelRequested(id));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private Watcher Watch(params string[] tables) => new(Directory.GetFiles(_directory, "*.db", SearchOption.AllDirectories).Single(), tables);

    /// <summary>Records with triggers which rows are really written.</summary>
    private sealed class Watcher : IDisposable
    {
        private readonly SqliteConnection _connection;

        public Watcher(string path, string[] tables)
        {
            _connection = new SqliteConnection($"Data Source={path}");
            _connection.Open();
            Execute("CREATE TABLE TestLog (Entry TEXT)");
            foreach (var table in tables)
            {
                Execute($"CREATE TRIGGER t_u_{table} AFTER UPDATE ON {table} BEGIN INSERT INTO TestLog VALUES ('update {table} ' || new.Id); END");
                Execute($"CREATE TRIGGER t_i_{table} AFTER INSERT ON {table} BEGIN INSERT INTO TestLog VALUES ('insert {table} ' || new.Id); END");
                Execute($"CREATE TRIGGER t_d_{table} AFTER DELETE ON {table} BEGIN INSERT INTO TestLog VALUES ('delete {table} ' || old.Id); END");
            }
        }

        public List<string> Changes()
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT Entry FROM TestLog";
            using var reader = command.ExecuteReader();
            var entries = new List<string>();
            while (reader.Read()) entries.Add(reader.GetString(0));
            return entries;
        }

        private void Execute(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public void Dispose() => _connection.Dispose();
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
