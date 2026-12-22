using System.Net;
using System.Security.Cryptography;
using MatBu.Data;
using MatBu.Models;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace MatBu.Tests.Platform;

/// <summary>
/// The whole app in memory on its own empty data folder, in Development, without its background services (scheduler, workers, secondary
/// connection). <see cref="ApiKey"/> is <c>MAT_API_KEY</c> unless <c>withKey</c> is false; with an <c>authority</c> the sign-in through
/// MatIdentity is on, with a fixed OpenID configuration so no MatIdentity has to run (the tests look at the redirects only).
/// Program and the stores read their settings from environment variables, so the test classes run one after another (Usings.cs).
/// </summary>
public class MatBuFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key-0123456789";

    /// <summary>The key MatIdentity signs with in the tests (logout tokens); it is in the keys of the fixed OpenID configuration.</summary>
    public static readonly SigningCredentials IdentityCredentials = new(new RsaSecurityKey(RSA.Create(2048)) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256);

    private readonly string _data = Path.Combine(Path.GetTempPath(), "matbu-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string? _authority;

    /// <summary>The data folder; what a test puts there before it uses the site is what MatBu finds at its start.</summary>
    public string DataPath => _data;
    private readonly bool _reachable;

    public MatBuFactory()
        : this(withKey: true, authority: null)
    {
    }

    /// <summary>The <c>MATSMTP_*</c> variables of this factory (all unset unless a subclass names them).</summary>
    private readonly Dictionary<string, string?> _smtp = SmtpVariables.ToDictionary(name => name, _ => (string?)null);

    public static readonly string[] SmtpVariables =
    [
        MatSmtpSettings.HostVariable, MatSmtpSettings.PortVariable, MatSmtpSettings.UsernameVariable,
        MatSmtpSettings.PasswordVariable, MatSmtpSettings.FromVariable, MatSmtpSettings.TlsVariable,
    ];

    private readonly string? _adminPassword;

    protected MatBuFactory(bool withKey, string? authority, bool reachable = true, IReadOnlyDictionary<string, string>? smtp = null, string? adminPassword = null)
    {
        _adminPassword = adminPassword;
        Environment.SetEnvironmentVariable(PersistentStore.AdminPasswordVariable, adminPassword);
        _authority = authority;
        _reachable = reachable;
        foreach (var (name, value) in smtp ?? new Dictionary<string, string>())
        {
            _smtp[name] = value;
        }

        SetSmtpVariables();
        Directory.CreateDirectory(_data);
        Environment.SetEnvironmentVariable("MATBU_DATA_PATH", _data);
        // The receiver for Proxmox takes any free port.
        Environment.SetEnvironmentVariable("MATBU_PROXMOX_PORT", "0");
        Environment.SetEnvironmentVariable(MatPlatformSettings.ApiKeyVariable, withKey ? ApiKey : null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.AuthorityVariable, authority);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ClientIdVariable, null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ClientSecretVariable, authority is null ? null : "test-secret");
        Environment.SetEnvironmentVariable(MatPlatformSettings.InternalUrlVariable, null);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Program reads these before the host is built; set them again in case another factory changed them in between.
        Environment.SetEnvironmentVariable("MATBU_DATA_PATH", _data);
        Environment.SetEnvironmentVariable(PersistentStore.AdminPasswordVariable, _adminPassword);
        SetSmtpVariables();

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();

            if (_authority is not null && _reachable)
            {
                var configuration = new OpenIdConnectConfiguration
                {
                    Issuer = _authority,
                    AuthorizationEndpoint = _authority + "/connect/authorize",
                    TokenEndpoint = _authority + "/connect/token",
                    EndSessionEndpoint = _authority + "/connect/logout",
                };
                configuration.SigningKeys.Add(IdentityCredentials.Key);

                services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, options =>
                {
                    options.Configuration = configuration;
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
                services.PostConfigure<JwtBearerOptions>(MatApiAccess.BearerScheme, options =>
                {
                    options.Configuration = configuration;
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            }
        });
    }

    /// <summary>A client that keeps cookies and does not follow redirects (the tests look at each step).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>A browser that already has <paramref name="cookies"/> (for example a session created through a service).</summary>
    public HttpClient Browser(CookieContainer cookies)
    {
        _ = Server;
        return new HttpClient(new CookieContainerHandler(cookies) { InnerHandler = Server.CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
    }

    public HttpClient Api()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
        return client;
    }

    /// <summary>A browser signed in as the first administrator (admin/admin of a fresh installation).</summary>
    public async Task<HttpClient> AdminAsync()
    {
        var browser = Browser();
        var page = await (await browser.GetAsync("/Login?local=1")).Content.ReadAsStringAsync();
        var signedIn = await SignIn.PostLocalFormAsync(browser, "/Login?local=1", page);
        if (signedIn.StatusCode != HttpStatusCode.Redirect)
        {
            throw new InvalidOperationException($"The sign-in as admin failed: {(int)signedIn.StatusCode}");
        }

        return browser;
    }

    /// <summary>Changes the data of the app through its store.</summary>
    public void Update(Action<AppData> change) => Services.GetRequiredService<PersistentStore>().Update(change);

    private void SetSmtpVariables()
    {
        foreach (var (name, value) in _smtp)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        // The other tests build their stores without these.
        foreach (var variable in new[] { "MATBU_DATA_PATH", PersistentStore.AdminPasswordVariable, MatPlatformSettings.ApiKeyVariable, MatPlatformSettings.AuthorityVariable, MatPlatformSettings.ClientSecretVariable }.Concat(SmtpVariables))
        {
            Environment.SetEnvironmentVariable(variable, null);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_data, recursive: true);
        }
        catch (IOException)
        {
            // SQLite may still hold the file for a moment; the temp folder is cleaned by the system later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Without <c>MAT_API_KEY</c>: the protected endpoints answer 401 to everyone.</summary>
public sealed class NoKeyFactory() : MatBuFactory(withKey: false, authority: null);

/// <summary>With <c>MATIDENTITY_AUTHORITY</c> (a MatIdentity that does not need to run).</summary>
public sealed class IdentityFactory() : MatBuFactory(withKey: true, authority: IdentityFactory.Authority)
{
    public const string Authority = "http://identity.test";
}

/// <summary>A headless install as Mattiverse does it: <c>MATBU_ADMIN_PASSWORD</c> and MatIdentity are set.</summary>
public sealed class HeadlessFactory() : MatBuFactory(withKey: true, authority: IdentityFactory.Authority, adminPassword: HeadlessFactory.Password)
{
    public const string Password = "Generated-0123456789";
}

/// <summary>With <c>MATIDENTITY_AUTHORITY</c> pointing at an address where nothing answers (MatIdentity is down).</summary>
public sealed class UnreachableIdentityFactory() : MatBuFactory(withKey: true, authority: "http://127.0.0.1:9", reachable: false);

/// <summary>With the <c>MATSMTP_*</c> variables Mattiverse writes when MatSMTP is installed: all mail through MatSMTP, the SMTP settings fixed.</summary>
public sealed class MatSmtpFactory() : MatBuFactory(withKey: true, authority: null, smtp: Variables)
{
    public const string Host = "matsmtp.test";
    public const string Password = "relay-s3cret-0123";
    public const string From = "matbu@mail.example.com";

    public static readonly IReadOnlyDictionary<string, string> Variables = new Dictionary<string, string>
    {
        [MatSmtpSettings.HostVariable] = Host,
        [MatSmtpSettings.PortVariable] = "2025",
        [MatSmtpSettings.UsernameVariable] = "matbu",
        [MatSmtpSettings.PasswordVariable] = Password,
        [MatSmtpSettings.FromVariable] = From,
        [MatSmtpSettings.TlsVariable] = "starttls",
    };
}

/// <summary>An installation with one backup job, a successful run two hours ago and a failed run one hour ago.</summary>
public sealed class SeededFactory : MatBuFactory
{
    public const long StoredBytes = 123_456_789;

    public static readonly DateTimeOffset SucceededAt = DateTimeOffset.UtcNow.AddHours(-2);

    public static readonly DateTimeOffset NextRun = DateTimeOffset.UtcNow.AddHours(5);

    private readonly object _gate = new();
    private bool _seeded;

    /// <summary>Seeds once, before the first request of a test.</summary>
    public SeededFactory EnsureSeeded()
    {
        lock (_gate)
        {
            if (_seeded) return this;
            Update(data =>
            {
                var now = DateTimeOffset.UtcNow;
                data.Objects.Add(new BackupObject { Id = 101, Name = "Daten", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Source, Location = "/source", Status = ObjectStatus.Healthy, InstanceId = 1, CreateDate = now, UpdateDate = now });
                data.Objects.Add(new BackupObject { Id = 102, Name = "Archiv", Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = "/archive", Status = ObjectStatus.Warning, LastTestDate = now, InstanceId = 1, CreateDate = now, UpdateDate = now });
                data.Tasks.Add(new BackupTask { Id = 201, Token = "task-201", Name = "Nachtsicherung", SourceId = 101, TargetId = 102, Enabled = true, State = "Bereit", NextRunDate = NextRun, CreateDate = now, UpdateDate = now });
                data.Tasks.Add(new BackupTask { Id = 202, Token = "task-202", Name = "Alt", SourceId = 101, TargetId = 102, Enabled = false, State = "Deaktiviert", CreateDate = now, UpdateDate = now });
                data.TransferJobs.Add(new TransferJob { Id = 301, TaskId = 201, TaskToken = "task-201", TaskName = "Nachtsicherung", State = "Completed", SourceObjectKind = "LocalFolder", ResolvedDestination = "/archive/1.tar", SourceBytes = StoredBytes, CreateDate = SucceededAt.AddMinutes(-5), UpdateDate = SucceededAt });
                data.TransferJobs.Add(new TransferJob { Id = 302, TaskId = 201, TaskToken = "task-201", TaskName = "Nachtsicherung", State = "Fehler", SourceObjectKind = "LocalFolder", Error = "Ziel nicht erreichbar", CreateDate = now.AddHours(-1).AddMinutes(-5), UpdateDate = now.AddHours(-1) });
            });
            _seeded = true;
            return this;
        }
    }
}
