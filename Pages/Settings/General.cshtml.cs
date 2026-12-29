using MatBu.Controls;
using MatBu.Logic;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Settings;

public sealed class GeneralModel : AppPageModel
{
    [BindProperty] public GeneralSettings Input { get; set; } = new();
    public IReadOnlyList<TimeZoneChoice> TimeZones { get; private set; } = [];
    public TimeZoneState InForce { get; private set; } = new("", "");

    /// <summary>What counts while the field is empty.</summary>
    public string AutomaticProxmoxAddress
    {
        get
        {
            var address = ProxmoxAddress.Resolve(null, Biz.Service<MatPlatformSettings>().AppPublicUrl, Request.IsHttps, Request.Host, ProxmoxReceiverOptions.DefaultPort);
            return address.IsHttps ? $"https://{address.Server}{(address.Port == 443 ? "" : ":" + address.Port)}" : $"{address.Server}:{address.Port}";
        }
    }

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
            TempData["Message"] = "Einstellungen gespeichert.";
        }

        LoadView();
    }

    private void LoadView()
    {
        TimeZones = SettingsLogic.TimeZones(Biz);
        InForce = SettingsLogic.TimeZoneInForce(Biz);
    }
}
