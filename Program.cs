using System.Runtime;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatBu.Api;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Platform;
using MatBu.Services;
using MatBu.Services.Desktop;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;
using MatPlatform;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;

GCSettings.LatencyMode = MemoryShare.CollectionFor(MemoryShare.Available);

// "repository …": reads a repository without starting MatBu (docs/REPOSITORY-FORMAT.md).
if (args is [RepositoryCommandLine.Command, .. var command])
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, pressed) =>
    {
        pressed.Cancel = true;
        stop.Cancel();
    };
    Environment.ExitCode = RepositoryCommandLine.RunAsync(command, Console.Out, Console.Error, stop.Token).GetAwaiter().GetResult();
    return;
}

// "time-machine-announce": makes the Time Machine server known in the network, in a container of its own (docker-compose.yml).
if (args is [TimeMachineAnnouncer.Command])
{
    using var stop = new CancellationTokenSource();
    using var ended = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, signal =>
    {
        signal.Cancel = true;
        stop.Cancel();
    });
    Environment.ExitCode = TimeMachineAnnouncer.RunAsync(Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? "/data", Console.Out, stop.Token).GetAwaiter().GetResult();
    return;
}

var builder = WebApplication.CreateBuilder(args);
var dataPath = Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? Path.Combine(builder.Environment.ContentRootPath, "data");
var dataProtectionKeysPath = Path.Combine(dataPath, "keys");
DurableFile.CreateFolder(dataProtectionKeysPath);
builder.Services.AddDataProtection().SetApplicationName("MatBu");
builder.Services.AddOptions<KeyManagementOptions>().Configure<ILogger<EncryptionKeys>>((options, logger) => options.XmlRepository = new EncryptionKeys(dataProtectionKeysPath, logger));
builder.Services.AddSingleton<PersistentStore>();
builder.Services.AddSingleton<MatBu.Controls.Toolkit>();
// The business layer checks the input; a non-nullable string is not "required" by itself (an empty field is a rule of the logic, with its own message).
builder.Services.AddRazorPages().AddMvcOptions(options => options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true);
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy(DesktopApi.StartRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
});
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    if (!string.Equals(Environment.GetEnvironmentVariable("MATBU_TRUST_FORWARD_HEADERS"), "true", StringComparison.OrdinalIgnoreCase)) return;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddHostedService<BackupScheduler>();
builder.Services.AddHostedService<DockerVolumeBackupWorker>();
builder.Services.AddSingleton<SmbClientService>();
builder.Services.AddSingleton<ProxmoxService>();
builder.Services.AddSingleton<ProxmoxBackupServerService>();
builder.Services.AddSingleton<ProxmoxNativeBackupService>();
builder.Services.AddSingleton<ObjectConnectivityTester>();
// Short reports; SecondaryConnectionWorker, which also sends blocks, sets the limits of its requests itself.
builder.Services.AddHttpClient("PrimaryConnection", client => client.Timeout = MatBuLine.SmallRequest).ConfigurePrimaryHttpMessageHandler(MatBuLine.CreateHandler).AddHttpMessageHandler<SendLimitHandler>();
builder.Services.AddHttpClient("Notifications", client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<SecondaryGatewayClient>();
builder.Services.AddSingleton<SecondaryCommandService>();
builder.Services.AddSingleton<ArchiveService>();
builder.Services.AddSingleton<SourceBrowserService>();
builder.Services.AddSingleton<GatewayTransferService>();
builder.Services.AddSingleton<IncrementalSourceService>();
builder.Services.AddSingleton<ReverseIncrementalRepositoryService>();
builder.Services.AddSingleton<BackupRetentionService>();
builder.Services.AddSingleton<RestoreArchiveService>();
builder.Services.AddSingleton<RestoreExecutionService>();
builder.Services.AddRepositories(dataPath);
builder.Services.AddHostedService(provider => provider.GetRequiredService<RepositoryCare>());
builder.Services.AddHostedService<SecondaryRepositoryWorker>();
builder.Services.AddSingleton(_ => new DesktopPairing());
builder.Services.AddSingleton<DesktopRuns>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<DesktopRuns>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<ProxmoxReceiverHost>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<ProxmoxAccessWorker>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<TimeMachineHost>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<TimeMachineAccessWorker>());
builder.Services.AddSingleton<BackupTaskExecutor>();
builder.Services.AddSingleton<DockerConsistencyService>();
builder.Services.AddHostedService<ConsistencyRecoveryWorker>();
builder.Services.AddHostedService<TransferCacheMaintenanceService>();
builder.Services.AddSingleton<NotificationSettingsStore>();
builder.Services.AddSingleton<TransferSettingsStore>();
builder.Services.AddSingleton<GeneralSettingsStore>();
// Mail through MatSMTP when Mattiverse provides it (MATSMTP_*, MatDesign docs/PLATFORM.md): all mail goes there and the SMTP settings are fixed.
var smtp = MatSmtpSettings.From(builder.Configuration);
builder.Services.AddSingleton(smtp);
builder.Services.AddSingleton<MailServer>();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddHostedService<NotificationDispatcher>();
builder.Services.AddHostedService<SecondaryConnectionWorker>();
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton<MatBuStatusService>();
builder.Services.AddSingleton<UserAccountService>();
// The business layer (Logic/): one context per request with the signed-in user; the static *Logic classes check the permissions.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped(Biz.ForRequest);

