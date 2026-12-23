using System.Globalization;
using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages;

/// <summary>The history: every run of the jobs with its route, progress and result.</summary>
public class JobsModel : AppPageModel
{
    public const int PageSize = 15;

    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? StatusFilter { get; set; }
    [BindProperty(SupportsGet = true)] public long? LabelId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<TransferJobRow> List { get; private set; } = PagedList<TransferJobRow>.Create([], 1);
    public IReadOnlyList<JobLabel> Labels { get; private set; } = [];
    public bool CanEdit => Biz.CanEdit;
    public bool MayCancel(TransferJob job) => (Biz.CanEdit || Biz.Owns(job.OwnerUserId)) && TransferJobLogic.IsActive(job.State);

    /// <summary>The state of the list (search, filters, sort and page), so a link or a form of a row comes back to the same view.</summary>
    public Dictionary<string, string> RouteValues => Query
        .Append(new KeyValuePair<string, string?>("PageNumber", PageNumber > 1 ? PageNumber.ToString(CultureInfo.InvariantCulture) : null))
        .Where(pair => !string.IsNullOrEmpty(pair.Value))
        .ToDictionary(pair => pair.Key, pair => pair.Value!);

    private string? SelectedState => TransferJobLogic.IsFilterValue(StatusFilter) ? StatusFilter : null;

    private Dictionary<string, string?> Query => new()
    {
        ["Search"] = Search,
        ["StatusFilter"] = SelectedState,
        ["LabelId"] = LabelId?.ToString(CultureInfo.InvariantCulture),
        ["Sort"] = Sort,
    };

    /// <summary>A search or a filter is in effect (the empty list says "nothing found" instead of "nothing yet").</summary>
    public bool Filtered => !string.IsNullOrWhiteSpace(Search) || SelectedState is not null || LabelId is not null;

    public ToolbarModel Toolbar => new()
    {
        Id = "history",
        Action = Url.Page("/Jobs")!,
        Label = "Historie",
        Info = List.TotalItems == 1 ? "1 Ausführung" : $"{List.TotalItems} Ausführungen",
        Search = Search,
        SearchPlaceholder = "Historie, Jobs, Objects oder Ziele durchsuchen …",
        Filters = Filters(),
        SortOptions = [new("updated", "Zuletzt aktualisiert"), new("task", "Job")],
        Sort = Sort ?? "updated",
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Jobs")!, Query);

    public ActionBarModel Actions => new(
    [
        CanEdit ? new ActionItem("Protokoll öffnen", "list") { Url = Url.Page("/Protocol/Index") } : null,
    ])
    { UnderList = true };

    public void OnGet()
    {
        var history = TransferJobLogic.History(Biz, new TransferJobFilter(Search, StatusFilter, LabelId, Sort));
        Labels = history.Labels;
        List = PagedList<TransferJobRow>.Create(history.Rows, PageNumber, PageSize);
    }

    /// <summary>Schedules the job of a failed run again (the button of the row).</summary>
    public IActionResult OnPostRetry(long taskId)
    {
        try
        {
            TransferJobLogic.RetryTask(Biz, taskId);
            TempData["Message"] = "Der Job wurde zur erneuten Ausführung eingeplant.";
        }
        catch (BizException exception)
        {
            TempData["Error"] = exception.Message;
        }

        return RedirectToPage(RouteValues);
    }

    private List<ToolbarFilter> Filters()
    {
        var filters = new List<ToolbarFilter>
        {
            new("StatusFilter", "Alle Status", TransferJobLogic.States.Select(state => new ToolbarOption(state, RunUi.StateLabel(state))).ToList(), SelectedState),
        };

        // Without tags the tag filter has nothing to offer.
        if (Labels.Count > 0)
        {
            var options = Labels.Select(label => new ToolbarOption(label.Id.ToString(CultureInfo.InvariantCulture), label.Name)).ToList();
            filters.Add(new ToolbarFilter("LabelId", "Alle Tags", options, LabelId?.ToString(CultureInfo.InvariantCulture)));
        }

        return filters;
    }
}
