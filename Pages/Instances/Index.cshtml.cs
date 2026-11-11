using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Instances;

public class IndexModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? RoleFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string? StatusFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string Sort { get; set; } = "name";
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<InstanceRow> List { get; private set; } = PagedList<InstanceRow>.Create([], 1);
    public bool CanEdit => Biz.CanEdit;

    public ToolbarModel Toolbar => new()
    {
        Id = "instances",
        Info = List.TotalItems == 1 ? "1 Instanz" : $"{List.TotalItems} Instanzen",
        Action = Url.Page("/Instances/Index")!,
        Label = "Instanzen",
        Search = Search,
        SearchPlaceholder = "Instanzen oder Endpoints durchsuchen …",
        Filters =
        [
            new ToolbarFilter("RoleFilter", "Alle Rollen", [new("Primary", "Primary"), new("Secondary", "Secondary")], RoleFilter) { Label = "Rolle" },
            new ToolbarFilter("StatusFilter", "Alle Status", Enum.GetValues<InstanceStatus>().Select(status => new ToolbarOption(status.ToString(), InstanceLogic.StatusLabel(status))).ToList(), StatusFilter),
        ],
        SortOptions = [new("name", "Name"), new("updated", "Zuletzt geändert")],
        Sort = Sort,
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Instances/Index")!, new Dictionary<string, string?>
    {
        ["Search"] = Search,
        ["RoleFilter"] = RoleFilter,
        ["StatusFilter"] = StatusFilter,
        ["Sort"] = Sort,
    });

    public ActionBarModel Actions => new([CanEdit ? ActionItem.Create("Secondary erstellen", Url.Page("/Instances/Edit")!) : null]) { UnderList = true };

    public void OnGet()
    {
        var role = Enum.TryParse<InstanceRole>(RoleFilter, out var parsedRole) ? parsedRole : (InstanceRole?)null;
        var status = Enum.TryParse<InstanceStatus>(StatusFilter, out var parsedStatus) ? parsedStatus : (InstanceStatus?)null;
        List = PagedList<InstanceRow>.Create(InstanceLogic.List(Biz, Search, role, status, Sort), PageNumber);
    }

    public IActionResult OnPostDelete(long id)
    {
        try
        {
            InstanceLogic.Delete(Biz, id);
            TempData["Message"] = "Instanz gelöscht.";
        }
        catch (BizException exception)
        {
            TempData["Error"] = exception.Message;
        }

        return RedirectToPage();
    }
}
