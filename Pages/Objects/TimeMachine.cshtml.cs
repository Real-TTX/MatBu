using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Objects;

/// <summary>The server for Macs that back up with Time Machine to a target, and what each of them takes of its space. Their jobs stand in the list of jobs.</summary>
public class TimeMachineModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }
    [BindProperty] public int Port { get; set; }

    public TimeMachineView View { get; private set; } = null!;
    public bool CanEdit => Biz.CanEdit;
    public MacServer Server => MacServer.Of(View.Instance, Request.Host.Host);

    public ActionBarModel Actions => new([ActionItem.Back(Url.Page("/Objects/Index")!)]) { UnderList = true };

    public IActionResult OnGet() => Load() ? Page() : NotFound();

    public IActionResult OnPostSavePort()
    {
        var port = Port;
        ModelState.Clear();
        return Done(TryRun(() => TimeMachineLogic.SavePort(Biz, Id, port)), "Port gespeichert. Er muss auch im Compose stehen.");
    }

    private IActionResult Done(bool succeeded, string message)
    {
        if (succeeded) TempData["Message"] = message;
        else TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(item => item.Errors).Select(item => item.ErrorMessage));
        return RedirectToPage(new { id = Id });
    }

    private bool Load()
    {
        if (TimeMachineLogic.Get(Biz, Id) is not { } view) return false;
        View = view;
        return true;
    }
}
