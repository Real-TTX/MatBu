using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Users;

public class IndexModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? RoleFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string Sort { get; set; } = "name";
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<UserRow> List { get; private set; } = PagedList<UserRow>.Create([], 1);

    public ToolbarModel Toolbar => new()
    {
        Id = "users",
        Info = $"{List.TotalItems} Benutzer",
        Action = Url.Page("/Users/Index")!,
        Label = "Benutzer",
        Search = Search,
        SearchPlaceholder = "Benutzer durchsuchen …",
        Filters =
        [
            new ToolbarFilter("RoleFilter", "Alle Rollen", Enum.GetValues<UserRole>().Select(role => new ToolbarOption(role.ToString(), UserLogic.RoleLabel(role))).ToList(), RoleFilter) { Label = "Rolle" },
        ],
        SortOptions = [new("name", "Name"), new("updated", "Zuletzt geändert")],
        Sort = Sort,
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Users/Index")!, new Dictionary<string, string?>
    {
        ["Search"] = Search,
        ["RoleFilter"] = RoleFilter,
        ["Sort"] = Sort,
    });

    public ActionBarModel Actions => new([ActionItem.Create("Benutzer erstellen", Url.Page("/Users/Edit")!)]) { UnderList = true };

    public void OnGet()
    {
        var role = Enum.TryParse<UserRole>(RoleFilter, out var parsed) ? parsed : (UserRole?)null;
        List = PagedList<UserRow>.Create(UserLogic.List(Biz, Search, role, Sort), PageNumber);
    }

    public IActionResult OnPostDelete(long id)
    {
        try
        {
            UserLogic.Delete(Biz, id);
            TempData["Message"] = "Benutzer gelöscht.";
        }
        catch (BizException exception)
        {
            TempData["Error"] = exception.Message;
        }

        return RedirectToPage();
    }
}
