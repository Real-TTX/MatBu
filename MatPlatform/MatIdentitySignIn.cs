// MatPlatform 2.6.0 – a copy from MatDesign, do not edit here
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace MatPlatform;

/// <summary>A person MatIdentity has signed in, as the app gets it to find or create its local user.</summary>
/// <param name="Subject">The claim <c>sub</c>: the stable id of the person; match the local user by it first.</param>
/// <param name="Email">The claim <c>email</c>: an existing local user with this address is linked only when MatIdentity confirmed it (<see cref="EmailVerified"/>), and then
/// by the app's <see cref="IMatIdentityAccountLinks"/> or after the account's password (<see cref="MatIdentitySignInResult.LinkRequired"/>).</param>
/// <param name="Name">The claim <c>name</c>.</param>
/// <param name="PreferredUserName">The claim <c>preferred_username</c>.</param>
/// <param name="Role">The role claim (<see cref="MatIdentitySignInOptions.RoleClaim"/>): one of the app's roles when MatIdentity decides the role, null when the app does.</param>
/// <param name="IdToken">The ID token; keep it with the local session, the sign-out at MatIdentity needs it (<see cref="MatIdentitySignIn.SignOutAtIdentity"/>).</param>
/// <param name="Principal">All claims, for anything else.</param>
public sealed record MatIdentityPerson(string Subject, string? Email, string? Name, string? PreferredUserName, string? Role, string? IdToken, ClaimsPrincipal Principal)
{
    /// <summary>
    /// The claim <c>sid</c> of the ID token (1.4.0): the session at MatIdentity this sign-in belongs to. Keep it with the local session: a logout token
    /// that names it ends only that session (<see cref="IMatIdentitySessions"/>). Null when MatIdentity sent none.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// 2.6.0: the claim <c>email_verified</c>: the person proved <see cref="Email"/> at MatIdentity (a link in a mail, or an administrator vouched for it). Only then may an
    /// existing local account be linked by its address (<see cref="MatIdentitySignInResult.LinkRequired"/>); false when the claim is missing or not <c>true</c>.
    /// </summary>
    public bool EmailVerified { get; init; }

    /// <summary>
    /// 2.4.0: the claim <c>entitlements</c>: the person's permissions in this app (those of the role included). Null when MatIdentity does not decide the roles of
    /// this app (no <see cref="Role"/>): the app decides itself. <see cref="MatAccess"/> keeps it for later questions.
    /// </summary>
    public IReadOnlyList<string>? Permissions { get; init; }

    /// <summary>
    /// 2.4.0: the claim <c>mat_quotas</c>: the quotas MatIdentity set for the person in this app; a null value is no limit, a key that is not there the app's own
    /// setting. Empty without a <see cref="Role"/>.
    /// </summary>
    public IReadOnlyDictionary<string, long?>? Quotas { get; init; }
}

/// <summary>What the app answers to a person MatIdentity signed in.</summary>
public sealed record MatIdentitySignInResult(bool Succeeded, string? Error = null)
{
    /// <summary>The key of the local account the person has to prove before it is linked (<see cref="LinkRequired"/>), else null.</summary>
    public string? LinkAccount { get; init; }

    public static MatIdentitySignInResult Success() => new(true);

    public static MatIdentitySignInResult Refused(string error) => new(false, error);

    /// <summary>
    /// No local user has the person's <c>sub</c>, but one unlinked, active account matches by its e-mail (or user name). No second account is created, and the
    /// account is linked only when MatIdentity confirmed the address (2.6.0, <see cref="MatIdentityPerson.EmailVerified"/>; else the person is sent to the local sign-in
    /// with <c>?ssoError=1&amp;unverified=1</c> and nothing is kept). With a confirmed address the package asks the app's <see cref="IMatIdentityAccountLinks"/>, when it has
    /// one, to link <paramref name="account"/> (the app's key of it) and remember the <c>sub</c>; without one (or when it answers this again) the package keeps a
    /// <see cref="MatIdentityPendingLink"/> and sends the browser to the local sign-in (<c>LoginPath?local=1&amp;link=1</c>), where the app links the account after its
    /// password (<see cref="MatIdentityPendingLink.TakeFor"/>).
    /// </summary>
    public static MatIdentitySignInResult LinkRequired(string account)
    {
        ArgumentException.ThrowIfNullOrEmpty(account);
        return new(false) { LinkAccount = account };
    }
}

