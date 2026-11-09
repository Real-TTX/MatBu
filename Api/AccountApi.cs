using MatBu.Logic;
using MatBu.Services;

namespace MatBu.Api;

/// <summary>The users and the sign-in of the API (session cookie; the pages sign in through /Login).</summary>
public static class AccountApi
{
    public static void MapAccountApi(this WebApplication app)
    {
        app.MapGet("/api/users", (Biz biz) =>
            Results.Ok(UserLogic.List(biz).Select(row => new { row.User.Id, row.User.UserName, row.User.Role, row.User.CreateDate })));

        app.MapGet("/api/auth/me", (Biz biz) =>
            biz.User is null ? Results.Unauthorized() : Results.Ok(new { user = biz.User.UserName, role = biz.User.Role.ToString() }));

        app.MapPost("/api/auth/login", (LoginRequest request, HttpContext context, UserAccountService accounts) =>
        {
            var user = accounts.FindByPassword(request.UserName, request.Password);
            if (user is null) return Results.Unauthorized();
            var token = accounts.CreateSession(user.Id);
            context.Response.Cookies.Append(UserAccountService.SessionCookie, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = context.Request.IsHttps,
                MaxAge = UserAccountService.SessionLifetime,
            });
            return Results.Ok(new { user = user.UserName, role = user.Role.ToString() });
        }).RequireRateLimiting("login");

        app.MapPost("/api/auth/logout", (HttpContext context, UserAccountService accounts) =>
        {
            accounts.EndSession(context.Request.Cookies[UserAccountService.SessionCookie]);
            context.Response.Cookies.Delete(UserAccountService.SessionCookie);
            return Results.Ok();
        });
    }
}

public record LoginRequest(string UserName, string Password);
