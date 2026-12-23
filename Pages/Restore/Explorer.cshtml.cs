using System.Globalization;
using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Restore;

/// <summary>The files of a job's backup versions: timeline, folders of the archive, download and restore into a target.</summary>
public class ExplorerModel : AppPageModel
{
    public const int PageSize = 100;

    [BindProperty(SupportsGet = true)] public long Id { get; set; }
    [BindProperty(SupportsGet = true)] public long? TaskId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Folder { get; set; }
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;
    [BindProperty] public long RestoreTargetId { get; set; }
    [BindProperty] public string? RestoreFolderName { get; set; }
    [BindProperty] public List<string> SelectedPaths { get; set; } = [];
    [BindProperty] public bool IsWholeVersion { get; set; }

    public RestoreExplorer Explorer { get; private set; } = null!;
    public PagedList<RestoreBrowserEntry> Entries { get; private set; } = PagedList<RestoreBrowserEntry>.Create([], 1);

    public TransferJob? Version => Explorer.Version;
    public string TaskName => Version is not null && !string.IsNullOrWhiteSpace(Version.TaskName) ? Version.TaskName : Explorer.Task.Name;
    public bool CanEdit => Biz.CanEdit;
    public bool IsOfComputer => Version is { OwnerUserId: > 0 };

    /// <summary>Administrators and operators restore; the form only makes sense when the archive could be read.</summary>
    public bool ShowRestoreForm => Version is not null && Explorer.Error is null && CanEdit && !IsOfProxmox;

    /// <summary>Guests are restored by Proxmox itself; here their disks can be downloaded.</summary>
    public bool IsOfProxmox => Version is not null && Services.Repository.RepositoryRestoreService.IsOfProxmox(Version);

    /// <summary>The version lies in a deduplicating repository: it can be restored as a whole, and that goes on in the background.</summary>
    public bool IsInRepository => Version is not null && RestoreLogic.IsInRepository(Version);

    public ToolbarModel Toolbar => new()
    {
        Id = "files",
        Info = Entries.TotalItems == 1 ? "1 Eintrag" : $"{Entries.TotalItems} Einträge",
        Action = Url.Page("/Restore/Explorer")!,
        Label = "Dateien",
        Search = Search,
        SearchPlaceholder = "Dateien und Ordner suchen …",
        SortOptions =
        [
            new(RestoreLogic.SortByName, "Name"),
            new(RestoreLogic.SortBySize, "Größe"),
            new(RestoreLogic.SortByModified, "Zuletzt geändert"),
        ],
        Sort = Sort ?? RestoreLogic.SortByName,
        Keep = Location,
    };

    public PagerModel Pager => PagerModel.For(Entries, Url.Page("/Restore/Explorer")!, new Dictionary<string, string?>(Location)
    {
        ["Search"] = Search,
        ["Sort"] = Sort,
    });

    public ActionBarModel Actions => new(
    [
        ShowRestoreForm && Explorer.Targets.Count > 0 ? new ActionItem("Auswahl wiederherstellen", "refresh", ActionKind.Primary) : null,
        Version is null && CanEdit
            ? new ActionItem("Backup jetzt ausführen", "play", ActionKind.Primary) { FormAction = Url.Page("/Tasks/Index", "Run", new { id = Explorer.Task.Id }) }
            : null,
        Version is null ? null : new ActionItem("Ausführungsprotokoll", "file-text") { Url = Url.Page("/Jobs/Details", new { id = Version.Id }) },
        IsOfComputer ? ActionItem.Back(Url.Page("/Computers/Index")!, "Zurück zu den Computern") : ActionItem.Back(Url.Page("/Tasks/Index")!, "Zurück zu den Jobs"),
    ])
    { UnderList = true };

    /// <summary>Where the explorer stands (version, job, folder): kept by the toolbar, the pages and every link of a folder.</summary>
    private Dictionary<string, string?> Location => new()
    {
        ["Id"] = Version?.Id.ToString(CultureInfo.InvariantCulture),
        ["TaskId"] = Explorer.Task.Id.ToString(CultureInfo.InvariantCulture),
        ["Folder"] = Explorer.Folder,
    };

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!await LoadAsync(cancellationToken)) return NotFound();
        RestoreTargetId = Explorer.Targets.FirstOrDefault()?.Id ?? 0;
        RestoreFolderName = Explorer.DefaultFolderName;
        return Page();
    }

    public async Task<IActionResult> OnPostRestoreAsync(CancellationToken cancellationToken)
    {
        RestoreStart? started = null;
        if (!await TryRunAsync(async () => started = await RestoreLogic.RestoreAsync(Biz, Id, RestoreTargetId, SelectedPaths, RestoreFolderName, cancellationToken, IsWholeVersion)))
        {
            // The form again, with the selection, target and folder the person chose and the message of what went wrong.
            if (!await LoadAsync(cancellationToken)) return NotFound();
            return Page();
        }

        if (started!.Result is not { } result)
        {
            TempData["Message"] = "Der Restore läuft im Hintergrund. Diese Seite kann geschlossen werden.";
            return RedirectToPage("/Jobs/Details", new { id = started.RestoreJobId });
        }
        TempData["Message"] = $"Restore Job #{result.RestoreJobId} abgeschlossen: {result.FileCount} Datei(en) nach {result.Destination}.";
        return RedirectToPage(new { id = Id, taskId = TaskId, folder = Folder });
    }

    public async Task<IActionResult> OnGetDownloadAsync(string? entryPath, CancellationToken cancellationToken)
    {
        try
        {
            var file = await RestoreLogic.OpenFileAsync(Biz, Id, entryPath, cancellationToken);
            return file is null ? NotFound() : File(file.Stream, "application/octet-stream", file.DownloadName);
        }
        catch (BizException exception)
        {
            TempData["Error"] = $"Download fehlgeschlagen: {exception.Message}";
            return RedirectToPage(new { id = Id, taskId = TaskId, folder = Folder });
        }
    }

    private async Task<bool> LoadAsync(CancellationToken cancellationToken)
    {
        var explorer = await RestoreLogic.OpenAsync(Biz, Id, TaskId, Folder, Search, Sort, cancellationToken);
        if (explorer is null) return false;
        Explorer = explorer;
        Entries = PagedList<RestoreBrowserEntry>.Create(explorer.Entries, PageNumber, PageSize);
        return true;
    }
}
