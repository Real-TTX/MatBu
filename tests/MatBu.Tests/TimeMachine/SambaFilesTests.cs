using MatBu.Services.TimeMachine;

namespace MatBu.Tests.TimeMachine;

/// <summary>What Samba is given to read.</summary>
public sealed class SambaFilesTests
{
    private readonly SambaFiles _files = new("/run/tm", "/data/time-machine/samba");
    private static readonly TimeMachineShare Lisa = new() { Id = 1, Name = "lisa", PasswordHash = new string('A', 32), Location = "/mnt/platte 1/", LimitBytes = 1_000_000_000 };

    [Fact]
    public void The_password_is_kept_as_Samba_compares_it() => Assert.Equal("8846F7EAEE8FB117AD06BDD830B7586C", SambaFiles.HashOf("password"));

    [Fact]
    public void Everybody_gets_the_same_share_with_a_folder_of_their_own()
    {
        var person = _files.Person(Lisa).Split('\n');

        Assert.Equal("[MatBu]", person[0]);
        Assert.Contains("path = /mnt/platte 1/MatBu/time-machine/lisa", person);
        Assert.Contains("valid users = tm-lisa", person);
        Assert.Contains("follow symlinks = no", person);
        Assert.Contains("dfree cache time = 0", person);
        Assert.Contains($"include = {_files.PeopleFolder}/%U.conf", _files.Configuration("MatBu Büro", 1445).Split('\n'));
        Assert.Contains("smb ports = 1445", _files.Configuration("MatBu Büro", 1445).Split('\n'));
    }

    [Fact]
    public void A_name_cannot_smuggle_anything_into_the_configuration() =>
        Assert.Contains("server string = MatBu a[x]path = /", _files.Configuration("MatBu a\n[x]\npath = /%", 445).Split('\n'));

    [Fact]
    public void Users_of_the_system_are_added_and_removed_without_touching_the_others()
    {
        const string system = "root:x:0:0:root:/root:/bin/bash\nlisa:x:1000:1000::/home/lisa:/bin/sh\n";
        var one = SambaFiles.SystemUsers(system, [Lisa]);
        Assert.Equal(system + "tm-lisa:x:100001:65534:MatBu Time Machine:/nonexistent:/usr/sbin/nologin\n", one);

        Assert.Equal(system + "tm-tom:x:100002:65534:MatBu Time Machine:/nonexistent:/usr/sbin/nologin\n", SambaFiles.SystemUsers(one, [Lisa with { Id = 2, Name = "tom" }]));
        Assert.Equal(system, SambaFiles.SystemUsers(one, []));
    }

    [Theory]
    [InlineData("50%", false)]
    [InlineData("a\"b", false)]
    [InlineData("a\nb", false)]
    [InlineData("Platte ä 1", true)]
    public void A_path_that_means_something_else_to_Samba_is_refused(string name, bool isUsable) => Assert.Equal(isUsable, SambaFiles.IsUsablePath(Path.Combine(Path.GetTempPath(), name)));

    [Theory]
    [InlineData(1000, 300, 5000, 700)]
    [InlineData(1000, 300, 200, 200)]
    [InlineData(1000, 1300, 5000, 0)]
    public void A_Mac_sees_its_limit_but_never_more_than_the_disk_has(long limit, long used, long disk, long expected) => Assert.Equal(expected, TimeMachineRules.FreeFor(limit, used, disk));

    [Theory]
    [InlineData(0.1, 500, 0, 10)]      // small backup: every time
    [InlineData(6, 500, 0, 60)]        // a tenth of the time
    [InlineData(60, 500, 0, 300)]      // but not older than five minutes
    [InlineData(60, 500, -20, 300)]    // still far away from the limit
    [InlineData(60, 500, -51, 60)]     // a good part of what is left has been written
    [InlineData(60, 0, 1, 60)]         // full, and the Mac has just made room
    [InlineData(6, 0, 0.05, 60)]       // full, and hardly anything has moved
    public void A_figure_is_counted_anew_the_sooner_the_more_it_matters(double tookSeconds, double leftGigabytes, double movedGigabytes, double expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), TimeMachineRules.FigureHolds(TimeSpan.FromSeconds(tookSeconds), TimeSpan.FromSeconds(10), (long)(leftGigabytes * 1e9), (long)(movedGigabytes * 1e9)));

    [Fact]
    public void The_sessions_are_read_from_the_answer_of_Samba()
    {
        const string answer = """
            {"timestamp": "2026-12-22T14:45:13+0000", "version": "4.19.5-Ubuntu", "sessions": {"25641629": {"session_id": "25641629", "server_id": {"pid": "23", "task_id": "0"}, "uid": 100001, "username": "tm-lisa"},
            "7": {"session_id": "7", "server_id": {"pid": "24", "task_id": "0"}, "uid": 100002, "username": "tm-tom"}},
            "tcons": {"268665748": {"service": "MatBu", "server_id": {"pid": "23"}, "session_id": "25641629"}, "1": {"service": "IPC$", "server_id": {"pid": "24"}, "session_id": "7"}}, "open_files": {}}
            """;

        Assert.Equal([new SambaSession(23, "tm-lisa", true), new SambaSession(24, "tm-tom", false)], SambaServer.ParseSessions(answer));
        Assert.Empty(SambaServer.ParseSessions("""{"timestamp": "2026-12-22T14:45:13+0000", "sessions": {}, "tcons": {}}"""));
    }

    [Fact]
    public void The_server_is_announced_with_its_name_and_port()
    {
        var service = TimeMachineAnnouncer.Service(new TimeMachineAnnouncement { Name = "MatBu Müller & Söhne " + new string('x', 80), Port = 1445 });

        Assert.Contains("<name>MatBu Müller &amp; Söhne xxx", service);
        Assert.Contains("<port>1445</port>", service);
        Assert.Contains("<txt-record>dk0=adVN=MatBu,adVF=0x82</txt-record>", service);
        Assert.StartsWith("<?xml", service);
        Assert.Contains("host-name=matbu-nas-buero\nuse-ipv4=yes\n", TimeMachineAnnouncer.Configuration("NAS_Buero.local", ["eth0", "eth1"]));
        Assert.Contains("allow-interfaces=eth0,eth1\n", TimeMachineAnnouncer.Configuration("nas", ["eth0", "eth1"]));
    }

    [Theory]
    [InlineData("eth0", true)]
    [InlineData("enp3s0", true)]
    [InlineData("br0", true)]
    [InlineData("vmbr0", true)]
    [InlineData("ovs_eth0", true)]
    [InlineData("lo", false)]
    [InlineData("docker0", false)]
    [InlineData("br-0123456789ab", false)]
    [InlineData("veth12ab", false)]
    public void Only_the_real_networks_hear_of_it(string name, bool isOuter) => Assert.Equal(isOuter, TimeMachineAnnouncer.IsOuterNetwork(name));
}
