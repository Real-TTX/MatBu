using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace MatBu.Pages.Tasks;

/// <summary>How the source of a job signs in at MatBu: the command for Proxmox, or the steps for a Mac.</summary>
public class ConnectModel : AppPageModel
{
    private const string SecretKey = "SourceSecret";

    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    public SourceConnection Connection { get; private set; } = null!;
    /// <summary>Right after it was made: the only time the token or password is shown.</summary>
    public string? NewSecret { get; private set; }
    /// <summary>The source is set up already and only needs the new token or password.</summary>
    public bool IsRenewed { get; private set; }

    public bool IsAdmin => Biz.IsAdmin;
    public bool IsOnPrimary => Connection.Instance.Role == InstanceRole.Primary;
    public string SecretName => Connection.Mac is null ? "Token" : "Passwort";
    /// <summary>The address Proxmox reaches this MatBu at. That of a Secondary is not known here.</summary>
    public ProxmoxAddress Address => IsOnPrimary
        ? ProxmoxAddress.Resolve(Biz.Service<GeneralSettingsStore>().Read().ProxmoxAddress, Biz.Service<MatPlatformSettings>().AppPublicUrl, Request.IsHttps, Request.Host, Connection.Proxmox!.Access.ReceiverPort)
        : new ProxmoxAddress("<Adresse von " + Connection.Instance.Name + ">", Connection.Proxmox!.Access.ReceiverPort, IsHttps: false);
    public MacServer Server => MacServer.Of(Connection.Instance, Request.Host.Host);

    public (string Tone, string Text) State =>
        !Connection.IsEnabled ? ("mat-pill--plain", "Ausgeschaltet")
        : Connection.Mac?.Access.IsConnected == true ? ("mat-pill--info", "Mac verbunden")
        : Connection.IsReady ? ("mat-pill--ok", "Bereit")
        : ("mat-pill--warn", "Nicht bereit");

    public ActionBarModel Actions => new(
    [
        new ActionItem("Job bearbeiten", "edit") { Url = Url.Page("/Tasks/Edit", new { id = Id }) },
        new ActionItem(Connection.Mac is null ? "Neues Token" : "Neues Passwort", "key")
        {
            FormAction = Url.Page("/Tasks/Connect", "Renew", new { id = Id }),
            Confirm = Connection.Mac is null
                ? "Mit dem bisherigen Token kommt Proxmox dann nicht mehr herein; eine laufende Sicherung oder Wiederherstellung bricht ab. Neues Token erzeugen?"
                : "Mit dem bisherigen Passwort kommt der Mac dann nicht mehr herein; ein laufendes Backup bricht ab. Neues Passwort erzeugen?"
        },
        ActionItem.Back(Url.Page("/Tasks/Index")!),
    ]);

    public IActionResult OnGet()
    {
        if (!Load()) return NotFound();
        if (TempData[SecretKey] is not string shown || shown.Split('|') is not [var id, var renewed, var secret] || id != Id.ToString()) return Page();
        (NewSecret, IsRenewed) = (secret, renewed == "1");
        Response.Headers.CacheControl = "no-store";
        // Without the certificate the command is not complete yet: the token stays for the next look.
        if (!Connection.IsReady && Connection.IsEnabled) TempData.Keep(SecretKey);
        return Page();
    }

    public async Task<IActionResult> OnPostRenew(CancellationToken cancellationToken)
    {
        ModelState.Clear();
        var secret = "";
        if (!TryRun(() => secret = SourceConnectionLogic.Renew(Biz, Id))) return Load() ? Page() : NotFound();
        await ShowSecretAsync(Biz, TempData, Id, secret, isRenewed: true, cancellationToken);
        return RedirectToPage(new { id = Id });
    }

    /// <summary>Hands a new token or password to the page of the job, which shows it once.</summary>
    internal static Task ShowSecretAsync(Biz biz, ITempDataDictionary tempData, long taskId, string secret, bool isRenewed, CancellationToken cancellationToken)
    {
        tempData[SecretKey] = $"{taskId}|{(isRenewed ? 1 : 0)}|{secret}";
        return SourceConnectionLogic.WaitAsync(biz, taskId, cancellationToken);
    }

    private bool Load()
    {
        if (SourceConnectionLogic.Get(Biz, Id) is not { } connection) return false;
        Connection = connection;
        return true;
    }
}
