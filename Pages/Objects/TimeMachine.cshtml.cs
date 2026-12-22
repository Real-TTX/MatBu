using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.TimeMachine;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Objects;

/// <summary>The Macs that back up with Time Machine to a target: their accesses, what each takes of its space, and how a Mac is connected.</summary>
public class TimeMachineModel : AppPageModel
{
    public sealed class AccessInput
    {
        public long? Id { get; set; }
        public string? Name { get; set; }
        public bool Enabled { get; set; } = true;
        public long LimitGigabytes { get; set; } = 1000;
    }

    [BindProperty(SupportsGet = true)] public long Id { get; set; }
    /// <summary>The access that is being changed; 0 = a new one.</summary>
    [BindProperty(SupportsGet = true)] public long? Edit { get; set; }
    [BindProperty] public AccessInput Access { get; set; } = new();
    [BindProperty] public int Port { get; set; }

    public TimeMachineView View { get; private set; } = null!;
    /// <summary>Right after an access was made: the only time its password is shown.</summary>
    public (long AccessId, string Password)? NewPassword { get; private set; }

    public bool CanEdit => Biz.CanEdit;
    /// <summary>The address the Macs reach this MatBu at. That of a Secondary is not known here.</summary>
    public bool IsOnPrimary => View.Instance.Role == InstanceRole.Primary;
    /// <summary>
    /// Time Machine keeps the password of an address without its port and then does not find it again ("Authentication error" with macOS 27.2). With a port of
    /// its own the server is therefore chosen by its name in the network; the Finder takes the address all the same.
    /// </summary>
    public bool HasOwnPort => View.Instance.TimeMachinePort != TimeMachineRules.DefaultPort;
    public string ServerName => TimeMachineRules.ServerNameOf(View.Instance.Name);
    public string Address => $"smb://{(IsOnPrimary ? Request.Host.Host : $"<Adresse von {View.Instance.Name}>")}{(HasOwnPort ? $":{View.Instance.TimeMachinePort}" : "")}/{TimeMachineRules.ShareName}";

    public ActionBarModel Actions => new([ActionItem.Back(Url.Page("/Objects/Index")!)]) { UnderList = true };

    public IActionResult OnGet()
    {
        if (!Load()) return NotFound();
        if (Edit is > 0 && View.Accesses.FirstOrDefault(item => item.Access.Id == Edit)?.Access is { } access)
            Access = new AccessInput { Id = access.Id, Name = access.Name, Enabled = access.Enabled, LimitGigabytes = access.LimitBytes / TimeMachineLogic.Gigabyte };
        if (TempData["TimeMachinePassword"] is string shown && shown.Split('|') is [var id, var password] && long.TryParse(id, out var accessId)) NewPassword = (accessId, password);
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAccess(CancellationToken cancellationToken)
    {
        // Only the fields of the form for an access count here.
        ModelState.Remove(nameof(Port));
        (long Id, string? Password) saved = default;
        if (!ModelState.IsValid || !TryRun(() => saved = TimeMachineLogic.SaveAccess(Biz, Id, Access.Id, new TimeMachineAccessInput(Access.Name, Access.Enabled, Access.LimitGigabytes))))
        {
            Edit = Access.Id ?? 0;
            return Load() ? Page() : NotFound();
        }
        if (saved.Password is not null) TempData["TimeMachinePassword"] = $"{saved.Id}|{saved.Password}";
        else TempData["Message"] = "Zugang gespeichert.";
        await TimeMachineLogic.WaitForServerAsync(Biz, saved.Id, cancellationToken);
        return RedirectToPage(null, null, new { id = Id }, $"access-{saved.Id}");
    }

    public async Task<IActionResult> OnPostRenewPassword(long accessId, CancellationToken cancellationToken)
    {
        ModelState.Clear();
        var password = "";
        if (!TryRun(() => password = TimeMachineLogic.RenewPassword(Biz, Id, accessId))) return Done(false, "");
        TempData["TimeMachinePassword"] = $"{accessId}|{password}";
        await TimeMachineLogic.WaitForServerAsync(Biz, accessId, cancellationToken);
        return RedirectToPage(null, null, new { id = Id }, $"access-{accessId}");
    }

    public IActionResult OnPostDeleteAccess(long accessId)
    {
        ModelState.Clear();
        return Done(TryRun(() => TimeMachineLogic.DeleteAccess(Biz, Id, accessId)), "Zugang gelöscht. Seine Backups liegen weiter auf der Platte.");
    }

    public IActionResult OnPostSavePort()
    {
        var port = Port;
        ModelState.Clear();
        return Done(TryRun(() => TimeMachineLogic.SavePort(Biz, Id, port)), "Port gespeichert. Er muss auch im Compose stehen.");
    }

    private IActionResult Done(bool succeeded, string message)
    {
        if (succeeded) TempData["Message"] = message;
        else TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(item => item.Errors).Select(item => item.ErrorMessage));
        return RedirectToPage(new { id = Id, edit = (long?)null });
    }

    private bool Load()
    {
        if (TimeMachineLogic.Get(Biz, Id) is not { } view) return false;
        View = view;
        return true;
    }
}
