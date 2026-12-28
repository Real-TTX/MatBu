using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Instances;

public class EditModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public MatBuInstance Input { get; set; } = new() { Role = InstanceRole.Secondary };
    public bool IsPrimary { get; private set; }

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        Id is not null && !IsPrimary ? new ActionItem("Setup & Compose", "terminal") { Url = Url.Page("/Instances/Setup", new { id = Id }) } : null,
        ActionItem.Back(Url.Page("/Instances/Index")!),
        Id is not null && !IsPrimary ? ActionItem.Delete(Url.Page("/Instances/Edit", "Delete", new { id = Id })!, "Instanz wirklich löschen?") : null,
    ]);

    public IActionResult OnGet()
    {
        Biz.RequireEditor();
        if (Id is null)
        {
            // The address the browser reached this Primary under is the best guess for the one the Secondary will reach.
            Input.Endpoint = $"{Request.Scheme}://{Request.Host}{Request.PathBase}".TrimEnd('/');
            return Page();
        }

        var instance = InstanceLogic.Get(Biz, Id.Value);
        if (instance is null) return NotFound();
        Input = instance;
        IsPrimary = instance.Role == InstanceRole.Primary;
        return Page();
    }

    public IActionResult OnPost()
    {
        IsPrimary = Id is not null && InstanceLogic.Get(Biz, Id.Value)?.Role == InstanceRole.Primary;
        var created = Id is null;
        long savedId = 0;
        if (!TryRun(() => savedId = InstanceLogic.Save(Biz, Id, Input.Name, Input.Endpoint, Input.Enabled,
            new LineLimitInput(Input.LimitFromSiteMbit, Input.LimitToSiteMbit, Input.LimitFrom, Input.LimitUntil, Input.LimitOnWeekends)))) return Page();
        TempData["Message"] = created ? "Secondary erstellt. Jetzt das Compose auf dem entfernten Host einspielen." : "Instanz gespeichert.";
        return created ? RedirectToPage("/Instances/Setup", new { id = savedId }) : RedirectToPage("/Instances/Index");
    }

    public IActionResult OnPostDelete()
    {
        if (Id is null) return RedirectToPage("/Instances/Index");
        if (!TryRun(() => InstanceLogic.Delete(Biz, Id.Value))) return Page();
        TempData["Message"] = "Instanz gelöscht.";
        return RedirectToPage("/Instances/Index");
    }
}
