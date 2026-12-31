using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Objects;

public class EditModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    /// <summary>The kind of a new object, from a page that needs one.</summary>
    [BindProperty(Name = "kind", SupportsGet = true)] public ObjectKind? NewKind { get; set; }
    [BindProperty] public BackupObject Input { get; set; } = new() { Direction = ObjectDirection.Both };
    [BindProperty] public string? SmbUsername { get; set; }
    [BindProperty] public string? SmbPassword { get; set; }

    // The parts of the address of Proxmox and of a PBS, which are kept as one text.
    [BindProperty] public string? Server { get; set; }
    [BindProperty] public string? Node { get; set; }
    [BindProperty] public string? DumpStorage { get; set; }
    [BindProperty] public string? DumpPath { get; set; }
    [BindProperty] public string? Datastore { get; set; }
    [BindProperty] public string? PveStorage { get; set; }
    [BindProperty] public string? PbsNamespace { get; set; }
    [BindProperty] public bool AcceptsAnyCertificate { get; set; }

    /// <summary>What can be chosen; a kind that is no longer offered stays only with the object that has it.</summary>
    public IEnumerable<ObjectKind> Kinds => BackupObjectLogic.Kinds.Contains(Input.Kind) ? BackupObjectLogic.Kinds : BackupObjectLogic.Kinds.Append(Input.Kind);
    public bool SignsInItself => Id is not null && ObjectConnectivityTester.SignsInItself(Input);

    public IReadOnlyList<MatBuInstance> Instances { get; private set; } = [];
    public bool HasStoredSmbCredential { get; private set; }
    /// <summary>The page has shown no box, whatever has become of the target since.</summary>
    [BindProperty] public bool IsEncryptionLocked { get; set; }
    /// <summary>Whether the target is encrypted can be chosen only as long as nothing lies there.</summary>
    public bool CanChangeEncryption { get; private set; } = true;
    /// <summary>What has to be done with the key of this target before something is written there.</summary>
    public string? KeyHint => Id is null ? null : RepositoryLogic.KeyHint(Biz, Id.Value);
    public string? SmbPathSummary => BackupObjectLogic.SmbSummary(Input.Kind, Input.Location);

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        SignsInItself ? null : new ActionItem("Speichern & testen", "refresh") { FormAction = Url.Page("/Objects/Edit", "Test", new { id = Id }) },
        Id is not null && RepositoryLogic.CanHoldRepository(Input) ? new ActionItem("Repository", "archive") { Url = Url.Page("/Objects/Repository", new { id = Id }) } : null,
        Id is not null && TimeMachineLogic.CanServe(Input) && (!Input.IsEncrypted || TimeMachineLogic.Get(Biz, Id.Value) is { Accesses.Count: > 0 }) ? new ActionItem("Time Machine", "monitor") { Url = Url.Page("/Objects/TimeMachine", new { id = Id }) } : null,
        ActionItem.Back(Url.Page("/Objects/Index")!),
        Id is null ? null : ActionItem.Delete(Url.Page("/Objects/Edit", "Delete", new { id = Id })!, "Object wirklich löschen?"),
    ]);

    public IActionResult OnGet()
    {
        Biz.RequireEditor();
        Instances = BackupObjectLogic.Instances(Biz);
        if (Id is null)
        {
            if (NewKind is { } kind && BackupObjectLogic.Kinds.Contains(kind)) Input.Kind = kind;
            return Page();
        }

        var detail = BackupObjectLogic.Get(Biz, Id.Value);
        if (detail is null) return NotFound();
        Input = detail.Object;
        ReadAddress();
        SmbUsername = detail.CredentialUserName;
        HasStoredSmbCredential = detail.HasStoredCredential;
        CanChangeEncryption = detail.CanChangeEncryption;
        return Page();
    }

    public async Task<IActionResult> OnPost(CancellationToken cancellationToken)
    {
        if (!await SaveAsync(cancellationToken)) return Page();
        TempData["Message"] = "Object gespeichert.";
        if (_problem is not null) return ShowProblem();
        return KeyHint is null ? RedirectToPage("/Objects/Index") : RedirectToPage("/Objects/Repository", new { id = Id });
    }

    public async Task<IActionResult> OnPostTest(CancellationToken cancellationToken)
    {
        if (!await SaveAsync(cancellationToken)) return Page();
        if (_problem is not null) return ShowProblem();
        var result = await BackupObjectLogic.TestAsync(Biz, Id!.Value, cancellationToken);
        // A passed test is a toast that goes by itself, a failed one an alert that stays (the layout shows both, _Flash).
        if (result is not null) TempData[result.Success ? "Message" : "Error"] = $"{result.Message} ({result.DurationMs} ms)";
        return RedirectToPage("/Objects/Edit", new { id = Id });
    }

    public IActionResult OnPostDelete()
    {
        if (Id is null) return RedirectToPage("/Objects/Index");
        if (!TryRun(() => BackupObjectLogic.Delete(Biz, Id.Value)))
        {
            PreparePostedPage();
            return Page();
        }

        TempData["Message"] = "Object gelöscht.";
        return RedirectToPage("/Objects/Index");
    }

    /// <summary>The object is saved, but what lies at the target does not go with it.</summary>
    private string? _problem;

    private IActionResult ShowProblem()
    {
        TempData["Error"] = _problem;
        return RedirectToPage("/Objects/Edit", new { id = Id });
    }

    private void ReadAddress()
    {
        try
        {
            if (Input.Kind == ObjectKind.Proxmox && Input.Location.Length > 0)
            {
                var place = ProxmoxLocation.Parse(Input.Location);
                (Server, Node, DumpStorage, DumpPath, AcceptsAnyCertificate) = (place.Endpoint.ToString().TrimEnd('/'), place.Node, place.Storage, place.ExportPath, !place.VerifyTls);
            }
            else if (Input.Kind == ObjectKind.ProxmoxBackupServer)
            {
                var place = ProxmoxBackupServerLocation.Parse(Input.Location);
                (Server, Datastore, PveStorage, PbsNamespace, AcceptsAnyCertificate) = (place.Endpoint.ToString().TrimEnd('/'), place.Datastore, place.PveStorage, place.Namespace, !place.VerifyTls);
            }
        }
        catch (FormatException) { Server = Input.Location; }
    }

    private string? ComposeLocation() => Input.Kind switch
    {
        ObjectKind.Proxmox => ProxmoxLocation.Compose(Server, Node, DumpStorage, DumpPath, !AcceptsAnyCertificate),
        ObjectKind.ProxmoxBackupServer => ProxmoxBackupServerLocation.Compose(Server, Datastore, PveStorage, PbsNamespace, !AcceptsAnyCertificate),
        _ => Input.Location
    };

    /// <summary>The field of the form a problem with the address belongs to.</summary>
    private string AddressField() => Input.Kind switch
    {
        ObjectKind.Proxmox => string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(DumpStorage) && string.IsNullOrWhiteSpace(DumpPath) ? nameof(Server) : string.IsNullOrWhiteSpace(DumpStorage) ? nameof(DumpStorage) : nameof(DumpPath),
        ObjectKind.ProxmoxBackupServer => string.IsNullOrWhiteSpace(Server) ? nameof(Server) : string.IsNullOrWhiteSpace(Datastore) ? nameof(Datastore) : string.IsNullOrWhiteSpace(PveStorage) ? nameof(PveStorage) : nameof(Server),
        _ => "Input.Location"
    };

    private async Task<bool> SaveAsync(CancellationToken cancellationToken)
    {
        // The model binder knows nothing of these: the business layer checks the object as a whole.
        ModelState.Clear();
        bool? isEncrypted = IsEncryptionLocked || Id is not null && BackupObjectLogic.Get(Biz, Id.Value)?.CanChangeEncryption == false ? null : Input.IsEncrypted;
        var input = new BackupObjectInput(Input.Name, Input.Kind, Input.Direction, ComposeLocation(), Input.Detail, Input.InstanceId, SmbUsername, SmbPassword, isEncrypted);
        if (await TryRunAsync(async () =>
            {
                try { (Id, _problem) = await BackupObjectLogic.SaveAsync(Biz, Id, input, cancellationToken); }
                catch (BizException exception) when (exception.Field == "Input.Location") { throw new BizException(exception.Message, AddressField()); }
            })) return true;

        PreparePostedPage();
        return false;
    }

    private void PreparePostedPage()
    {
        Instances = BackupObjectLogic.Instances(Biz);
        var detail = Id is null ? null : BackupObjectLogic.Get(Biz, Id.Value);
        HasStoredSmbCredential = detail?.HasStoredCredential == true;
        CanChangeEncryption = detail?.CanChangeEncryption != false;
        if ((IsEncryptionLocked || !CanChangeEncryption) && detail is not null) Input.IsEncrypted = detail.Object.IsEncrypted;
        var stored = detail?.Object;
        Input.LastTestDate = stored?.LastTestDate;
        Input.LastTestMessage = stored?.LastTestMessage ?? string.Empty;
        Input.Status = stored?.Status ?? ObjectStatus.Warning;
    }
}
