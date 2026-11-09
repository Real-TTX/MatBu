using System.Text;
using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Instances;

/// <summary>The ready compose of a Secondary (with its token) to copy or download, and the renewal of its token.</summary>
public class SetupModel : AppPageModel
{
    public MatBuInstance Instance { get; private set; } = new();
    public string Compose { get; private set; } = string.Empty;
    public string? Error { get; private set; }

    public ActionBarModel Actions => new(
    [
        string.IsNullOrWhiteSpace(Compose) ? null : new ActionItem("Compose herunterladen", "download", ActionKind.Primary) { Url = Url.Page("/Instances/Setup", "Download", new { id = Instance.Id }) },
        ActionItem.Back(Url.Page("/Instances/Index")!),
        new ActionItem("Token erneuern", "key", ActionKind.Danger)
        {
            FormAction = Url.Page("/Instances/Setup", "Regenerate", new { id = Instance.Id }),
            Confirm = "Das bisherige Token wird sofort ungültig. Token wirklich erneuern?",
        },
    ]);

    public IActionResult OnGet(long id) => Load(id) ? Page() : NotFound();

    public IActionResult OnGetDownload(long id)
    {
        if (!Load(id)) return NotFound();
        if (string.IsNullOrWhiteSpace(Compose)) return BadRequest(Error ?? "Das Compose konnte nicht erzeugt werden.");
        return File(Encoding.UTF8.GetBytes(Compose), "application/yaml", "docker-compose.yml");
    }

    public IActionResult OnPostRegenerate(long id)
    {
        try
        {
            InstanceLogic.RegenerateToken(Biz, id);
        }
        catch (BizException)
        {
            return NotFound();
        }

        TempData["Message"] = "Token erneuert. Das bisherige Compose ist sofort ungültig; lade das neue Compose auf der Secondary.";
        return RedirectToPage(new { id });
    }

    private bool Load(long id)
    {
        var setup = InstanceLogic.Setup(Biz, id);
        if (setup is null) return false;
        Instance = setup.Instance;
        Compose = setup.Compose;
        Error = setup.Error;
        return true;
    }
}
