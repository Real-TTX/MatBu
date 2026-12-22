using System.Text;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>Jobs that back up only a part of their source: chosen guests of Proxmox, chosen folders of everything else.</summary>
public sealed class SelectedSourceTests
{
    public static TheoryData<BackupMethod> Methods => [BackupMethod.Full, BackupMethod.ForwardIncremental, BackupMethod.Differential, BackupMethod.ReverseIncremental];

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task Chosen_guests_are_backed_up_with_their_dumps(BackupMethod method)
    {
        await using var pve = await FakeProxmox.StartAsync();
        using var rig = new BackupRig(method, source: pve.Source, sourceCredential: FakeProxmox.Token);
        rig.Task.SourceSelectionJson = SourceSelection.Serialize(["qemu/101", "lxc/102"]);

        var files = await rig.RestoreAsync(await rig.RunSuccessfullyAsync());

        Assert.Equal(["VMA 102", "VMA 101"], files.Values.Select(Encoding.UTF8.GetString));
        Assert.Matches("^vzdump-lxc-102-.*\\.tar$", files.Keys.First());
        Assert.Equal([101, 102], pve.Started);
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task A_selection_without_any_file_ends_with_an_error_and_not_as_backed_up(BackupMethod method)
    {
        using var rig = new BackupRig(method);
        rig.Write("Ordner/datei.txt", "da"u8.ToArray());
        Directory.CreateDirectory(Path.Combine(rig.Source, "Verschoben", "leer"));
        rig.Task.SourceSelectionJson = SourceSelection.Serialize(["Verschoben"]);

        var job = await rig.RunAsync();

        Assert.Equal("Fehler", job.State);
        Assert.Contains("keine einzige Datei", job.Error);
        Assert.Contains("Verschoben", job.Error);

        // Not remembered: with a file in it the next run is a backup.
        rig.Write("Verschoben/datei.txt", "wieder da"u8.ToArray());
        var files = await rig.RestoreAsync(await rig.RunSuccessfullyAsync());
        Assert.Equal("Verschoben/datei.txt", Assert.Single(files).Key);
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task An_empty_source_without_a_selection_stays_a_backup(BackupMethod method)
    {
        using var rig = new BackupRig(method);

        await rig.RunSuccessfullyAsync();
    }
}
