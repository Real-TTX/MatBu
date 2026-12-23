using MatBu.Data;
using MatBu.Models;
using MatBu.Services;

namespace MatBu.Logic;

/// <summary>Nobody is signed in: a page sends the browser to the sign-in, the API answers 401.</summary>
public sealed class SignInRequiredException() : Exception("Bitte melde dich an.");

/// <summary>An action is not allowed for the person who asked: the request ends with 403, whatever the page did or did not check.</summary>
public sealed class ForbiddenException(string message = "Dafür fehlt die Berechtigung.") : Exception(message);

/// <summary>A rule of the business was broken ("the name is taken"): the message is for the person and is shown at the form field <see cref="Field"/>.</summary>
public sealed class BizException(string message, string? field = null) : Exception(message)
{
    public string? Field { get; } = field;
}

/// <summary>
/// What every operation of the business layer works with: the store, who is acting and the shared services. The logic itself lives in
/// static classes (<c>BackupTaskLogic</c>, <c>BackupObjectLogic</c> ...) that take this as their first argument, and every one of them checks
/// the permission itself (<see cref="RequireAdmin"/>, <see cref="RequireEditor"/>): a page or an endpoint that forgets to check opens nothing.
/// Pages and endpoints never read the store themselves.
/// </summary>
public sealed class Biz(PersistentStore store, AppUser? user, IServiceProvider services)
{
    public PersistentStore Store { get; } = store;

    /// <summary>The signed-in user of this request, or null.</summary>
    public AppUser? User { get; } = user;

    public IServiceProvider Services { get; } = services;

    public bool IsSignedIn => User is not null;

    public bool IsAdmin => User?.Role == UserRole.Admin;

    /// <summary>Administrators and operators change jobs, objects, instances and tags; the role User has its own computers (<see cref="Ownership"/>) and nothing else.</summary>
    public bool CanEdit => User?.Role is UserRole.Admin or UserRole.Operator;

    public long UserId => User?.Id ?? throw new SignInRequiredException();

    public static DateTimeOffset Now => DateTimeOffset.UtcNow;

    public void RequireSignedIn()
    {
        if (User is null)
        {
            throw new SignInRequiredException();
        }
    }

    public void RequireEditor()
    {
        RequireSignedIn();
        if (!CanEdit)
        {
            throw new ForbiddenException("Das dürfen nur Administratoren und Operatoren.");
        }
    }

    public void RequireAdmin()
    {
        RequireSignedIn();
        if (!IsAdmin)
        {
            throw new ForbiddenException("Das dürfen nur Administratoren.");
        }
    }

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Sets who created or changed <paramref name="entity"/> and when (the audit columns of every table).</summary>
    public void Stamp(AuditedEntity entity, bool created)
    {
        var now = Now;
        if (created)
        {
            entity.CreateDate = now;
            entity.CreateUserId = User?.Id ?? 0;
        }

        entity.UpdateDate = now;
        entity.UpdateUserId = User?.Id ?? 0;
    }

    /// <summary>The business context of a web request: the user of its session cookie.</summary>
    public static Biz ForRequest(IServiceProvider services)
    {
        var store = services.GetRequiredService<PersistentStore>();
        var token = services.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Cookies[UserAccountService.SessionCookie];
        return new Biz(store, store.FindSessionUser(token), services);
    }
}