/// <summary>The app's side of the sign-in through MatIdentity.</summary>
public interface IMatIdentityUsers
{
    /// <summary>
    /// Finds the local user by <see cref="MatIdentityPerson.Subject"/> (else, when one unlinked account has the same e-mail, answers
    /// <see cref="MatIdentitySignInResult.LinkRequired"/>: it is linked only after its password; else creates one), follows
    /// <see cref="MatIdentityPerson.Role"/> when it is set, and signs the user in with the app's own cookie or session (keeping
    /// <see cref="MatIdentityPerson.IdToken"/> for the sign-out), writing it to the activity log. Refused: the person lands on the access-denied page.
    /// </summary>
    Task<MatIdentitySignInResult> SignInAsync(MatIdentityPerson person, HttpContext http, CancellationToken ct);
}

/// <summary>
/// Optional (2.6.0): the app links an existing account to a person whose address MatIdentity confirmed, without the account's password. The package calls it only
/// after <see cref="IMatIdentityUsers.SignInAsync"/> answered <see cref="MatIdentitySignInResult.LinkRequired"/> and only when
/// <see cref="MatIdentityPerson.EmailVerified"/> is true. Implement it on the class of <see cref="IMatIdentityUsers"/> (<c>AddMatIdentitySignIn</c> registers it then)
/// or register it yourself. Without it the account is linked after its password, as before.
/// </summary>
public interface IMatIdentityAccountLinks
{
    /// <summary>
    /// Links <paramref name="account"/> (the key the app gave to <see cref="MatIdentitySignInResult.LinkRequired"/>) to <see cref="MatIdentityPerson.Subject"/>,
    /// so the next sign-in finds it by <c>sub</c>, writes it to the activity log and signs the user in like <see cref="IMatIdentityUsers.SignInAsync"/>. Check again that the
    /// account is still unlinked, active and has the person's address. Answer <see cref="MatIdentitySignInResult.Success"/>,
    /// <see cref="MatIdentitySignInResult.Refused"/>, or <see cref="MatIdentitySignInResult.LinkRequired"/> when the app wants the password after all (for example
    /// when the address of the local account was never confirmed in the app).
    /// </summary>
    Task<MatIdentitySignInResult> LinkVerifiedAsync(string account, MatIdentityPerson person, HttpContext http, CancellationToken ct);
}

/// <summary>
/// Optional (1.4.0): the app ends its sessions when MatIdentity says a person signed out (OpenID Connect Back-Channel Logout,
/// <c>POST /signout-backchannel</c>, <see cref="MatIdentityLogoutToken"/>). Implement it on the class of <see cref="IMatIdentityUsers"/>
/// (<c>AddMatIdentitySignIn</c> registers it then) or register it yourself. Without it the endpoint answers <c>501</c> and a local session lasts until it expires.
/// </summary>
public interface IMatIdentitySessions
{
    /// <summary>
    /// Called once the logout token has been checked. <paramref name="sessionId"/> set: end the local session(s) started with that <c>sid</c>
    /// (<see cref="MatIdentityPerson.SessionId"/>); an app that keeps no sid ends every session of <paramref name="subject"/> instead. Only
    /// <paramref name="subject"/> (the person was signed out everywhere): end every session of the local user linked to it. A subject or sid the app
    /// does not know is no error (there is nothing to end). An exception answers <c>400</c>, and MatIdentity tries once more.
    /// </summary>
    Task EndSessionsAsync(string? subject, string? sessionId, CancellationToken ct);
}

/// <summary>How the sign-in through MatIdentity fits into the app: its cookie scheme and its pages.</summary>
public sealed class MatIdentitySignInOptions
{
    /// <summary>The app's own cookie scheme: the OpenID Connect handler needs a scheme that can sign in (the app signs in itself in <see cref="IMatIdentityUsers"/>).</summary>
    public string CookieScheme { get; set; } = CookieAuthenticationDefaults.AuthenticationScheme;

