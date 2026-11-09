using MatBu.Controls;
using MatBu.Logic;
using MatBu.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Settings;

public sealed class GeneralModel : AppPageModel
{
    [BindProperty] public GeneralSettings Input { get; set; } = new();
    public string? Message { get; private set; }
    public IReadOnlyList<TimeZoneChoice> TimeZones { get; private set; } = [];
    public TimeZoneState InForce { get; private set; } = new("", "");

    public ActionBarModel Actions => new([ActionItem.Save(), ActionItem.Back(Url.Page("/Index")!)]);

    public void OnGet()
    {
        Input = SettingsLogic.General(Biz);
        LoadView();
    }

    public void OnPostSave()
    {
        if (TryRun(() => Input = SettingsLogic.SaveGeneral(Biz, Input)))
        {
            Message = "Zeitzone gespeichert. Der Zeitplan verwendet ab sofort diese Zeitzone.";
        }

        LoadView();
    }

    private void LoadView()
    {
        TimeZones = SettingsLogic.TimeZones(Biz);
        InForce = SettingsLogic.TimeZoneInForce(Biz);
    }
}
