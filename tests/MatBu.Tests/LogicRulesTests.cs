using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace MatBu.Tests;

/// <summary>The business layer checks the permission and the rules itself, whatever page or endpoint calls it.</summary>
public sealed class LogicRulesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "matbu-logic-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PersistentStore _store;
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly AppUser _admin;
    private readonly AppUser _operator;
    private readonly AppUser _reader;

    public LogicRulesTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("MATBU_DATA_PATH", null);
        _store = new PersistentStore(new TestHostEnvironment(_directory));
        _store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            data.Users.Add(new AppUser { Id = 2, UserName = "operator", Role = UserRole.Operator, PasswordHash = PersistentStore.HashPassword("x"), CreateDate = now, UpdateDate = now });
            data.Users.Add(new AppUser { Id = 3, UserName = "reader", Role = UserRole.User, PasswordHash = PersistentStore.HashPassword("x"), CreateDate = now, UpdateDate = now });
        });
        var users = _store.Read().Users;
        _admin = users.Single(user => user.Role == UserRole.Admin);
        _operator = users.Single(user => user.Id == 2);
        _reader = users.Single(user => user.Id == 3);
    }

    private Biz As(AppUser? user) => new(_store, user, _services);

    private static BackupObjectInput Folder(string name, string location, ObjectDirection direction = ObjectDirection.Both) =>
        new(name, ObjectKind.LocalFolder, direction, location, "", 1, null, null);

    [Fact]
    public void WithoutSessionNothingIsRead()
    {
        Assert.Throws<SignInRequiredException>(() => BackupObjectLogic.List(As(null)));
        Assert.Throws<SignInRequiredException>(() => JobLabelLogic.List(As(null)));
    }

    [Fact]
    public void TheRoleUserNeitherSeesNorChangesObjects()
    {
        Assert.Throws<ForbiddenException>(() => BackupObjectLogic.List(As(_reader)));
        Assert.Throws<ForbiddenException>(() => InstanceLogic.List(As(_reader)));
        Assert.Throws<ForbiddenException>(() => JobLabelLogic.List(As(_reader)));
        Assert.Throws<ForbiddenException>(() => BackupObjectLogic.Save(As(_reader), null, Folder("Quelle", "/tmp/a")));
        Assert.Throws<ForbiddenException>(() => JobLabelLogic.Save(As(_reader), null, "Kunde", "#0b7f8a"));
        Assert.Throws<ForbiddenException>(() => InstanceLogic.Save(As(_reader), null, "Standort B", "https://backup.example.de", true));
    }

    [Fact]
    public void OnlyAdministratorsManageUsersAndSettings()
    {
        Assert.Throws<ForbiddenException>(() => UserLogic.List(As(_operator)));
        Assert.Throws<ForbiddenException>(() => UserLogic.Save(As(_operator), null, "neu", UserRole.Admin, "geheim"));
        Assert.Throws<ForbiddenException>(() => SettingsLogic.MonitoringToken(As(_operator)));
        Assert.Equal(3, UserLogic.List(As(_admin)).Count);
    }

    [Fact]
    public void TheLastAdministratorKeepsTheRoleAndStays()
    {
        var demote = Assert.Throws<BizException>(() => UserLogic.Save(As(_admin), _admin.Id, _admin.UserName, UserRole.User, null));
        Assert.Equal("Role", demote.Field);
        Assert.Throws<BizException>(() => UserLogic.Delete(As(_admin), _admin.Id));
    }

    [Fact]
    public void ANewUserNeedsAPasswordAndAFreeName()
    {
        Assert.Equal("Password", Assert.Throws<BizException>(() => UserLogic.Save(As(_admin), null, "neu", UserRole.User, "")).Field);
        Assert.Equal("UserName", Assert.Throws<BizException>(() => UserLogic.Save(As(_admin), null, "OPERATOR", UserRole.User, "geheim")).Field);
    }

    [Fact]
    public void ChangesRecordWhoMadeThem()
    {
        var id = BackupObjectLogic.Save(As(_operator), null, Folder("Quelle", "/tmp/a"));
        var saved = _store.Read().Objects.Single(item => item.Id == id);
        Assert.Equal(_operator.Id, saved.CreateUserId);
        Assert.Equal(_operator.Id, saved.UpdateUserId);
        Assert.Equal(ObjectStatus.Warning, saved.Status);
    }

    [Fact]
    public void AnSmbObjectNeedsServerAndShare()
    {
        var input = new BackupObjectInput("NAS", ObjectKind.Smb, ObjectDirection.Target, "nur-ein-name", "", 1, null, null);
        Assert.Equal("Input.Location", Assert.Throws<BizException>(() => BackupObjectLogic.Save(As(_admin), null, input)).Field);
    }

    [Fact]
    public void AnObjectAJobUsesIsNotDeleted()
    {
        var source = BackupObjectLogic.Save(As(_admin), null, Folder("Quelle", "/tmp/a", ObjectDirection.Source));
        var target = BackupObjectLogic.Save(As(_admin), null, Folder("Ziel", "/tmp/b", ObjectDirection.Target));
        _store.Update(data => data.Tasks.Add(new BackupTask { Id = _store.NextId(data.Tasks.Select(task => task.Id)), Name = "Job", SourceId = source, TargetId = target, CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow }));

        Assert.Throws<BizException>(() => BackupObjectLogic.Delete(As(_admin), source));
        Assert.Contains(_store.Read().Objects, item => item.Id == source);
    }

    [Fact]
    public void TheLocalPrimaryIsNotDeleted()
    {
        Assert.Throws<BizException>(() => InstanceLogic.Delete(As(_admin), InstanceLogic.PrimaryId));
    }

    [Fact]
    public void ATagInUseIsNotDeleted()
    {
        var label = JobLabelLogic.Save(As(_operator), null, "Kunde Müller", "#123456");
        _store.Update(data => data.BackupTaskLabels.Add(new BackupTaskLabel { Id = _store.NextId(data.BackupTaskLabels.Select(item => item.Id)), BackupTaskId = 99, JobLabelId = label, CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow }));
        Assert.Throws<BizException>(() => JobLabelLogic.Delete(As(_operator), label));
    }

    [Fact]
    public void TheTimeZonesAreIanaIdsOnEverySystem()
    {
        var zones = SettingsLogic.TimeZones(As(_admin));
        Assert.Contains(zones, zone => zone.Id == "Europe/Berlin");
        Assert.DoesNotContain(zones, zone => zone.Id == "W. Europe Standard Time");
        Assert.Equal(zones.Count, zones.Select(zone => zone.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void TheTestAccountIsAnAdministratorAndAddedOnce()
    {
        _store.EnsureTestAccount();
        _store.EnsureTestAccount();

        var accounts = _store.Read().Users.Where(user => user.UserName == PersistentStore.TestAccountUserName).ToList();
        var account = Assert.Single(accounts);
        Assert.Equal(UserRole.Admin, account.Role);
        Assert.True(PersistentStore.VerifyPassword(PersistentStore.TestAccountPassword, account.PasswordHash));
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }
}
