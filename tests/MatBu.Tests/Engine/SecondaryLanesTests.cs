using System.Net;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Tests.Engine;

/// <summary>The commands of a Secondary beside each other: a long one keeps it from nothing, and one that hangs is ended.</summary>
public sealed class SecondaryLanesTests
{
    private static SecondaryArchiveExportPayload ArchiveAt(LoneSecondary secondary, string name)
    {
        var path = Path.Combine(secondary.Root, name);
        if (!File.Exists(path)) File.WriteAllText(path, name);
        return new SecondaryArchiveExportPayload(ObjectKind.LocalFolder, secondary.Root, path, null, null);
    }

    /// <summary>The Primary takes the archives, but not before the test lets it.</summary>
    private static List<string> TakeArchives(LoneSecondary secondary, Task may)
    {
        var begun = new List<string>();
        secondary.Primary.Instead = async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/source-status", StringComparison.Ordinal))
            {
                lock (begun) begun.Add(path.Split('/')[^2]);
                await may.WaitAsync(ct);
                return PlayedPrimary.Answer(HttpStatusCode.OK, new { Offset = 0 });
            }
            if (!path.EndsWith("/source", StringComparison.Ordinal)) return null;
            var length = (await request.Content!.ReadAsByteArrayAsync(ct)).Length;
            var isFinal = request.Headers.GetValues("X-MatBu-Transfer-Final").Single() == "True";
            return PlayedPrimary.Answer(HttpStatusCode.OK, new GatewayUploadResult(true, length, isFinal, ""));
        };
        return begun;
    }

    private static int Count(List<string> begun) { lock (begun) return begun.Count; }

    [Fact]
    public async Task While_an_older_method_works_the_Secondary_answers_and_the_next_one_waits_for_its_turn()
    {
        var may = new TaskCompletionSource();
        await using var secondary = new LoneSecondary();
        var begun = TakeArchives(secondary, may.Task);

        var first = secondary.Primary.Give(SecondaryCommandKind.ExportArchive, ArchiveAt(secondary, "eins"));
        await LoneSecondary.UntilAsync(() => Count(begun) == 1, "It does not begin.");
        var second = secondary.Primary.Give(SecondaryCommandKind.ExportArchive, ArchiveAt(secondary, "zwei"));
        var question = secondary.Primary.Give(SecondaryCommandKind.ObjectTest, new GatewayObjectTestRequest(ObjectKind.LocalFolder, ObjectDirection.Source, secondary.Root, null, null));

        Assert.True((await secondary.Primary.CompletionOf(question)).Success);
        var polls = secondary.Primary.Polls;
        await LoneSecondary.UntilAsync(() => secondary.Primary.Polls > polls + 5, "It does not ask any more.");
        await LoneSecondary.UntilAsync(() => secondary.Primary.Reports.Any(report => report.Id == second && report.Progress.Phase == JobPhase.Queued), "The second one shows nothing.");
        Assert.Equal((1, false), (Count(begun), secondary.Primary.IsCompleted(first)));

        may.SetResult();
        Assert.True((await secondary.Primary.CompletionOf(first)).Success);
        Assert.True((await secondary.Primary.CompletionOf(second)).Success);
    }

    [Fact]
    public async Task A_command_that_is_handed_out_again_runs_once()
    {
        var may = new TaskCompletionSource();
        await using var secondary = new LoneSecondary();
        var begun = TakeArchives(secondary, may.Task);
        var command = new SecondaryCommandEnvelope(7, SecondaryCommandKind.ExportArchive, Guid.NewGuid().ToString("N"), System.Text.Json.JsonSerializer.Serialize(ArchiveAt(secondary, "eins")));

        secondary.Primary.Give(command);
        await LoneSecondary.UntilAsync(() => Count(begun) == 1, "It does not begin.");
        secondary.Primary.Give(command);
        var polls = secondary.Primary.Polls;
        await LoneSecondary.UntilAsync(() => secondary.Primary.Polls > polls + 3, "It does not ask any more.");
        may.SetResult();

        Assert.True((await secondary.Primary.CompletionOf(7)).Success);
        await Task.Delay(300);
        Assert.Equal(1, Count(begun));
    }

    [Fact]
    public async Task An_older_method_that_hangs_ends_with_the_reason_and_the_next_one_goes_on()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var secondary = new LoneSecondary(worker => (worker.StallWindow, worker.CancelPatience) = (TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1)));
        TakeArchives(secondary, Task.CompletedTask);
        // Reading a pipe nobody writes to hangs like a file on a frozen mount: nothing ends the call.
        var pipe = Path.Combine(secondary.Root, "pipe");
        LinuxFile.CreatePipe(pipe, 0x180);
        try
        {
            var transfer = Guid.NewGuid().ToString("N");
            var hanging = secondary.Primary.Give(SecondaryCommandKind.ExportArchive, ArchiveAt(secondary, "pipe"), transfer);
            var other = secondary.Primary.Give(SecondaryCommandKind.ExportArchive, ArchiveAt(secondary, "zwei"));

            var completion = await secondary.Primary.CompletionOf(hanging);
            Assert.False(completion.Success);
            Assert.Contains("kommen keine Daten mehr", completion.Error);
            Assert.True((await secondary.Primary.CompletionOf(other)).Success);

            // The next attempt of the same transfer would work on the same files.
            var again = await secondary.Primary.CompletionOf(secondary.Primary.Give(SecondaryCommandKind.ExportArchive, ArchiveAt(secondary, "eins"), transfer));
            Assert.False(again.Success);
            Assert.Contains("hängt noch", again.Error);
        }
        finally { await using var writer = new FileStream(pipe, FileMode.Open, FileAccess.ReadWrite); }
    }

    [Theory]
    [InlineData(true, "was cancelled by the user")]
    [InlineData(false, "Standort B hat aufgegeben")]
    public async Task The_log_says_who_ended_a_command(bool byUser, string expected)
    {
        await using var secondary = new LoneSecondary();
        var begun = TakeArchives(secondary, new TaskCompletionSource().Task);
        var id = secondary.Primary.Give(SecondaryCommandKind.ExportArchive, ArchiveAt(secondary, "eins"));
        await LoneSecondary.UntilAsync(() => Count(begun) == 1, "It does not begin.");
        secondary.Primary.Stop = _ => new SecondaryCommandStop("Standort B hat aufgegeben", byUser);

        var completion = await secondary.Primary.CompletionOf(id);

        Assert.False(completion.Success);
        Assert.Contains(byUser ? "Vom Benutzer abgebrochen" : "Standort B hat aufgegeben", completion.Error);
        Assert.Contains(secondary.Log.Lines, line => line.Contains(expected, StringComparison.Ordinal));
        if (!byUser) Assert.DoesNotContain(secondary.Log.Lines, line => line.Contains("by the user", StringComparison.Ordinal));
    }
}
