using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatBu.Pages;

/// <summary>
/// The base of every page behind the sign-in. Without a session the page sends the browser to the sign-in before any handler runs. The data
/// comes from the business layer (<see cref="Biz"/> and the static <c>*Logic</c> classes), which checks the permissions itself.
/// </summary>
public abstract class AppPageModel : PageModel
{
    private readonly PersistentStore? _legacyStore;

    protected AppPageModel()
    {
    }

    [Obsolete("Pages read through the business layer (Biz and the *Logic classes), not through the store.")]
    protected AppPageModel(PersistentStore store) => _legacyStore = store;

    /// <summary>The business context of this request (the signed-in user, the store, the services).</summary>
    protected Biz Biz => HttpContext.RequestServices.GetRequiredService<Biz>();

    public AppUser? CurrentUser => Biz.User;

    [Obsolete("Pages read through the business layer (Biz and the *Logic classes), not through the store.")]
    protected PersistentStore Store => _legacyStore ?? Biz.Store;

    [Obsolete("The base class checks the sign-in before every handler; use CurrentUser.")]
    protected bool LoadUser() => CurrentUser is not null;

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        if (Biz.User is null)
        {
            context.Result = RedirectToPage("/Login");
        }
    }

    /// <summary>
    /// Runs an operation of the business layer for a form: a broken rule (<see cref="BizException"/>) becomes the error of its field and the
    /// answer is false, so the handler shows the form again. A form whose values could not even be read (a number field with text) does not
    /// run the operation at all.
    /// </summary>
    protected bool TryRun(Action operation)
    {
        if (!ModelState.IsValid)
        {
            return false;
        }

        try
        {
            operation();
            return true;
        }
        catch (BizException exception)
        {
            ModelState.AddModelError(exception.Field ?? string.Empty, exception.Message);
            return false;
        }
    }

    /// <inheritdoc cref="TryRun(Action)"/>
    protected async Task<bool> TryRunAsync(Func<Task> operation)
    {
        if (!ModelState.IsValid)
        {
            return false;
        }

        try
        {
            await operation();
            return true;
        }
        catch (BizException exception)
        {
            ModelState.AddModelError(exception.Field ?? string.Empty, exception.Message);
            return false;
        }
    }
}
