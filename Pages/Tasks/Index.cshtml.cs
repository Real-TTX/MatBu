using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Tasks;

public class IndexModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? StatusFilter { get; set; }
    [BindProperty(SupportsGet = true)] public long? LabelId { get; set; }
    [BindProperty(SupportsGet = true)] public string Sort { get; set; } = BackupTaskLogic.SortByName;
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<BackupTaskRow> List { get; private set; } = PagedList<BackupTaskRow>.Create([], 1);
    public IReadOnlyList<JobLabelRow> Labels { get; private set; } = [];
    public bool CanEdit => Biz.CanEdit;

    /// <summary>The query of the list without the page: it stays when the person pages, runs or deletes a job.</summary>
    public Dictionary<string, string?> Query => new()
    {
        ["Search"] = Search,
        ["StatusFilter"] = StatusFilter,
        ["LabelId"] = LabelId?.ToString(),
        ["Sort"] = Sort == BackupTaskLogic.SortByName ? null : Sort,
    };

    /// <summary>The query with the page: where run and delete return to.</summary>
    public Dictionary<string, string> RouteQuery => Query
        .Append(new KeyValuePair<string, string?>("PageNumber", PageNumber > 1 ? PageNumber.ToString() : null))
        .Where(pair => !string.IsNullOrEmpty(pair.Value))
        .ToDictionary(pair => pair.Key, pair => pair.Value!);

    /// <summary>The route of a row action (run, delete): the job and the query of the list.</summary>
    public Dictionary<string, string> RowRoute(long id)
    {
        var route = RouteQuery;
        route["id"] = id.ToString();
        return route;
    }

    /// <summary>A search or a filter is in effect: an empty list then says "nothing found" instead of offering the first job.</summary>
    public bool Filtered => !string.IsNullOrWhiteSpace(Search) || !string.IsNullOrEmpty(StatusFilter) || LabelId is not null;

    public ToolbarModel Toolbar => new()
    {
        Id = "jobs",
        Info = List.TotalItems == 1 ? "1 Job" : $"{List.TotalItems} Jobs",
        Action = Url.Page("/Tasks/Index")!,
        Label = "Jobs",
        Search = Search,
        SearchPlaceholder = "Jobs durchsuchen …",
        Filters =
        [
            new ToolbarFilter("StatusFilter", "Alle Status", BackupTaskLogic.States.Select(state => new ToolbarOption(state, state)).ToList(), StatusFilter),
            new ToolbarFilter("LabelId", "Alle Tags", Labels.Select(row => new ToolbarOption(row.Label.Id.ToString(), row.Label.Name)).ToList(), LabelId?.ToString()),
        ],
        SortOptions =
        [
            new ToolbarOption(BackupTaskLogic.SortByName, "Name"),
            new ToolbarOption(BackupTaskLogic.SortByUpdated, "Zuletzt geändert"),
        ],
        Sort = Sort,
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Tasks/Index")!, Query);

    public ActionBarModel Actions => new(
    [
        CanEdit ? ActionItem.Create("Job erstellen", Url.Page("/Tasks/Edit")!) : null,
        CanEdit ? new ActionItem("Tags verwalten", "tag", ActionKind.Default) { Url = Url.Page("/Tasks/Labels/Index") } : null,
    ])
    {
        UnderList = true,
    };

    public void OnGet()
    {
        Labels = JobLabelLogic.List(Biz);
        List = BackupTaskLogic.List(Biz, new BackupTaskQuery(Search, StatusFilter, LabelId, Sort, PageNumber));
    }

    public IActionResult OnPostRun(long id)
    {
        var name = BackupTaskLogic.Get(Biz, id)?.Name;
        switch (BackupTaskLogic.RunNow(Biz, id))
        {
            case RunNowResult.Planned:
                TempData["Message"] = $"Job „{name}“ wurde zur sofortigen Ausführung eingeplant.";
                break;
            case RunNowResult.AlreadyPlanned:
                TempData["Error"] = $"Job „{name}“ ist bereits zur Ausführung eingeplant.";
                break;
            default:
                TempData["Error"] = "Den Job gibt es nicht mehr.";
                break;
        }

        return RedirectToPage("/Tasks/Index", RouteQuery);
    }

    public IActionResult OnPostDelete(long id)
    {
        var name = BackupTaskLogic.Get(Biz, id)?.Name;
        if (BackupTaskLogic.Delete(Biz, id))
        {
            TempData["Message"] = $"Job „{name}“ wurde gelöscht.";
        }

        return RedirectToPage("/Tasks/Index", RouteQuery);
    }
}
