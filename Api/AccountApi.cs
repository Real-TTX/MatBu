using MatBu.Data;
using MatBu.Models;

namespace MatBu.Api;

/// <summary>The users and the sign-in of the API (session cookie; the pages sign in through /Login).</summary>
public static class AccountApi
{
    public static void MapAccountApi(this WebApplication app)
    {
        app.MapGet("/api/users", (PersistentStore store) => Results.Ok(store.Read().Users.Select(x => new { x.Id, x.UserName, x.Role, x.CreateDate })));
        app.MapGet("/api/auth/me", (HttpContext context, PersistentStore store) =>
        {
            var session = store.Read().UserSessions.FirstOrDefault(x => x.Token == context.Request.Cookies["matbu_session"] && x.ExpiresDate > DateTimeOffset.UtcNow);
            var user = session is null ? null : store.Read().Users.FirstOrDefault(x => x.Id == session.UserId);
            return user is null ? Results.Unauthorized() : Results.Ok(new { user = user.UserName, role = user.Role.ToString() });
        });
        app.MapPost("/api/auth/login", (LoginRequest request, HttpContext context, PersistentStore store) =>
        {
            var user = store.Read().Users.FirstOrDefault(x => x.UserName.Equals(request.UserName, StringComparison.OrdinalIgnoreCase));
            if (user is null || !PersistentStore.VerifyPassword(request.Password, user.PasswordHash)) return Results.Unauthorized();
            var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            store.Update(data => data.UserSessions.Add(new UserSession { Id = store.NextId(data.UserSessions.Select(x => x.Id)), Token = token, UserId = user.Id, ExpiresDate = DateTimeOffset.UtcNow.AddHours(12), CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow }));
            context.Response.Cookies.Append("matbu_session", token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, MaxAge = TimeSpan.FromHours(12) });
            return Results.Ok(new { user = user.UserName, role = user.Role.ToString() });
        }).RequireRateLimiting("login");
        app.MapPost("/api/auth/logout", (HttpContext context, PersistentStore store) => { var token = context.Request.Cookies["matbu_session"]; store.Update(data => data.UserSessions.RemoveAll(x => x.Token == token)); context.Response.Cookies.Delete("matbu_session"); return Results.Ok(); });
    }
}

public record LoginRequest(string UserName, string Password);
