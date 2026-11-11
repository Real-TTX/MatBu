using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Objects;

public class IndexModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? KindFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string Sort { get; set; } = "name";
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<BackupObjectRow> List { get; private set; } = PagedList<BackupObjectRow>.Create([], 1);
    public bool CanEdit => Biz.CanEdit;

    public ToolbarModel Toolbar => new()
    {
        Id = "objects",
        Info = List.TotalItems == 1 ? "1 Object" : $"{List.TotalItems} Objects",
        Action = Url.Page("/Objects/Index")!,
        Label = "Objects",
        Search = Search,
        SearchPlaceholder = "Objects oder Pfade durchsuchen …",
        Filters =
        [
            new ToolbarFilter("KindFilter", "Alle Typen", Enum.GetValues<ObjectKind>().Select(kind => new ToolbarOption(kind.ToString(), BackupObjectLogic.KindLabel(kind))).ToList(), KindFilter) { Label = "Typ" },
        ],
        SortOptions = [new("name", "Name"), new("updated", "Zuletzt geändert")],
        Sort = Sort,
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Objects/Index")!, new Dictionary<string, string?>
    {
        ["Search"] = Search,
        ["KindFilter"] = KindFilter,
        ["Sort"] = Sort,
    });

    public ActionBarModel Actions => new([CanEdit ? ActionItem.Create("Object erstellen", Url.Page("/Objects/Edit")!) : null]) { UnderList = true };

    public void OnGet()
    {
        var kind = Enum.TryParse<ObjectKind>(KindFilter, out var parsed) ? parsed : (ObjectKind?)null;
        List = PagedList<BackupObjectRow>.Create(BackupObjectLogic.List(Biz, Search, kind, Sort), PageNumber);
    }

    public IActionResult OnPostDelete(long id)
    {
        try
        {
            BackupObjectLogic.Delete(Biz, id);
            TempData["Message"] = "Object gelöscht.";
        }
        catch (BizException exception)
        {
            TempData["Error"] = exception.Message;
        }

        return RedirectToPage();
    }
}