    /// <summary>
    /// The app's sign-in page (with <c>?local=1</c> the local form, with <c>?signedOut=1</c> no automatic sign-in, <c>?ssoError=1</c> a message,
    /// <c>?link=1</c> the text of a <see cref="MatIdentityPendingLink"/>: sign in once with the password of the account to link it, or cancel).
    /// </summary>
    public string LoginPath { get; set; } = "/Account/Login";

    /// <summary>Where the browser lands after the sign-out at MatIdentity; default: the sign-in page with <c>?signedOut=1</c>.</summary>
    public string? SignedOutRedirect { get; set; }

    /// <summary>Where a failed sign-in at MatIdentity ends; default: the local form with <c>?local=1&amp;ssoError=1</c>.</summary>
    public string? FailedRedirect { get; set; }

    /// <summary>Where a person ends whose account has to be linked first (<see cref="MatIdentitySignInResult.LinkRequired"/>); default: the local form with <c>?local=1&amp;link=1</c>.</summary>
    public string? LinkRedirect { get; set; }

    /// <summary>
    /// 2.6.0: where a person ends whose account would have to be linked by an address MatIdentity has not confirmed (<see cref="MatIdentityPerson.EmailVerified"/>);
    /// default: the local form with <c>?local=1&amp;ssoError=1&amp;unverified=1</c> (a page that knows only <c>ssoError</c> shows its message for a failed sign-in).
    /// </summary>
    public string? UnverifiedRedirect { get; set; }

    /// <summary>Where a person ends whom <see cref="IMatIdentityUsers"/> refused.</summary>
    public string AccessDeniedPath { get; set; } = "/AccessDenied";

    /// <summary>The path of the back-channel logout (<c>POST</c>, form field <c>logout_token</c>; mapped by <c>MapMatPlatform</c> when MatIdentity is on).</summary>
    public string BackchannelLogoutPath { get; set; } = MatIdentitySignIn.BackchannelLogoutPath;

    /// <summary>How old a logout token may be (its <c>iat</c>); its <c>jti</c> is remembered against a replay for as long (plus the clock skew).</summary>
    public TimeSpan LogoutTokenMaxAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The claim that carries the role of the person in this app.</summary>
    public string RoleClaim { get; set; } = "role";

    /// <summary>The scopes asked for.</summary>
    public IList<string> Scopes { get; } = ["openid", "profile", "email", "roles", "offline_access"];

    /// <summary>
    /// Behind a TLS-terminating proxy (Matcad) the scheme of a request comes from <c>X-Forwarded-Proto</c> (<see cref="MatForwardedProto"/>): only the
    /// scheme, never the client address or the host. Default on; off when the app's own ForwardedHeaders policy must be the only one.
    /// </summary>
    public bool TrustForwardedProto { get; set; } = true;

    /// <summary>Set by <c>AddMatIdentitySignIn</c>: MatIdentity is on, and the client id the logout tokens are for.</summary>
    internal bool IdentityEnabled { get; set; }

    internal string ClientId { get; set; } = string.Empty;

    /// <summary>The back-channel logout is mapped already (<c>MapMatIdentityBackchannelLogout</c> maps it once).</summary>
    internal bool BackchannelLogoutMapped { get; set; }

    internal string SignedOutTarget =>SignedOutRedirect ?? LoginPath + "?signedOut=1";

    internal string FailedTarget => FailedRedirect ?? LoginPath + "?local=1&ssoError=1";

    internal string LinkTarget => LinkRedirect ?? LoginPath + "?local=1&link=1";

    internal string UnverifiedTarget => UnverifiedRedirect ?? LoginPath + "?local=1&ssoError=1&unverified=1";
}

