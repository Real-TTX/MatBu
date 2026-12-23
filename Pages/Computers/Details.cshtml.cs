using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Computers;

/// <summary>One computer: how it stands, and what its person or an administrator can do about it.</summary>
public class DetailsModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    public ComputerRow Row { get; private set; } = null!;
    public bool IsMine => Biz.Owns(Row.Device.UserId);

    public ActionBarModel Actions => new(
    [
        IsMine && Row.LastVersion is { } version ? new ActionItem("Dateien", "folder", ActionKind.Primary) { Url = Url.Page("/Restore/Explorer", new { id = version.Id }) } : null,
        Row.IsHeld
            ? new ActionItem("Aufbewahrung freigeben", "check") { FormAction = Url.Page("/Computers/Details", "Release", new { id = Id }), Confirm = "Alte Versionen wieder nach der Aufbewahrung löschen?" }
            : null,
        ActionItem.Back(Url.Page("/Computers/Index")!),
        Row.IsConnected && (IsMine || Biz.IsAdmin)
            ? new ActionItem("Trennen", "x", ActionKind.Danger) { FormAction = Url.Page("/Computers/Details", "Disconnect", new { id = Id }), Confirm = "Diesen Computer trennen? Er sichert dann nicht mehr. Seine Versionen bleiben." }
            : null,
        Biz.IsAdmin
            ? ActionItem.Delete(Url.Page("/Computers/Details", "Delete", new { id = Id })!, "Diesen Computer mit allen seinen Versionen löschen? Das lässt sich nicht rückgängig machen.", "Mit Versionen löschen")
            : null,
    ]);

    public IActionResult OnGet() => Load() ? Page() : NotFound();

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        if (!await TryRunAsync(() => DesktopLogic.DisconnectAsync(Biz, Id))) return Load() ? Page() : NotFound();
        TempData["Message"] = "Der Computer ist getrennt.";
        return RedirectToPage("/Computers/Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken cancellationToken)
    {
        if (!await TryRunAsync(() => DesktopLogic.DeleteAsync(Biz, Id, cancellationToken))) return Load() ? Page() : NotFound();
        TempData["Message"] = "Der Computer und seine Versionen sind gelöscht.";
        return RedirectToPage("/Computers/Index");
    }

    public IActionResult OnPostRelease()
    {
        if (!TryRun(() => DesktopLogic.ReleaseRetention(Biz, Id))) return Load() ? Page() : NotFound();
        TempData["Message"] = "Alte Versionen werden wieder nach der Aufbewahrung gelöscht.";
        return RedirectToPage(new { id = Id });
    }

    private bool Load()
    {
        if (DesktopLogic.Get(Biz, Id) is not { } row) return false;
        Row = row;
        return true;
    }
}
