using MatBu.Models;
using MatBu.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests.Engine;

/// <summary>A job says that it is running only while it is.</summary>
public sealed class JobStateTests
{
    [Theory]
    [InlineData(BackupMethod.Deduplicated, "TransferJob")]
    [InlineData(BackupMethod.Deduplicated, "BackupTask")]
    [InlineData(BackupMethod.Full, "BackupTask")]
    public async Task A_run_whose_end_could_not_be_written_is_repeated_when_there_is_room_again(BackupMethod method, string table)
    {
        using var rig = new BackupRig(method);
        rig.Write("a.txt", "eins"u8.ToArray());
        Directory.CreateDirectory(rig.Target.Location);
        var worker = ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(rig.Get<IServiceProvider>());

        // What a full disk does: the end of the run cannot be written.
        Execute(rig, $"CREATE TRIGGER full BEFORE UPDATE ON {table} WHEN OLD.State IN ('Running', 'Läuft') AND NEW.State <> OLD.State BEGIN SELECT RAISE(ABORT, 'database or disk is full'); END");
        await Assert.ThrowsAnyAsync<Exception>(() => rig.RunAsync());
        Assert.Equal(("Läuft", "Running"), States(rig));
        Execute(rig, "DROP TRIGGER full");

        // Not while it is really running.
        worker.RecoverInterruptedJobs([rig.Task.Id]);
        Assert.Equal(("Läuft", "Running"), States(rig));
        worker.RecoverInterruptedJobs([]);
        Assert.Equal((BackupScheduler.RetryWaitingState, "Fehler"), States(rig));

        await rig.RunSuccessfullyAsync();
        Assert.Equal(("Gesichert", "Completed"), States(rig));
    }

    [Theory]
    [InlineData("Completed", "Gesichert")]
    [InlineData("Abgebrochen", "Abgebrochen")]
    [InlineData("Fehler", "Geplant")]
    [InlineData(null, "Geplant")]
    public void A_job_that_was_left_in_running_is_put_right_at_the_start(string? lastRun, string expected)
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        rig.Store.Update(data =>
        {
            data.Tasks[0].State = "Läuft";
            if (lastRun is not null) data.TransferJobs.Add(new TransferJob { Id = 5, TaskId = rig.Task.Id, TransferId = Guid.NewGuid().ToString("N"), State = lastRun });
        });

        ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(rig.Get<IServiceProvider>()).RecoverInterruptedJobs();

        var task = rig.Store.Read().Tasks.Single();
        Assert.Equal((expected, expected == "Geplant"), (task.State, task.NextRetryDate is not null));
    }

    [Fact]
    public async Task A_run_cut_off_by_a_restart_waits_to_go_on_and_has_not_failed()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        rig.Write("a.txt", "eins"u8.ToArray());
        Directory.CreateDirectory(rig.Target.Location);
        rig.Store.Update(data =>
        {
            data.Tasks[0].State = "Läuft";
            data.TransferJobs.Add(new TransferJob { Id = 5, TaskId = rig.Task.Id, TransferId = Guid.NewGuid().ToString("N"), State = "Running", Phase = JobPhase.WaitingFor("Standort B"), Attempt = 1 });
        });

        ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(rig.Get<IServiceProvider>()).RecoverInterruptedJobs();

        Assert.Equal(("Geplant", "Queued"), States(rig));
        Assert.Equal((JobPhase.Queued, ""), (rig.Store.FindJob(5)!.Phase, rig.Store.FindJob(5)!.Error));
        var done = await rig.RunSuccessfullyAsync();
        Assert.Equal((5, 2), (done.Id, done.Attempt));
    }

    [Fact]
    public async Task A_start_asked_for_during_a_run_is_still_to_come_when_it_is_through()
    {
        using var rig = new BackupRig(BackupMethod.Deduplicated);
        rig.Write("a.txt", "eins"u8.ToArray());
        Directory.CreateDirectory(rig.Target.Location);
        Execute(rig, "CREATE TRIGGER again AFTER UPDATE ON TransferJob WHEN NEW.State = 'Running' AND NEW.SnapshotId > 0 BEGIN UPDATE BackupTask SET State = 'Geplant'; END");

        await rig.RunSuccessfullyAsync();

        Assert.Equal(("Geplant", "Completed"), States(rig));
    }

    private static (string Task, string Run) States(BackupRig rig)
    {
        var data = rig.Store.Read();
        return (data.Tasks.Single().State, data.TransferJobs.MaxBy(job => job.Id)!.State);
    }

    private static void Execute(BackupRig rig, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(rig.DataPath, "matbu.db")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
