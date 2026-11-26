using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Tasks.Labels;

public class EditModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string Name { get; set; } = "";
    [BindProperty] public string Color { get; set; } = "#0b7f8a";

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        ActionItem.Back(Url.Page("/Tasks/Labels/Index")!),
        Id is null ? null : ActionItem.Delete(Url.Page("/Tasks/Labels/Edit", "Delete", new { id = Id })!, "Diesen Tag wirklich löschen?"),
    ]);

    public IActionResult OnGet()
    {
        Biz.RequireEditor();
        if (Id is null) return Page();
        var row = JobLabelLogic.Get(Biz, Id.Value);
        if (row is null) return NotFound();
        Name = row.Label.Name;
        Color = row.Label.Color;
        return Page();
    }

    public IActionResult OnPost()
    {
        if (!TryRun(() => JobLabelLogic.Save(Biz, Id, Name, Color))) return Page();
        return RedirectToPage("/Tasks/Labels/Index");
    }

    public IActionResult OnPostDelete()
    {
        if (Id is null) return RedirectToPage("/Tasks/Labels/Index");
        if (!TryRun(() => JobLabelLogic.Delete(Biz, Id.Value))) return Page();
        return RedirectToPage("/Tasks/Labels/Index");
    }
}
