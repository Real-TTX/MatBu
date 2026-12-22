using MatBu.Logic;

namespace MatBu.Pages;

public class IndexModel : AppPageModel
{
    public DashboardOverview Overview { get; private set; } = null!;

    /// <summary>What has to be entered again (administrators only).</summary>
    public IReadOnlyList<string> LostHints { get; private set; } = [];

    public bool CanEdit => Biz.CanEdit;

    public string Greeting => DateTimeOffset.Now.Hour switch
    {
        < 11 => "Guten Morgen",
        < 17 => "Guten Tag",
        _ => "Guten Abend",
    };

    public void OnGet()
    {
        Overview = DashboardLogic.Overview(Biz);
        LostHints = DashboardLogic.LostHints(Biz);
    }
}
