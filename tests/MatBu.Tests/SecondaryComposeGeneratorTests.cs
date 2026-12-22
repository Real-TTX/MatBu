using System.Text.RegularExpressions;
using MatBu.Services;

namespace MatBu.Tests;

public sealed class SecondaryComposeGeneratorTests
{
    [Fact]
    public void GeneratesProductionComposeWithEmbeddedEnrollmentValues()
    {
        var compose = SecondaryComposeGenerator.Generate("https://backup.example.de/", "secret-token");

        Assert.Contains("image: ghcr.io/real-ttx/matbu:latest", compose);
        Assert.Contains("network_mode: bridge", compose);
        Assert.Contains("host.docker.internal:host-gateway", compose);
        Assert.Contains("MATBU_INSTANCE_ROLE: Secondary", compose);
        Assert.Contains("MATBU_PRIMARY_ENDPOINT: \"https://backup.example.de\"", compose);
        Assert.Contains("MATBU_INSTANCE_TOKEN: \"secret-token\"", compose);
        Assert.DoesNotContain("ports:", compose);
        Assert.DoesNotContain("HIER-TOKEN", compose);
    }

    [Fact]
    public void ThePortForProxmoxIsOpenedOnlyWhenOneBacksUpToThisSecondary()
    {
        var compose = SecondaryComposeGenerator.Generate("https://backup.example.de", "token", receivesProxmox: true).ReplaceLineEndings("\n");

        Assert.Contains("      - \"host.docker.internal:host-gateway\"\n    ports:\n      # Hierher sichert Proxmox.\n      - \"8007:8007\"\n    environment:\n      MATBU_INSTANCE_ROLE: Secondary\n", compose);
        Assert.Contains("      - \"host.docker.internal:host-gateway\"\n    environment:\n      MATBU_INSTANCE_ROLE: Secondary\n", SecondaryComposeGenerator.Generate("https://backup.example.de", "token").ReplaceLineEndings("\n"));
    }

    [Fact]
    public void MacsReachASecondaryThroughItsPortAndFindItThroughAServiceBesideIt()
    {
        var compose = SecondaryComposeGenerator.Generate("https://backup.example.de", "token", "nightly", receivesProxmox: true, timeMachinePort: 1445).ReplaceLineEndings("\n");

        Assert.Contains("    ports:\n      # Hierher sichert Proxmox.\n      - \"8007:8007\"\n      # Hierher sichern Macs mit Time Machine.\n      - \"1445:1445\"\n    environment:\n", compose);
        Assert.Contains("\n  announce:\n    image: ghcr.io/real-ttx/matbu:nightly\n    pull_policy: always\n    restart: unless-stopped\n    network_mode: host\n    command: [\"time-machine-announce\"]\n    healthcheck:\n      disable: true\n    volumes:\n      - matbu-remote-data:/data:ro\n\nvolumes:\n  matbu-remote-data:", compose);
        Assert.DoesNotContain("announce", SecondaryComposeGenerator.Generate("https://backup.example.de", "token"));
    }

    [Fact]
    public void TheSecondaryRunsTheChannelOfItsPrimary()
    {
        Assert.Contains("image: ghcr.io/real-ttx/matbu:nightly", SecondaryComposeGenerator.Generate("https://backup.example.de", "token", "nightly"));
        Assert.Contains("image: ghcr.io/real-ttx/matbu:latest", SecondaryComposeGenerator.Generate("https://backup.example.de", "token", "release"));
        Assert.Contains("image: ghcr.io/real-ttx/matbu:latest", SecondaryComposeGenerator.Generate("https://backup.example.de", "token", "local"));
    }

    [Fact]
    public void GeneratedTokensAreUrlSafeAndIndependent()
    {
        var first = SecondaryComposeGenerator.GenerateToken();
        var second = SecondaryComposeGenerator.GenerateToken();

        Assert.Matches(new Regex("^[A-Za-z0-9_-]{43}$"), first);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("")]
    [InlineData("backup.example.de")]
    [InlineData("ftp://backup.example.de")]
    public void RejectsInvalidPrimaryEndpoint(string endpoint)
    {
        Assert.Throws<ArgumentException>(() => SecondaryComposeGenerator.Generate(endpoint, "token"));
    }
}
