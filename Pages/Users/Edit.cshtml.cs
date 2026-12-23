using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Users;

public class EditModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string UserName { get; set; } = "";
    [BindProperty] public UserRole Role { get; set; } = UserRole.User;
    [BindProperty] public string? Password { get; set; }

    /// <summary>The user is linked with MatIdentity (its role may follow MatIdentity at the next sign-in).</summary>
    public bool LinkedWithIdentity { get; private set; }

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        Id is null ? null : new ActionItem("Computer sichern", "monitor") { Url = Url.Page("/Users/Computers", new { id = Id }) },
        ActionItem.Back(Url.Page("/Users/Index")!),
        Id is null || Id == CurrentUser?.Id ? null : ActionItem.Delete(Url.Page("/Users/Edit", "Delete", new { id = Id })!, "Benutzer wirklich löschen?"),
    ]);

    public IActionResult OnGet()
    {
        if (Id is null)
        {
            Biz.RequireAdmin();
            return Page();
        }

        var user = UserLogic.Get(Biz, Id.Value);
        if (user is null) return NotFound();
        UserName = user.UserName;
        Role = user.Role;
        LinkedWithIdentity = user.ExternalSubject is not null;
        return Page();
    }

    public IActionResult OnPost()
    {
        if (!TryRun(() => UserLogic.Save(Biz, Id, UserName, Role, Password))) return Page();
        TempData["Message"] = "Benutzer gespeichert.";
        return RedirectToPage("/Users/Index");
    }

    public IActionResult OnPostDelete()
    {
        if (Id is null) return RedirectToPage("/Users/Index");
        if (!TryRun(() => UserLogic.Delete(Biz, Id.Value))) return Page();
        TempData["Message"] = "Benutzer gelöscht.";
        return RedirectToPage("/Users/Index");
    }
}
