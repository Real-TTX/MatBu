using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Users;

/// <summary>Where to, how much and for how long one person backs up their computers; without an id the preset for new people.</summary>
public class ComputersModel : AppPageModel
{
    public sealed class Input
    {
        public bool Enabled { get; set; }
        public long TargetId { get; set; }
        public long LimitGiB { get; set; }
        public string? Retention { get; set; }
        public int KeepAtLeast { get; set; } = 3;
        public long CopyTargetId { get; set; }
        public string? CopyRetention { get; set; }
    }

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public Input Desktop { get; set; } = new();

    public string? UserName { get; private set; }
    public IReadOnlyList<BackupObject> Targets { get; private set; } = [];

    public ActionBarModel Actions => new([ActionItem.Save(), ActionItem.Back(Id is null ? Url.Page("/Computers/Index")! : Url.Page("/Users/Edit", new { id = Id })!)]);

    public IActionResult OnGet()
    {
        if (!Load()) return NotFound();
        var profile = DesktopLogic.GetProfile(Biz, Id ?? 0);
        Desktop = new Input
        {
            Enabled = profile.Enabled, TargetId = profile.TargetId, LimitGiB = profile.LimitBytes / DesktopLogic.GiB, Retention = profile.Retention,
            KeepAtLeast = profile.KeepAtLeast, CopyTargetId = profile.CopyTargetId, CopyRetention = profile.CopyRetention
        };
        return Page();
    }

    public IActionResult OnPost()
    {
        if (!Load()) return NotFound();
        var input = new DesktopProfileInput(Desktop.Enabled, Desktop.TargetId, Desktop.LimitGiB, Desktop.Retention, Desktop.KeepAtLeast, Desktop.CopyTargetId, Desktop.CopyRetention);
        if (!TryRun(() => DesktopLogic.SaveProfile(Biz, Id ?? 0, input))) return Page();
        TempData["Message"] = "Gespeichert.";
        return Id is null ? RedirectToPage("/Computers/Index") : RedirectToPage("/Users/Edit", new { id = Id });
    }

    private bool Load()
    {
        Biz.RequireAdmin();
        Targets = DesktopLogic.Targets(Biz);
        if (Id is null) return true;
        UserName = UserLogic.Get(Biz, Id.Value)?.UserName;
        return UserName is not null;
    }
}
