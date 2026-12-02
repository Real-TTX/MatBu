namespace MatBu.Logic;

/// <summary>
/// Turns what the business layer refuses into the answer of the request: without a session a page goes to the sign-in and the API answers
/// 401; a missing permission is 403; a broken rule on the API is 400 with its message (a page shows it at the form itself).
/// </summary>
public sealed class BizExceptionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (SignInRequiredException) when (!context.Response.HasStarted)
        {
            if (IsApi(context))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            context.Response.Redirect("/Login");
        }
        catch (ForbiddenException exception) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            if (IsApi(context))
            {
                await context.Response.WriteAsJsonAsync(new { message = exception.Message });
                return;
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(ForbiddenPage(exception.Message));
        }
        catch (BizException exception) when (!context.Response.HasStarted && IsApi(context))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { message = exception.Message, field = exception.Field });
        }
    }

    private static bool IsApi(HttpContext context) => context.Request.Path.StartsWithSegments("/api");

    private static string ForbiddenPage(string message) =>
        $"""
        <!DOCTYPE html><html lang="de" data-app="matbu" data-look="airy" data-density="compact"><head><meta charset="utf-8" /><meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
        <meta name="theme-color" content="#0b7f8a" /><title>Keine Berechtigung · MatBu</title><link rel="icon" type="image/svg+xml" href="/favicon.svg" />
        <script src="/matui/matui.boot.js"></script><link rel="stylesheet" href="/matui/matui.css" /></head>
        <body><main class="mat-auth" id="main"><div class="mat-auth__card"><div class="mat-auth__brand">
        <span class="mat-logo mat-logo--lg" role="img" aria-label="MatBu"><img src="/img/logo/matbu-mark.svg" alt="" /></span><h1>Keine Berechtigung</h1>
        <p class="mat-muted">{System.Net.WebUtility.HtmlEncode(message)}</p></div>
        <a class="mat-btn mat-btn--primary mat-btn--block" href="/">Zum Dashboard</a></div></main></body></html>
        """;
}
