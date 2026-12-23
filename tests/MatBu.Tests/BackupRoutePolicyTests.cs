using MatBu.Models;
using MatBu.Services;

namespace MatBu.Tests;

public sealed class BackupRoutePolicyTests
{
    [Fact]
    public void RejectsDockerVolumeWrittenBackToSameVolume()
    {
        var task = new BackupTask { Method = BackupMethod.Full };
        var source = new BackupObject { Kind = ObjectKind.DockerVolume, Location = "customer-data", InstanceId = 1 };
        var target = new BackupObject { Kind = ObjectKind.DockerVolume, Location = "CUSTOMER-DATA", InstanceId = 1 };

        Assert.NotNull(BackupRoutePolicy.Validate(task, source, target));
    }

    [Fact]
    public void RejectsLocalTargetNestedInsideLocalSource()
    {
        var task = new BackupTask { Method = BackupMethod.Full };
        var source = new BackupObject { Kind = ObjectKind.LocalFolder, Location = Path.Combine(Path.GetTempPath(), "source"), InstanceId = 1 };
        var target = new BackupObject { Kind = ObjectKind.LocalFolder, Location = Path.Combine(Path.GetTempPath(), "source", "backups"), InstanceId = 1 };

        Assert.NotNull(BackupRoutePolicy.Validate(task, source, target));
    }

    [Theory]
    [InlineData(ObjectKind.LocalFolder, true)]
    [InlineData(ObjectKind.Smb, true)]
    [InlineData(ObjectKind.DockerVolume, false)]
    [InlineData(ObjectKind.Proxmox, false)]
    public void ARepositoryNeedsAFolderOrAShare(ObjectKind kind, bool allowed)
    {
        var task = new BackupTask { Method = BackupMethod.Deduplicated };
        var source = new BackupObject { Id = 1, Kind = ObjectKind.LocalFolder, Location = Path.Combine(Path.GetTempPath(), "source"), InstanceId = 1 };
        var target = new BackupObject { Id = 2, Kind = kind, Location = kind == ObjectKind.LocalFolder ? Path.Combine(Path.GetTempPath(), "target") : @"\\nas\backup", InstanceId = 1 };

        Assert.Equal(allowed, BackupRoutePolicy.Validate(task, source, target) is null);
        Assert.Equal(allowed, BackupRoutePolicy.ValidateCopy(source, new BackupObject { Id = 3, Kind = ObjectKind.Smb, Location = @"\\andere\kopie", InstanceId = 1 }, target) is null);
    }

    [Fact]
    public void ACopyBelongsOnAnotherStorage()
    {
        var root = Path.Combine(Path.GetTempPath(), "copy");
        var source = Folder(1, 1, "source");
        var target = Folder(2, 1, "target");

        Assert.NotNull(BackupRoutePolicy.ValidateCopy(source, target, target));
        Assert.NotNull(BackupRoutePolicy.ValidateCopy(source, target, Folder(3, 1, "target")));
        Assert.NotNull(BackupRoutePolicy.ValidateCopy(source, target, Folder(3, 1, "target/inside")));
        Assert.NotNull(BackupRoutePolicy.ValidateCopy(source, target, Folder(3, 1, "source/inside")));
        Assert.Null(BackupRoutePolicy.ValidateCopy(source, target, Folder(3, 1, "other")));
        Assert.Null(BackupRoutePolicy.ValidateCopy(source, target, Folder(3, 2, "target")));

        BackupObject Folder(long id, long instance, string name) => new() { Id = id, InstanceId = instance, Kind = ObjectKind.LocalFolder, Location = Path.Combine(root, name) };
    }

    [Theory]
    [InlineData(ObjectKind.Proxmox, 2, BackupMethod.Deduplicated, true)]
    [InlineData(ObjectKind.Proxmox, 1, BackupMethod.Deduplicated, false)]
    [InlineData(ObjectKind.LocalFolder, 2, BackupMethod.Deduplicated, false)]
    // The dump goes through the Secondary, which goes on where it was.
    [InlineData(ObjectKind.Proxmox, 2, BackupMethod.Full, false)]
    public void ProxmoxHadBetterNotSendOverALine(ObjectKind sourceKind, long sourceInstance, BackupMethod method, bool isWarned)
    {
        var source = new BackupObject { Id = 1, Kind = sourceKind, Location = sourceKind == ObjectKind.Proxmox ? "https://pve.test:8006" : Path.Combine(Path.GetTempPath(), "source"), InstanceId = sourceInstance };
        var target = new BackupObject { Id = 2, Kind = ObjectKind.Smb, Location = @"\\nas\backup", InstanceId = 1 };
        var task = new BackupTask { Method = method };

        Assert.Null(BackupRoutePolicy.Validate(task, source, target));
        Assert.Equal(isWarned, BackupRoutePolicy.Warn(task, source, target) is not null);
    }

    [Fact]
    public void AllowsIdenticallyNamedDockerVolumesOnDifferentInstances()
    {
        var task = new BackupTask { Method = BackupMethod.Full };
        var source = new BackupObject { Kind = ObjectKind.DockerVolume, Location = "customer-data", InstanceId = 1 };
        var target = new BackupObject { Kind = ObjectKind.DockerVolume, Location = "customer-data", InstanceId = 2 };

        Assert.Null(BackupRoutePolicy.Validate(task, source, target));
    }
}