/// <summary>
/// The sign-in through MatIdentity (MatDesign docs/PLATFORM.md, "Sign-in with MatIdentity"), on only when <c>MATIDENTITY_AUTHORITY</c> is set:
/// OpenID Connect with the authorization code and PKCE for people (scheme <see cref="Scheme"/>; challenge it from the sign-in page unless
/// <c>?local=1</c>), and the JWT bearer scheme <see cref="MatApiAccess.BearerScheme"/> for the tokens of other apps on the protected part of <c>/api</c>.
/// The person is handed to the app's <see cref="IMatIdentityUsers"/>, which signs the local user in with the app's own cookie.
/// </summary>
public static class MatIdentitySignIn
{
    /// <summary>The OpenID Connect scheme.</summary>
    public const string Scheme = "MatIdentity";

    public const string CallbackPath = "/signin-oidc";

    public const string SignedOutCallbackPath = "/signout-callback-oidc";

    /// <summary>The default path of the back-channel logout (<see cref="MatIdentitySignInOptions.BackchannelLogoutPath"/>).</summary>
    public const string BackchannelLogoutPath = "/signout-backchannel";

    private const string IdTokenHintProperty = "matplatform:id_token_hint";

    /// <summary>Where the ID token of the current callback is kept between token validation and the local sign-in.</summary>
    private const string IdTokenItem = "matplatform:id-token";

    /// <summary>
    /// Adds the sign-in through MatIdentity when <paramref name="settings"/> name it (nothing changes otherwise) and registers
    /// <typeparamref name="TUsers"/> as the app's <see cref="IMatIdentityUsers"/>.
    /// </summary>
    public static AuthenticationBuilder AddMatIdentitySignIn<TUsers>(this AuthenticationBuilder builder, MatPlatformSettings settings, Action<MatIdentitySignInOptions>? configure = null)
        where TUsers : class, IMatIdentityUsers
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(settings);

        var signIn = new MatIdentitySignInOptions();
        configure?.Invoke(signIn);
        signIn.IdentityEnabled = settings.IdentityEnabled;
        signIn.ClientId = settings.ClientId;
        builder.Services.AddSingleton(signIn);
        // The pending link (MatIdentityPendingLink) is protected with the app's keys.
        builder.Services.AddDataProtection();
        builder.Services.AddScoped<IMatIdentityUsers, TUsers>();
        if (typeof(IMatIdentitySessions).IsAssignableFrom(typeof(TUsers)))
        {
            // The same class ends the sessions; an app that registered its own IMatIdentitySessions keeps it.
            builder.Services.TryAddScoped(sp => (IMatIdentitySessions)sp.GetRequiredService<IMatIdentityUsers>());
        }

        if (typeof(IMatIdentityAccountLinks).IsAssignableFrom(typeof(TUsers)))
        {
            // 2.6.0: the same class links an account whose address MatIdentity confirmed; an app that registered its own keeps it.
            builder.Services.TryAddScoped(sp => (IMatIdentityAccountLinks)sp.GetRequiredService<IMatIdentityUsers>());
        }

        builder.Services.TryAddSingleton<MatIdentityLogoutReplayCache>();

        if (!settings.IdentityEnabled)
        {
            return builder;
        }

        if (signIn.TrustForwardedProto)
        {
            // Behind Matcad the app speaks http: without the browser's scheme the redirect_uri is http and the correlation cookies are not Secure.
            builder.Services.AddTransient<IStartupFilter, MatForwardedProtoStartupFilter>();
        }

