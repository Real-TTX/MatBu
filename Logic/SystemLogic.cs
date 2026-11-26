using MatBu.Services;
using MatPlatform;

namespace MatBu.Logic;

/// <summary>What the About page shows: the build and what this installation is.</summary>
public sealed record AboutInfo(
    string Version,
    string Channel,
    DateOnly? BuildDate,
    string Runtime,
    string PlatformVersion,
    string Role,
    bool TransferWorker,
    string? DataPath);

/// <summary>Facts about this installation of MatBu.</summary>
public static class SystemLogic
{
    public static AboutInfo About(Biz biz)
    {
        biz.RequireSignedIn();
        return new AboutInfo(
            MatBuVersion.Current,
            MatBuVersion.Channel,
            MatBuVersion.BuildDate,
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            MatPlatformInfo.Version,
            MatBuRole.IsSecondary ? "Secondary" : "Primary",
            MatBuRole.IsTransferWorker,
            // Where the data lies is a detail of the server: only administrators see it.
            biz.IsAdmin ? MatBuRole.DataPath(biz.Service<IHostEnvironment>()) : null);
    }

    public static string ChannelLabel(string channel) => channel switch
    {
        "release" => "Release",
        "nightly" => "Nightly (Entwicklung)",
        _ => "Lokaler Build",
    };
}
