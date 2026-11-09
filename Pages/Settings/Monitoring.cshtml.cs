using MatBu.Controls;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Settings;

public class MonitoringModel : AppPageModel
{
    public string Token { get; private set; } = "";
    public string? Message { get; private set; }

    public ActionBarModel Actions => new(
    [
        ActionItem.Back(Url.Page("/Index")!),
        new ActionItem("Token neu erzeugen", "key", ActionKind.Danger) { FormAction = Url.Page("/Settings/Monitoring", "Regenerate"), Confirm = "Das bisherige Token wird sofort ungültig. Neues Token erzeugen?" },
    ]);

    public void OnGet() => Token = SettingsLogic.MonitoringToken(Biz);

    public void OnPostRegenerate()
    {
        Token = SettingsLogic.RegenerateMonitoringToken(Biz);
        Message = "Das Monitoring-Token wurde neu erzeugt. Alte Aufrufe sind sofort ungültig.";
    }
}
