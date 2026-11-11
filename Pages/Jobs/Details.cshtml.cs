using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Jobs;

/// <summary>One run: its route, live progress, figures and the protocol of its steps.</summary>
public class DetailsModel : AppPageModel
{
    public const string OverviewTab = "overview";
    public const string LogTab = "log";

    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    public TransferJobDetail Run { get; private set; } = null!;
    public TransferJob Job => Run.Job;

    /// <summary>Administrators and operators cancel a running run that was not asked to stop yet.</summary>
    public bool CanCancel => Biz.CanEdit && Job.State == TransferJobLogic.Running && !Job.CancelRequested;

    public TabsModel Tabs => new()
    {
        Id = "run-tabs",
        Label = "Bereiche der Ausführung",
        Items =
        [
            new TabItem(OverviewTab, "Übersicht", "activity") { PanelId = "run-overview" },
            new TabItem(LogTab, "Ablaufprotokoll", "file-text") { PanelId = "run-log" },
        ],
    };

    public ActionBarModel Actions => new(
    [
        TransferJobLogic.IsBackupVersion(Job) && Job.Method != BackupMethod.ProxmoxNative
            ? new ActionItem("Dateien durchsuchen", "folder") { Url = Url.Page("/Restore/Explorer", new { id = Job.Id, taskId = Job.TaskId }) }
            : null,
        ActionItem.Back(Url.Page("/Jobs")!, "Zur Historie"),
        CanCancel
            ? new ActionItem("Ausführung abbrechen", "stop", ActionKind.Danger)
            {
                FormAction = Url.Page("/Jobs/Details", "Cancel", new { id = Job.Id }),
                Confirm = "Diese Ausführung wirklich abbrechen?",
            }
            : null,
    ]);

    public IActionResult OnGet()
    {
        var run = TransferJobLogic.Get(Biz, Id);
        if (run is null) return NotFound();
        Run = run;
        return Page();
    }

    public IActionResult OnPostCancel()
    {
        switch (TransferJobLogic.Cancel(Biz, Id))
        {
            case CancelOutcome.NotFound:
                return NotFound();
            case CancelOutcome.NotRunning:
                TempData["RunError"] = "Nur laufende Ausführungen können abgebrochen werden.";
                break;
            default:
                TempData["RunSuccess"] = "Abbruch angefordert. Die Ausführung endet, sobald der laufende Schritt anhält.";
                break;
        }

        return RedirectToPage(new { id = Id });
    }
}
