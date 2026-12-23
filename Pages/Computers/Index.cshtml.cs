using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Computers;

/// <summary>Everybody's own computers; administrators and operators see those of all people, without their files.</summary>
public class IndexModel : AppPageModel
{
    public MyComputers Mine { get; private set; } = null!;
    public IReadOnlyList<ComputerRow> Rows { get; private set; } = [];
    public bool ShowsPeople => Biz.CanEdit;
    public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;

    public bool IsMine(ComputerRow row) => Biz.Owns(row.Device.UserId);

    public ActionBarModel Actions => new(
    [
        Mine.Obstacle is null ? new ActionItem("Computer verbinden", "plus", ActionKind.Primary) { Url = Url.Page("/Connect") } : null,
        Biz.IsAdmin ? new ActionItem("Vorgabe für neue Personen", "settings") { Url = Url.Page("/Users/Computers") } : null,
    ])
    { UnderList = true };

    public void OnGet()
    {
        Mine = DesktopLogic.Mine(Biz);
        Rows = ShowsPeople ? DesktopLogic.All(Biz) : Mine.Computers;
    }

    /// <summary>What the list says about a computer: the word and its tone.</summary>
    public static (string Text, string Tone) StateOf(ComputerRow row, DateTimeOffset now) =>
        !row.IsConnected ? ("Getrennt", "plain")
        : row.Active is { State: TransferJobLogic.Running } ? ("Sichert gerade", "info")
        : row.Active is not null ? ("Macht später weiter", "info")
        : row.IsHeld ? ("Bitte ansehen", "warn")
        : row.LastRun is { State: TransferJobLogic.Failed } ? ("Fehlgeschlagen", "error")
        : row.IsLate(now) ? ("Lange nicht gesichert", "warn")
        : row.LastVersion is null ? ("Noch nichts gesichert", "plain")
        : ("Gesichert", "ok");
}
