using MatBu.Logic;

namespace MatBu.Pages;

/// <summary>Über MatBu: version, channel and build of this installation (reached through the version at the bottom left of the menu).</summary>
public class AboutModel : AppPageModel
{
    public AboutInfo Info { get; private set; } = null!;

    public void OnGet() => Info = SystemLogic.About(Biz);
}
