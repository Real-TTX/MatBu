using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Protocol;

/// <summary>The protocol of all runs: their steps, newest first.</summary>
public class IndexModel : AppPageModel
{
    public const int PageSize = 25;

    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? StageFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string? StateFilter { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public PagedList<ProtocolEntry> List { get; private set; } = PagedList<ProtocolEntry>.Create([], 1);
    public IReadOnlyList<string> Stages { get; private set; } = [];
    public IReadOnlyList<string> States { get; private set; } = [];

    private string? SelectedStage => TransferJobLogic.IsFilterValue(StageFilter) ? StageFilter : null;
    private string? SelectedState => TransferJobLogic.IsFilterValue(StateFilter) ? StateFilter : null;

    /// <summary>A search or a filter is in effect (the empty list says "nothing found" instead of "nothing yet").</summary>
    public bool Filtered => !string.IsNullOrWhiteSpace(Search) || SelectedStage is not null || SelectedState is not null;

    public ToolbarModel Toolbar => new()
    {
        Id = "protocol",
        Action = Url.Page("/Protocol/Index")!,
        Label = "Protokoll",
        Info = List.TotalItems == 1 ? "1 Eintrag" : $"{List.TotalItems} Einträge",
        Search = Search,
        SearchPlaceholder = "Meldungen, Jobs, Instanzen oder Pfade durchsuchen …",
        Filters =
        [
            new ToolbarFilter("StageFilter", "Alle Schritte", Stages.Select(stage => new ToolbarOption(stage, stage)).ToList(), SelectedStage),
            new ToolbarFilter("StateFilter", "Alle Status", States.Select(state => new ToolbarOption(state, RunUi.StepLabel(state))).ToList(), SelectedState),
        ],
        SortOptions = [new("newest", "Neueste zuerst"), new("oldest", "Älteste zuerst")],
        Sort = Sort ?? "newest",
    };

    public PagerModel Pager => PagerModel.For(List, Url.Page("/Protocol/Index")!, new Dictionary<string, string?>
    {
        ["Search"] = Search,
        ["StageFilter"] = SelectedStage,
        ["StateFilter"] = SelectedState,
        ["Sort"] = Sort,
    });

    public ActionBarModel Actions => new(
    [
        new ActionItem("Historie öffnen", "clock") { Url = Url.Page("/Jobs") },
    ])
    { UnderList = true };

    public void OnGet()
    {
        var protocol = ProtocolLogic.List(Biz, new ProtocolFilter(Search, StageFilter, StateFilter, Sort));
        Stages = protocol.Stages;
        States = protocol.States;
        List = PagedList<ProtocolEntry>.Create(protocol.Entries, PageNumber, PageSize);
    }
}
