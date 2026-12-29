using MatBu.Services.ProxmoxReceiver;
using Microsoft.AspNetCore.Http;

namespace MatBu.Tests.ProxmoxReceiver;

public sealed class ProxmoxAddressTests
{
    [Theory]
    [InlineData("https://matbu.example.de", "matbu.example.de", 443, true)]
    [InlineData(" HTTPS://matbu.example.de/ ", "matbu.example.de", 443, true)]
    [InlineData("https://matbu.example.de:8443", "matbu.example.de", 8443, true)]
    [InlineData("nas.lan", "nas.lan", 8017, false)]
    [InlineData("nas.lan:8007", "nas.lan", 8007, false)]
    [InlineData("nas.lan:443", "nas.lan", 443, false)]
    [InlineData("10.0.0.5:9000", "10.0.0.5", 9000, false)]
    [InlineData("[fd00::5]:9000", "fd00::5", 9000, false)]
    [InlineData("[fd00::5]", "fd00::5", 8017, false)]
    public void An_address_is_read(string text, string server, int port, bool isHttps) =>
        Assert.Equal(new ProxmoxAddress(server, port, isHttps), ProxmoxAddress.Parse(text, 8017));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("http://matbu.example.de")]
    [InlineData("https://matbu.example.de/pfad")]
    [InlineData("https://matbu.example.de?x=1")]
    [InlineData("https://anna:geheim@matbu.example.de")]
    [InlineData("nas.lan:0")]
    [InlineData("nas.lan:70000")]
    [InlineData("nas.lan; reboot")]
    [InlineData("$(reboot)")]
    public void Anything_else_is_none(string? text) => Assert.Null(ProxmoxAddress.Parse(text));

    [Fact]
    public void The_own_HTTPS_address_is_the_rule_and_the_setting_goes_first()
    {
        var host = new HostString("matbu.example.de");
        Assert.Equal(new ProxmoxAddress("nas.lan", 8007, false), ProxmoxAddress.Resolve("nas.lan", "https://a.example.de", true, host, 8007));
        Assert.Equal(new ProxmoxAddress("a.example.de", 443, true), ProxmoxAddress.Resolve("", "https://a.example.de", false, new HostString("nas.lan", 9293), 8007));
        Assert.Equal(new ProxmoxAddress("matbu.example.de", 443, true), ProxmoxAddress.Resolve(null, null, true, host, 8007));
        // Opened without HTTPS there is no proxy that could encrypt.
        Assert.Equal(new ProxmoxAddress("nas.lan", 8007, false), ProxmoxAddress.Resolve(null, "http://nas.lan:9293", false, new HostString("nas.lan", 9293), 8007));
    }

    [Theory]
    [InlineData("/api2/json/version", true)]
    [InlineData("//api2/json/backup", true)]
    [InlineData("/api/health", false)]
    [InlineData("/api2", false)]
    [InlineData("/Objects/api2/json", false)]
    public void Only_the_calls_of_Proxmox_go_to_the_receiver(string path, bool expected) => Assert.Equal(expected, ProxmoxReceiver_IsFor(path));

    private static bool ProxmoxReceiver_IsFor(string path) => MatBu.Services.ProxmoxReceiver.ProxmoxReceiver.IsForReceiver(new PathString(path));
}