        var authority = new Uri(settings.Authority!);
        // http only for a MatIdentity on http (development); a public one is https and must stay so.
        var requireHttps = !string.Equals(authority.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        builder.AddOpenIdConnect(Scheme, "MatIdentity", options =>
        {
            options.Authority = settings.Authority;
            options.ClientId = settings.ClientId;
            options.ClientSecret = settings.ClientSecret;
            options.RequireHttpsMetadata = requireHttps;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.SaveTokens = false;
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = false;
            options.CallbackPath = CallbackPath;
            options.SignedOutCallbackPath = SignedOutCallbackPath;
            options.SignedOutRedirectUri = signIn.SignedOutTarget;
            // The ticket is never stored by this handler (OnTicketReceived signs in through the app instead), but it needs a
            // scheme that can sign in; the sign-out reads the ID token (id_token_hint) from the app's session.
            options.SignInScheme = signIn.CookieScheme;
            options.SignOutScheme = signIn.CookieScheme;

            options.Scope.Clear();
            foreach (var scope in signIn.Scopes)
            {
                options.Scope.Add(scope);
            }

            options.TokenValidationParameters.NameClaimType = "name";
            options.TokenValidationParameters.RoleClaimType = signIn.RoleClaim;

            if (!requireHttps)
            {
                // A development MatIdentity on http: the correlation and nonce cookies cannot be "Secure; SameSite=None" there.
                options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                options.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.NonceCookie.SameSite = SameSiteMode.Lax;
            }

            if (Backchannel(settings) is { } handler)
            {
                options.BackchannelHttpHandler = handler;
            }

            // SaveTokens is off; only the ID token is kept (by the app, with its session), as the id_token_hint of the sign-out.
            options.Events.OnTokenValidated = context =>
            {
                context.HttpContext.Items[IdTokenItem] = context.TokenEndpointResponse?.IdToken ?? context.ProtocolMessage?.IdToken;
                return Task.CompletedTask;
            };
            options.Events.OnTicketReceived = context => SignInLocallyAsync(context, signIn);
            options.Events.OnRedirectToIdentityProviderForSignOut = context =>
            {
                // The session cookie is already gone at this point; the sign-out page hands the ID token over explicitly.
                if (context.Properties.Items.TryGetValue(IdTokenHintProperty, out var hint) && !string.IsNullOrEmpty(hint))
                {
                    context.ProtocolMessage.IdTokenHint = hint;
                }

                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                Logger(context.HttpContext).LogWarning(context.Failure, "Sign-in through MatIdentity failed");
                context.HandleResponse();
                context.Response.Redirect(signIn.FailedTarget);
                return Task.CompletedTask;
            };
        });

        builder.AddJwtBearer(MatApiAccess.BearerScheme, options =>
        {
            options.Authority = settings.Authority;
            options.Audience = settings.ClientId;
            options.RequireHttpsMetadata = requireHttps;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.NameClaimType = "name";
            options.TokenValidationParameters.RoleClaimType = signIn.RoleClaim;

            if (Backchannel(settings) is { } handler)
            {
                options.BackchannelHttpHandler = handler;
            }
        });

        return builder;
    }

    /// <summary>
    /// The result of the sign-out page for a person who signed in through MatIdentity (call it after the local sign-out): ends the session at MatIdentity too
    /// (end-session endpoint, <c>id_token_hint</c>, back to <see cref="SignedOutCallbackPath"/> and then <see cref="MatIdentitySignInOptions.SignedOutRedirect"/>).
    /// </summary>
    public static SignOutResult SignOutAtIdentity(HttpContext http, string identityToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrEmpty(identityToken);

        var signIn = http.RequestServices.GetService<MatIdentitySignInOptions>() ?? new MatIdentitySignInOptions();
        var properties = new AuthenticationProperties { RedirectUri = signIn.SignedOutTarget };
        properties.Items[IdTokenHintProperty] = identityToken;
        return new SignOutResult([Scheme], properties);
    }

    /// <summary>
    /// Maps the back-channel logout (OpenID Connect Back-Channel Logout 1.0): <c>POST</c> <see cref="MatIdentitySignInOptions.BackchannelLogoutPath"/>
    /// with the form field <c>logout_token</c>, anonymous (MatIdentity calls it server to server), without anti-forgery. Only when the sign-in through
    /// MatIdentity is on (else nothing is mapped: 404); <c>MapMatPlatform</c> calls it, a second call maps nothing. The token is checked by
    /// <see cref="MatIdentityLogoutToken.ValidateAsync"/> and handed to the app's <see cref="IMatIdentitySessions"/>: <c>200</c>; a token that is not
    /// valid, or an app that failed to end the sessions: <c>400</c> (<c>{"error": "invalid_request", "error_description": ...}</c>); an app without
    /// <see cref="IMatIdentitySessions"/>: <c>501</c>. Every answer has <c>Cache-Control: no-store</c>. Returns null when nothing was mapped.
    /// </summary>
    public static IEndpointConventionBuilder? MapMatIdentityBackchannelLogout(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var signIn = app.ServiceProvider.GetService<MatIdentitySignInOptions>();
        if (signIn is null || !signIn.IdentityEnabled || signIn.BackchannelLogoutMapped)
        {
            return null;
        }

        signIn.BackchannelLogoutMapped = true;
        return app.MapPost(signIn.BackchannelLogoutPath, (Func<HttpContext, Task<IResult>>)BackchannelLogoutAsync).AllowAnonymous().DisableAntiforgery();
    }

