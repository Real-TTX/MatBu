using System.Net;
using MatBu.Data;
using MatBu.Models;
using MatBu.Platform;
using MatBu.Services;
using MatBu.Tests.Engine;
using MatBu.Tests.Platform;
using MatPlatform;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests;

/// <summary>What MatBu does with the files a power failure left empty: it starts, says what is lost, and the next save makes it whole again.</summary>
public sealed class UnreadableFilesTests
{
    [Fact]
    public async Task Without_its_only_key_MatBu_starts_and_says_which_passwords_to_enter_again()
    {
        using var site = new MatBuFactory();
        var before = new PersistentStore(new Folder(site.DataPath));
        before.Update(data =>
        {
            data.Objects.Add(new BackupObject { Id = 5, InstanceId = 1, Name = "NAS Büro", Kind = ObjectKind.Smb, Location = @"\\nas\backup" });
            before.SetSmbCredential(data, 5, "backup", "geheim");
        });
        var keys = Path.Combine(site.DataPath, "keys");
        Assert.NotEmpty(Directory.GetFiles(keys, "*.xml"));
        foreach (var key in Directory.GetFiles(keys)) File.WriteAllBytes(key, []);

        var signIn = await (await site.Browser().GetAsync("/Login")).Content.ReadAsStringAsync();
        Assert.Contains("id=\"login-lost-secrets\"", signIn);
        Assert.DoesNotContain("NAS B", signIn);
        var browser = await site.AdminAsync();
        Assert.Contains("Bitte neu eingeben: NAS B", await browser.GetStringAsync("/"));

        site.Update(data => site.Services.GetRequiredService<PersistentStore>().SetSmbCredential(data, 5, "backup", "neu"));
        Assert.DoesNotContain("nicht mehr lesbar", await browser.GetStringAsync("/"));
        Assert.DoesNotContain("login-lost-secrets", await (await site.Browser().GetAsync("/Login")).Content.ReadAsStringAsync());
        Assert.NotEmpty(Directory.GetFiles(keys, "*.unreadable"));
    }

    [Fact]
    public void An_unreadable_key_steps_aside_and_the_others_go_on_working()
    {
        using var folder = new Folder();
        var store = folder.Open();
        store.Update(data => store.SetSmbCredential(data, 5, "backup", "geheim"));
        var broken = Path.Combine(folder.Keys, "key-broken.xml");
        File.WriteAllBytes(broken, new byte[900]);

        Assert.Equal(("backup", "geheim"), folder.Open().GetSmbCredential(5));
        Assert.False(File.Exists(broken));
        Assert.Equal(new byte[900], File.ReadAllBytes(broken + ".unreadable"));

        // The next one does not replace it.
        File.WriteAllBytes(broken, []);
        Assert.Equal(("backup", "geheim"), folder.Open().GetSmbCredential(5));
        Assert.Empty(File.ReadAllBytes(broken + ".unreadable-2"));
    }

    [Fact]
    public void A_key_is_on_the_disk_before_something_is_encrypted_with_it()
    {
        using var folder = new Folder();
        using var disk = new DiskLog();
        var store = folder.Open();
        store.Update(data => store.SetSmbCredential(data, 5, "backup", "geheim"));

        var key = Assert.Single(Directory.GetFiles(folder.Keys));
        disk.AssertDurable(key);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
        // An earlier version of MatBu reads it as its own, and the other way round.
        var elements = new FileSystemXmlRepository(new DirectoryInfo(folder.Keys), NullLoggerFactory.Instance).GetAllElements();
        Assert.Equal(Path.GetFileNameWithoutExtension(key), "key-" + Assert.Single(elements).Attribute("id")!.Value);
        Assert.Equal("x", DataProtectionProvider.Create(new DirectoryInfo(folder.Keys)).CreateProtector("a").Unprotect(
            DataProtectionProvider.Create(new DirectoryInfo(folder.Keys)).CreateProtector("a").Protect("x")));
        Assert.Single(Directory.GetFiles(folder.Keys));
    }

    [Fact]
    public void A_command_whose_key_is_lost_does_not_hold_up_the_others()
    {
        using var folder = new Folder();
        var payload = folder.Open().ProtectSecondaryCommandPayload("{\"a\":1}");
        foreach (var key in Directory.GetFiles(folder.Keys)) File.WriteAllBytes(key, []);

        Assert.Equal("", folder.Open().UnprotectSecondaryCommandPayload(payload));
    }

    [Fact]
    public void An_empty_monitoring_token_is_no_token()
    {
        using var folder = new Folder();
        var path = Path.Combine(folder.ContentRootPath, "monitoring.token");
        File.WriteAllBytes(path, new byte[43]);
        using var disk = new DiskLog();

        var token = folder.Open().GetMonitoringToken();

        Assert.Equal(43, token.Trim('\0').Length);
        Assert.Equal(token, folder.Open().GetMonitoringToken());
        disk.AssertDurable(path);
    }

