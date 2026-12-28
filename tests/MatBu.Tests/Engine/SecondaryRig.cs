using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Services.TimeMachine;
using MatBu.Tests.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Engine;

/// <summary>A Primary on a real port and one Secondary with its own data folder; the job runs through the executor of the Primary and the worker of the Secondary.</summary>
internal sealed class SecondaryRig : IDisposable
{
    private const string Token = "secondary-test-token";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-pair-" + Guid.NewGuid().ToString("N"));
    private readonly MatBuFactory _primary = new();
    private readonly ServiceProvider _secondary;
    private bool _hasReceivers, _servesMacs;

    /// <param name="source">Null: a folder of the Secondary.</param>
    /// <param name="target">Null: a folder.</param>
    /// <param name="targetInstance">1: the target belongs to the Primary.</param>
    /// <param name="sourceInstance">1: the source belongs to the Primary.</param>
    /// <param name="network">What the Secondary talks to the Primary through; null = as in real life.</param>
    public SecondaryRig(BackupMethod method, BackupObject? source = null, BackupObject? target = null, (string Username, string Password)? credential = null, TransferSettings? settings = null,
        long targetInstance = 2, long sourceInstance = 2, HttpMessageHandler? network = null)
    {
        Source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        TargetFolder = Path.Combine(_root, "target");
        _primary.UseKestrel(0);
        _primary.StartServer();
        Store = _primary.Services.GetRequiredService<PersistentStore>();
        Task = new BackupTask { Id = 3, Name = "Prüfjob", SourceId = 1, TargetId = 2, Method = method, ChunkSizeMiB = 4, MaxRetryAttempts = 20 };
        Store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true });
            Store.SetInstanceToken(data, 2, Token);
            Add(1, sourceInstance, "Quelle", source ?? new BackupObject { Kind = ObjectKind.LocalFolder, Location = Source });
            Add(2, targetInstance, "Ziel", target ?? new BackupObject { Kind = ObjectKind.LocalFolder, Direction = ObjectDirection.Target, Location = TargetFolder });
            data.Tasks.Add(Task);

            void Add(long id, long instance, string name, BackupObject item)
            {
                item.Id = id;
                item.Name = name;
                item.InstanceId = instance;
                data.Objects.Add(item);
                if (credential is { } value) Store.SetSmbCredential(data, id, value.Username, value.Password);
            }
        });
        var variables = new Dictionary<string, string?>
        {
            ["MATBU_INSTANCE_ROLE"] = "Secondary",
            ["MATBU_PRIMARY_ENDPOINT"] = _primary.ClientOptions.BaseAddress.ToString(),
            ["MATBU_INSTANCE_TOKEN"] = Token
        };
        _secondary = MatBuHost.Create(SecondaryData, variables, network, settings, new MatBuHost.LogFile(Path.Combine(SecondaryLog, "log.txt")));
        _secondary.GetRequiredService<ProxmoxService>().TaskPollInterval = TimeSpan.FromMilliseconds(20);
        OnPrimary<ProxmoxService>().TaskPollInterval = TimeSpan.FromMilliseconds(20);
        // The worker reads its role when it starts, not when it is created.
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", "Secondary");
        OnSecondary<SecondaryConnectionWorker>().StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        OnSecondary<SecondaryRepositoryWorker>().StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (method != BackupMethod.Deduplicated) return;
        // Only its first question tells the Primary what the Secondary can do.
        for (var end = DateTime.UtcNow.AddSeconds(20); string.IsNullOrEmpty(Store.Query(data => data.Instances.First(item => item.Id == 2).Capabilities)) && DateTime.UtcNow < end;) Thread.Sleep(50);
    }

    public string Source { get; }
    public string TargetFolder { get; }
    public string SecondaryData => Path.Combine(_root, "secondary");
    public string SecondaryLog => Path.Combine(_root, "secondary-log");
    public string PrimaryData => _primary.DataPath;
    public PersistentStore Store { get; }
    public BackupTask Task { get; }
    public T OnPrimary<T>() where T : notnull => _primary.Services.GetRequiredService<T>();
    public T OnSecondary<T>() where T : notnull => _secondary.GetRequiredService<T>();

    /// <summary>The receivers for Proxmox and what brings the accesses to them. The role is asked when a service is made, and both sides live in this process.</summary>
    public async Task StartReceiversAsync()
    {
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", null);
        await OnPrimary<ProxmoxReceiverHost>().StartAsync(CancellationToken.None);
        await OnPrimary<ProxmoxAccessWorker>().StartAsync(CancellationToken.None);
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", "Secondary");
        await OnSecondary<ProxmoxReceiverHost>().StartAsync(CancellationToken.None);
        _hasReceivers = true;
    }

    /// <summary>The receiver of the Secondary as it is after a restart: it knows what lies in its data folder.</summary>
    public ProxmoxReceiverHost NewReceiverHost() => new(OnSecondary<RepositoryHost>(), OnSecondary<PersistentStore>(), OnSecondary<ReceiverReports>(), OnSecondary<ILoggerFactory>(), SecondaryData, "Standort B") { Port = 0 };

    /// <summary>The Time Machine server of the Secondary, with a stand-in for Samba, and what brings the accesses to it.</summary>
    public async Task StartTimeMachineAsync()
    {
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", null);
        await OnPrimary<TimeMachineAccessWorker>().StartAsync(CancellationToken.None);
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", "Secondary");
        await OnSecondary<TimeMachineHost>().StartAsync(CancellationToken.None);
        _servesMacs = true;
    }

    public async Task<TransferJob> RunAsync()
    {
        await OnPrimary<BackupTaskExecutor>().ExecuteAsync(Task, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        return Store.ReadOverview().TransferJobs.OrderByDescending(job => job.Id).First();
    }

    public async Task<TransferJob> RunSuccessfullyAsync()
    {
        var job = await RunAsync();
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        return job;
    }

    public void Dispose()
    {
        try
        {
            if (_hasReceivers)
            {
                OnPrimary<ProxmoxAccessWorker>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
                OnPrimary<ProxmoxReceiverHost>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
                OnSecondary<ProxmoxReceiverHost>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
            }
            if (_servesMacs)
            {
                OnPrimary<TimeMachineAccessWorker>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
                OnSecondary<TimeMachineHost>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
            }
            OnSecondary<SecondaryConnectionWorker>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
            OnSecondary<SecondaryRepositoryWorker>().StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", null);
            _secondary.Dispose();
            _primary.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }
    }
}