    /// <summary>What <see cref="MapMatIdentityBackchannelLogout"/> answers.</summary>
    private static async Task<IResult> BackchannelLogoutAsync(HttpContext http)
    {
        var ct = http.RequestAborted;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";

        var sessions = http.RequestServices.GetService<IMatIdentitySessions>();
        if (sessions is null)
        {
            Logger(http).LogWarning("MatIdentity sent a back-channel logout, but the app does not implement IMatIdentitySessions");
            return Results.StatusCode(StatusCodes.Status501NotImplemented);
        }

        string? token = null;
        if (http.Request.HasFormContentType)
        {
            var form = await http.Request.ReadFormAsync(ct);
            token = form["logout_token"].ToString();
        }

        var signIn = http.RequestServices.GetRequiredService<MatIdentitySignInOptions>();
        var oidc = http.RequestServices.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Scheme);
        var replay = http.RequestServices.GetRequiredService<MatIdentityLogoutReplayCache>();
        var now = (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        var check = await MatIdentityLogoutToken.ValidateAsync(token, oidc, signIn.ClientId, signIn.LogoutTokenMaxAge, replay, now, ct);
        if (check.Token is not { } logout)
        {
            Logger(http).LogWarning("Back-channel logout refused: {Reason}", check.Error);
            return Invalid(check.Error!);
        }

        try
        {
            await sessions.EndSessionsAsync(logout.Subject, logout.SessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger(http).LogError(ex, "The app could not end the sessions of {Subject} (sid {SessionId})", logout.Subject, logout.SessionId);
            return Invalid("The sessions could not be ended.");
        }

        Logger(http).LogInformation("MatIdentity ended the sessions of {Subject} (sid {SessionId})", logout.Subject, logout.SessionId);
        return Results.Ok();

        static IResult Invalid(string description)
            => Results.Json(new Dictionary<string, string> { ["error"] = "invalid_request", ["error_description"] = description }, statusCode: StatusCodes.Status400BadRequest);
    }

    /// <summary>The rewriting handler for <c>MATIDENTITY_INTERNAL_URL</c>, or null without it.</summary>
    private static MatIdentityBackchannelHandler? Backchannel(MatPlatformSettings settings)
        => settings.InternalUrl is null
            ? null
            : new MatIdentityBackchannelHandler(new Uri(settings.Authority!), new Uri(settings.InternalUrl));

    /// <summary>MatIdentity has signed the person in: the app finds or creates the local user and signs it in.</summary>
    private static async Task SignInLocallyAsync(TicketReceivedContext context, MatIdentitySignInOptions signIn)
    {
        var http = context.HttpContext;
        var person = PersonFrom(context.Principal ?? new ClaimsPrincipal(), context.Properties?.GetTokenValue("id_token") ?? http.Items[IdTokenItem] as string, signIn.RoleClaim);

        var target = await CompleteSignInAsync(http, person, context.ReturnUri);
        context.HandleResponse();
        context.Response.Redirect(target);
    }

    /// <summary>
    /// The person as the claims of MatIdentity describe it (what the callback hands to <see cref="CompleteSignInAsync"/>): <c>sub</c>, <c>email</c>,
    /// <c>email_verified</c> (2.6.0, true only for <c>true</c>), <c>name</c>, <c>preferred_username</c>, the role, <c>sid</c>, and with a role the permissions and quotas.
    /// Public so that an app's tests can build the person from claims.
    /// </summary>
    public static MatIdentityPerson PersonFrom(ClaimsPrincipal principal, string? idToken, string roleClaim = "role")
    {
        ArgumentNullException.ThrowIfNull(principal);

        string? Claim(string type) => principal.FindFirst(type)?.Value;

        var role = Claim(roleClaim);
        return new MatIdentityPerson(Claim("sub") ?? string.Empty, Claim("email"), Claim("name"), Claim("preferred_username"), role, idToken, principal)
        {
            SessionId = Claim("sid"),
            EmailVerified = bool.TryParse(Claim("email_verified"), out var verified) && verified,
            // 2.4.0: only with a role does MatIdentity decide anything here; without one the app decides as before.
            Permissions = role is null ? null : MatAccessClaims.PermissionsOf(principal),
            Quotas = role is null ? new Dictionary<string, long?>() : MatAccessClaims.QuotasOf(principal),
        };
    }

    /// <summary>
    /// What the callback (<see cref="CallbackPath"/>) does once MatIdentity has signed the person in: hands the person to the app's
    /// <see cref="IMatIdentityUsers"/> and answers where the browser goes: <paramref name="returnUrl"/> (when local) or <c>/</c>, the access-denied page
    /// for a refusal, or the local sign-in (<c>?local=1&amp;link=1</c>) with a <see cref="MatIdentityPendingLink"/> stored when the app answered
    /// <see cref="MatIdentitySignInResult.LinkRequired"/>. Public so that an app's tests can run the whole sign-in without a MatIdentity.
    /// </summary>
    public static async Task<string> CompleteSignInAsync(HttpContext http, MatIdentityPerson person, string? returnUrl = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(person);

        var signIn = http.RequestServices.GetService<MatIdentitySignInOptions>() ?? new MatIdentitySignInOptions();
        // 2.4.0: what MatIdentity said about the person is kept first, so the app can ask MatAccess already while it signs the person in.
        if (http.RequestServices.GetService<MatAccess>() is { } access)
        {
            await access.RememberAsync(person, http.RequestAborted);
        }

        var result = await http.RequestServices.GetRequiredService<IMatIdentityUsers>().SignInAsync(person, http, http.RequestAborted);

        if (result.LinkAccount is not null && !person.EmailVerified)
        {
            // 2.6.0: an address MatIdentity has not confirmed links nothing, not even after a password: the person confirms it there first.
            MatIdentityPendingLink.Clear(http);
            Logger(http).LogWarning("{Subject} signed in through MatIdentity with an address it has not confirmed; the matching account is not linked", person.Subject);
            return signIn.UnverifiedTarget;
        }

        if (result.LinkAccount is { } verified && http.RequestServices.GetService<IMatIdentityAccountLinks>() is { } links)
        {
            // 2.6.0: a confirmed address: the app links the account and remembers the sub (or asks for the password after all).
            result = await links.LinkVerifiedAsync(verified, person, http, http.RequestAborted);
            if (result.Succeeded)
            {
                Logger(http).LogInformation("{Subject} signed in through MatIdentity; the account with the confirmed address was linked", person.Subject);
            }
        }

        if (result.LinkAccount is { } account)
        {
            // Not linked by the address alone: the person proves the account with its password first.
            MatIdentityPendingLink.Store(http, person, account);
            Logger(http).LogInformation("{Subject} signed in through MatIdentity; the matching account has to be linked by its password first", person.Subject);
            return signIn.LinkTarget;
        }

        // Whatever was pending in this browser is settled by this sign-in.
        MatIdentityPendingLink.Clear(http);

        if (!result.Succeeded)
        {
            Logger(http).LogWarning("Sign-in through MatIdentity refused for {Subject}: {Error}", person.Subject, result.Error);
            return signIn.AccessDeniedPath;
        }

        Logger(http).LogInformation("{Subject} signed in through MatIdentity", person.Subject);
        return !string.IsNullOrEmpty(returnUrl) && IsLocal(returnUrl) ? returnUrl : "/";
    }

    private static ILogger Logger(HttpContext http)
        => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MatIdentitySignIn));

    private static bool IsLocal(string url)
        => url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal);
}
