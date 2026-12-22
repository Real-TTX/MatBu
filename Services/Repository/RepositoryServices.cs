using MatBu.Data;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.TimeMachine;

namespace MatBu.Services.Repository;

public static class RepositoryServices
{
    /// <summary>Everything around the deduplicating repositories, for a Primary and for a Secondary. <paramref name="proxmoxPort"/>: null = MATBU_PROXMOX_PORT or 8007.</summary>
    public static IServiceCollection AddRepositories(this IServiceCollection services, string dataPath, int? proxmoxPort = null)
    {
        services.AddRepositoryConnection();
        services.AddSingleton(provider => new RepositoryHost(dataPath, NameOf(provider.GetRequiredService<PersistentStore>()), target => CreateStorage(target, provider.GetRequiredService<SmbClientService>()), provider.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<RepositoryAccess>();
        services.AddSingleton<RepositoryCopier>();
        services.AddSingleton<RepositoryCare>();
        services.AddSingleton<DockerVolumes>();
        services.AddSingleton<SnapshotSourceFactory>();
        services.AddSingleton<SnapshotBuilder>();
        services.AddSingleton<VersionRestorer>();
        services.AddSingleton(provider => new SnapshotRunner(provider.GetRequiredService<SnapshotSourceFactory>(), provider.GetRequiredService<SnapshotBuilder>(), provider.GetRequiredService<RepositoryHost>(), dataPath, NameOf(provider.GetRequiredService<PersistentStore>())));
        services.AddSingleton(provider => new RestoreRunner(provider.GetRequiredService<RepositoryHost>(), provider.GetRequiredService<VersionRestorer>(), provider.GetRequiredService<DockerVolumes>(), provider.GetRequiredService<SmbClientService>(), dataPath));
        services.AddSingleton<RepositoryRestoreService>();
        services.AddSingleton<ProxmoxRuns>();
        services.AddSingleton(provider => new ReceiverReports(provider, provider.GetRequiredService<IHttpClientFactory>(), dataPath, provider.GetRequiredService<ILogger<ReceiverReports>>()));
        services.AddSingleton(provider => new ProxmoxReceiverHost(provider.GetRequiredService<RepositoryHost>(), provider.GetRequiredService<PersistentStore>(), provider.GetRequiredService<ReceiverReports>(), provider.GetRequiredService<ILoggerFactory>(), dataPath, NameOf(provider.GetRequiredService<PersistentStore>())) { Port = proxmoxPort });
        services.AddSingleton<ProxmoxAccessWorker>();
        services.AddTimeMachine(dataPath);
        return services;
    }

    private static IRepositoryStorage CreateStorage(RepositoryTarget target, SmbClientService smb) => target.Kind switch
    {
        ObjectKind.LocalFolder => new LocalRepositoryStorage(target.Location),
        ObjectKind.Smb => new SmbRepositoryStorage(smb, target.Location, string.IsNullOrWhiteSpace(target.Username) ? null : (target.Username, target.Password ?? "")),
        _ => throw new RepositoryException("Deduplizierende Backups brauchen als Ziel einen Ordner oder eine SMB-Freigabe.")
    };

    /// <summary>Who works on a repository, as people read it in messages. A Secondary has no name of its own in its database.</summary>
    private static string NameOf(PersistentStore store) =>
        Environment.GetEnvironmentVariable("MATBU_INSTANCE_NAME") is { Length: > 0 } name ? name
        : MatBuRole.IsSecondary ? $"Secondary {Environment.MachineName}"
        : store.Query(data => data.Instances.FirstOrDefault(item => item.Role == InstanceRole.Primary)?.Name) ?? Environment.MachineName;
}
