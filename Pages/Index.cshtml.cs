using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages;

public class IndexModel : AppPageModel
{
    public DashboardOverview Overview { get; private set; } = null!;

    /// <summary>What has to be entered again (administrators only).</summary>
    public IReadOnlyList<string> LostHints { get; private set; } = [];
    public IReadOnlyList<(long Id, string Hint)> UnconfirmedKeys { get; private set; } = [];

    public bool CanEdit => Biz.CanEdit;

    public string Greeting => DateTimeOffset.Now.Hour switch
    {
        < 11 => "Guten Morgen",
        < 17 => "Guten Tag",
        _ => "Guten Abend",
    };

    public IActionResult OnGet()
    {
        if (Request.Cookies[ConnectModel.CodeCookie] is { Length: > 0 } code) return RedirectToPage("/Connect", new { code });
        // Whoever only backs up their own computers has no use for the figures of the jobs.
        if (!CanEdit) return RedirectToPage("/Computers/Index");
        Overview = DashboardLogic.Overview(Biz);
        LostHints = DashboardLogic.LostHints(Biz);
        UnconfirmedKeys = RepositoryLogic.KeyHints(Biz);
        return Page();
    }
}
