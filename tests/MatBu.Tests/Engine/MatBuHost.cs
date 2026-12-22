using MatBu.Data;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;
using MatBu.Tests.TimeMachine;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Engine;

/// <summary>The services of one MatBu instance on their own data folder, without a web server and without the background workers.</summary>
internal static class MatBuHost
{
    private static readonly Type[] ServiceTypes =
    [
        typeof(PersistentStore), typeof(TransferSettingsStore), typeof(SmbClientService), typeof(ProxmoxService), typeof(ProxmoxBackupServerService),
        typeof(ProxmoxNativeBackupService), typeof(ObjectConnectivityTester), typeof(SecondaryCommandService), typeof(ArchiveService),
        typeof(SourceBrowserService), typeof(GatewayTransferService), typeof(IncrementalSourceService), typeof(ReverseIncrementalRepositoryService),
        typeof(BackupRetentionService), typeof(RestoreArchiveService), typeof(DockerConsistencyService), typeof(BackupTaskExecutor), typeof(SecondaryConnectionWorker)
    ];

    /// <param name="variables">Environment variables the services read when they are created, besides the data folder.</param>
    /// <param name="network">What the instance talks to its Primary through.</param>
    public static ServiceProvider Create(string dataPath, IReadOnlyDictionary<string, string?>? variables = null, HttpMessageHandler? network = null, TransferSettings? settings = null)
    {
        Directory.CreateDirectory(dataPath);
        var wanted = new Dictionary<string, string?>(variables ?? new Dictionary<string, string?>()) { ["MATBU_DATA_PATH"] = dataPath };
        var previous = wanted.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var (name, value) in wanted) Environment.SetEnvironmentVariable(name, value);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddDebug());
            services.AddDataProtection();
            services.AddSingleton<IHostEnvironment>(new HostEnvironment(dataPath));
            services.AddSingleton<IHttpClientFactory>(new Clients(network ?? new SocketsHttpHandler()));
            services.AddSingleton<IHostApplicationLifetime, Lifetime>();
            services.AddRepositories(dataPath, proxmoxPort: 0);
            // Neither a real Samba nor the users of this computer.
            services.AddSingleton<ISambaServer, FakeSamba>();
            services.AddSingleton(new SambaFiles(Path.Combine(dataPath, "samba"), Path.Combine(dataPath, "samba-state"), Path.Combine(dataPath, "users")));
            services.AddSingleton<SecondaryRepositoryWorker>();
            foreach (var type in ServiceTypes) services.AddSingleton(type);
            var provider = services.BuildServiceProvider();
            if (settings is not null) provider.GetRequiredService<TransferSettingsStore>().Save(settings);
            // Created now, while the variables are set: the services read them once.
            foreach (var type in ServiceTypes.Append(typeof(SecondaryRepositoryWorker))) _ = provider.GetRequiredService(type);
            return provider;
        }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }

    private sealed class HostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
