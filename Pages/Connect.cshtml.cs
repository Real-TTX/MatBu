using MatBu.Logic;
using MatBu.Services.Desktop;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MatBu.Pages;

/// <summary>A computer has opened this page with its code (or the person types it): whoever is signed in says whether it is theirs.</summary>
public class ConnectModel : AppPageModel
{
    /// <summary>Keeps the code while the person signs in; every way of signing in ends at the start page, which comes back here.</summary>
    public const string CodeCookie = "matbu_connect";

    [BindProperty(SupportsGet = true)] public string? Code { get; set; }

    /// <summary>The computer behind the code, or null.</summary>
    public DesktopComputer? Computer { get; private set; }
    public string? Obstacle { get; private set; }

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        base.OnPageHandlerExecuting(context);
        if (context.Result is not null && Code is { Length: > 0 and <= 20 })
            Response.Cookies.Append(CodeCookie, Code, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = Request.IsHttps, MaxAge = DesktopPairing.Lifetime });
    }

    public void OnGet()
    {
        Response.Cookies.Delete(CodeCookie);
        Load();
        if (Computer is null && !string.IsNullOrWhiteSpace(Code)) ModelState.AddModelError(nameof(Code), "Dieser Code gilt nicht mehr. Bitte auf dem Computer noch einmal beginnen.");
    }

    public IActionResult OnPost()
    {
        Load();
        var name = Computer?.Name;
        if (!TryRun(() => DesktopLogic.Connect(Biz, Code))) return Page();
        TempData["Message"] = $"{name} ist verbunden. Auf dem Computer geht es jetzt weiter.";
        return RedirectToPage("/Computers/Index");
    }

    public IActionResult OnPostRefuse()
    {
        DesktopLogic.Refuse(Biz, Code);
        TempData["Message"] = "Der Computer wurde nicht verbunden.";
        return RedirectToPage("/Computers/Index");
    }

    private void Load()
    {
        Computer = DesktopLogic.FindWaiting(Biz, Code);
        Obstacle = DesktopLogic.FindObstacle(Biz);
    }
}