    [Theory]
    [InlineData("General", "general-settings.json", "Save", "Input.TimeZoneId=Europe/Berlin")]
    [InlineData("Transfer", "transfer-settings.json", "Reset", "")]
    [InlineData("Notifications", "notifications.json", "Save", "Input.WebhookEnabled=true&Input.WebhookUrl=https://hooks.example.com/a")]
    public async Task Unreadable_settings_are_the_defaults_until_somebody_saves_them(string page, string file, string handler, string form)
    {
        using var site = new MatBuFactory();
        var path = Path.Combine(site.DataPath, file);
        await File.WriteAllTextAsync(path, "");
        var browser = await site.AdminAsync();
        var html = await browser.GetStringAsync($"/Settings/{page}");
        Assert.Contains("waren nicht lesbar", html);
        Assert.Contains("waren nicht lesbar", await browser.GetStringAsync("/"));

        using var disk = new DiskLog();
        var fields = form.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split('=', 2)).ToDictionary(item => item[0], item => item[1]);
        fields["__RequestVerificationToken"] = SignIn.AntiforgeryToken(html);
        var saved = await browser.PostAsync($"/Settings/{page}?handler={handler}", new FormUrlEncodedContent(fields));

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.DoesNotContain("waren nicht lesbar", await saved.Content.ReadAsStringAsync());
        Assert.StartsWith("{", await File.ReadAllTextAsync(path));
        disk.AssertDurable(path);
        Assert.DoesNotContain("waren nicht lesbar", await browser.GetStringAsync("/"));
    }

    [Fact]
    public async Task A_mail_password_without_its_key_has_to_be_entered_again()
    {
        using var site = new MatBuFactory();
        var settings = site.Services.GetRequiredService<NotificationSettingsStore>();
        settings.Save(new NotificationSettings { SmtpHost = "mail.example.com", SmtpUsername = "backup", SmtpPassword = "geheim" });
        var path = Path.Combine(site.DataPath, "notifications.json");
        var stored = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        stored["protectedSmtpPassword"] = "lost";
        await File.WriteAllTextAsync(path, stored.ToJsonString());

        var browser = await site.AdminAsync();
        Assert.Contains("Das SMTP-Passwort ist nicht mehr lesbar", await browser.GetStringAsync("/Settings/Notifications"));
        Assert.Equal("mail.example.com", settings.Read().SmtpHost);

        settings.Save(new NotificationSettings { SmtpHost = "mail.example.com", SmtpUsername = "backup", SmtpPassword = "neu" });
        Assert.DoesNotContain("nicht mehr lesbar", await browser.GetStringAsync("/Settings/Notifications"));
    }

    [Fact]
    public async Task Connections_that_cannot_be_looked_at_do_not_end_the_start()
    {
        using var site = new MatBuFactory();
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(site.DataPath, "matplatform")).FullName, "bindings.json");
        await File.WriteAllTextAsync(path, "{}");
        // Like a disk that does not answer, or the other container of the installation, which moves the same file at the same moment.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        MatBuPlatform.SetAsideUnreadableFiles(site.DataPath, NullLogger.Instance);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Connections_that_cannot_be_read_can_be_set_up_again()
    {
        using var site = new MatBuFactory();
        var folder = Directory.CreateDirectory(Path.Combine(site.DataPath, "matplatform")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "bindings.json"), "");
        await File.WriteAllTextAsync(Path.Combine(folder, "people.json"), "[{\"subject\":");

        var browser = await site.AdminAsync();
        Assert.Contains("Die Verbindungen waren nicht lesbar", await browser.GetStringAsync("/Settings/Connections"));
        Assert.Equal(["bindings.json.unreadable", "people.json.unreadable"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());

        await site.Services.GetRequiredService<MatBindingStore>().ClearUsedAsync("mail");
        Assert.DoesNotContain("nicht lesbar", await browser.GetStringAsync("/Settings/Connections"));
    }

    /// <summary>A data folder of its own for a store without a site.</summary>
    private sealed class Folder : IHostEnvironment, IDisposable
    {
        private readonly bool _isOwn;

        public Folder(string? path = null)
        {
            _isOwn = path is null;
            ContentRootPath = path ?? Directory.CreateTempSubdirectory("matbu-files-").FullName;
        }

        public string Keys => Path.Combine(ContentRootPath, "keys");
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public PersistentStore Open()
        {
            Environment.SetEnvironmentVariable("MATBU_DATA_PATH", ContentRootPath);
            try { return new PersistentStore(this); }
            finally { Environment.SetEnvironmentVariable("MATBU_DATA_PATH", null); }
        }

        public void Dispose()
        {
            if (!_isOwn) return;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(ContentRootPath, recursive: true); } catch (IOException) { }
        }
    }
}
