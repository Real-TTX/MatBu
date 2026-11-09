using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages;

public class IndexModel : AppPageModel
{
    public DashboardOverview Overview { get; private set; } = null!;

    public bool CanEdit => Biz.CanEdit;

    public string Greeting => DateTimeOffset.Now.Hour switch
    {
        < 11 => "Guten Morgen",
        < 17 => "Guten Tag",
        _ => "Guten Abend",
    };

    public ActionBarModel Actions => new(
    [
        CanEdit ? ActionItem.Create("Job erstellen", Url.Page("/Tasks/Edit")!) : null,
        new ActionItem("Historie", "history") { Url = Url.Page("/Jobs") },
    ]);

    public void OnGet() => Overview = DashboardLogic.Overview(Biz);
}