// The Mat platform contract (MatDesign docs/PLATFORM.md): /api, /api/health, /api/state, /api/configure, /api/actions with MAT_API_KEY,
// and the optional sign-in through MatIdentity (MATIDENTITY_*). The package MatPlatform (a copy in MatPlatform/) serves the endpoints;
// MatBuPlatform describes MatBu and supplies the values.
// The Connections area (Einstellungen → Verbindungen, <mat-connections />) keeps what an administrator entered by hand in /data/matplatform; only
// administrators see and change it (MatBu's own session, through Biz).
var platform = builder.AddMatPlatform<MatBuPlatform>(o => MatBuPlatform.Describe(o, smtp), options =>
{
    options.DataDirectory = dataPath;
    options.ConnectionsAccess = http => Task.FromResult(http.RequestServices.GetRequiredService<Biz>().IsAdmin);
});
var authentication = builder.Services.AddAuthentication();
if (platform.IdentityEnabled)
{
    // Only a scheme the OpenID Connect handler can sign in with; MatBuIdentityUsers signs the person in with MatBu's own session cookie.
    // Without MatIdentity no scheme is registered at all, so MatBu behaves exactly as before.
    authentication.AddCookie(MatBuPlatform.ExternalCookieScheme, options => options.Cookie.Name = "matbu_external");
}
authentication.AddMatIdentitySignIn<MatBuIdentityUsers>(platform, options =>
{
    options.CookieScheme = MatBuPlatform.ExternalCookieScheme;
    options.LoginPath = "/Login";
    options.AccessDeniedPath = "/Login?local=1&ssoError=1";
});

var app = builder.Build();
MatBuPlatform.SetAsideUnreadableFiles(dataPath, app.Logger);

// Every time on a page is shown in the zone of Settings → Allgemein (the zone of the schedule), not in the zone of the container.
AppTime.Use(app.Services.GetRequiredService<GeneralSettingsStore>().ResolveTimeZone);

// A developer machine (the image of docker-compose.local.yml, or Development) has the test account of every Mat app; release and nightly
// images never do.
if (app.Environment.IsDevelopment() || MatBuVersion.Channel == "local")
{
    app.Services.GetRequiredService<PersistentStore>().EnsureTestAccount();
    app.Logger.LogWarning("Local build: test account {UserName} / {Password} is available", PersistentStore.TestAccountUserName, PersistentStore.TestAccountPassword);
}

app.UseExceptionHandler();
app.UseForwardedHeaders();
if (app.Environment.IsProduction()) app.UseHsts();
// Proxmox hosts send their backups to the address of MatBu, through the same reverse proxy as everybody. The receiver checks their token itself.
app.MapWhen(http => ProxmoxReceiver.IsForReceiver(http.Request.Path), branch => branch.Run(http => http.RequestServices.GetRequiredService<ProxmoxReceiverHost>().HandleAsync(http)));
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<BizExceptionMiddleware>();
app.Use(async (context, next) =>
{
    // The endpoints of the platform contract check X-Api-Key or a MatIdentity token themselves (/api and /api/health are anonymous).
    if (IsPlatformPath(context.Request.Path))
    {
        await next();
        return;
    }

    if (context.Request.Path.StartsWithSegments("/api") &&
        // A computer has a token of its own, which its endpoints check themselves.
        !context.Request.Path.StartsWithSegments(DesktopApi.Path) &&
        !context.Request.Path.StartsWithSegments("/api/auth/login") &&
        !context.Request.Path.StartsWithSegments("/api/auth/me") &&
        !context.Request.Path.StartsWithSegments("/api/auth/logout"))
    {
        var store = context.RequestServices.GetRequiredService<PersistentStore>();
        var monitoringAccess = context.Request.Path.StartsWithSegments("/api/monitoring/health") && store.IsMonitoringTokenValid(context.Request.Headers["X-MatBu-Token"].FirstOrDefault());
        var gatewayAccess = context.Request.Path.StartsWithSegments("/api/gateway") && store.IsInstanceTokenValid(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault());
        var secondary = context.Request.Path.StartsWithSegments("/api/secondary") ? store.FindSecondary(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault()) : null;
        // The outer gate; the business layer checks the permission of each operation again.
        var user = store.FindSessionUser(context.Request.Cookies[UserAccountService.SessionCookie]);
        if (!monitoringAccess && !gatewayAccess && secondary is null && user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var isWrite = context.Request.Method is "POST" or "PUT" or "DELETE";
        if (context.Request.Path.StartsWithSegments("/api/users") && user?.Role != UserRole.Admin ||
            isWrite && (context.Request.Path.StartsWithSegments("/api/tasks") || context.Request.Path.StartsWithSegments("/api/objects")) && user?.Role == UserRole.User)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (secondary is not null) context.RequestServices.GetRequiredService<LineLimits>().Announce(context.Response, secondary.Id);
    }
    await next();
});

app.MapMonitoringApi();
app.MapGatewayApi();
app.MapRepositoryApi();
app.MapDesktopApi();
app.MapTaskApi();
app.MapTransferJobApi();
app.MapObjectApi();
app.MapAccountApi();
app.MapRazorPages();
app.MapMatPlatform();
app.Run();

static bool IsPlatformPath(PathString path) =>
    path.Equals("/api", StringComparison.OrdinalIgnoreCase) ||
    path.Equals("/api/", StringComparison.OrdinalIgnoreCase) ||
    MatPlatformEndpoints.Paths.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

public partial class Program;
