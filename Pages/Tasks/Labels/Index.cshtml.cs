using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Tasks.Labels;

public class IndexModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<JobLabelRow> List { get; private set; } = PagedList<JobLabelRow>.Create([], 1);
    public bool CanEdit => Biz.CanEdit;

    public ToolbarModel Toolbar => new()
    {
        Id = "tags",
        Info = List.TotalItems == 1 ? "1 Tag" : $"{List.TotalItems} Tags",
        Action = Url.Page("/Tasks/Labels/Index")!,
        Label = "Tags",
        Search = Search,
        SearchPlaceholder = "Tags durchsuchen …",
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Tasks/Labels/Index")!, new Dictionary<string, string?> { ["Search"] = Search });

    public ActionBarModel Actions => new(
    [
        CanEdit ? ActionItem.Create("Tag erstellen", Url.Page("/Tasks/Labels/Edit")!) : null,
        ActionItem.Back(Url.Page("/Tasks/Index")!, "Zurück zu Jobs"),
    ])
    {
        UnderList = true,
    };

    public void OnGet() => List = PagedList<JobLabelRow>.Create(JobLabelLogic.List(Biz, Search), PageNumber);

    public IActionResult OnPostDelete(long id)
    {
        try
        {
            var name = JobLabelLogic.Get(Biz, id)?.Label.Name;
            JobLabelLogic.Delete(Biz, id);
            TempData["Message"] = $"Tag „{name}“ wurde gelöscht.";
        }
        catch (BizException exception)
        {
            TempData["Error"] = exception.Message;
        }

        return RedirectToPage();
    }
}
