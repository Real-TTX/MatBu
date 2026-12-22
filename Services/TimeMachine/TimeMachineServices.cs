namespace MatBu.Services.TimeMachine;

public static class TimeMachineServices
{
    /// <summary>The server for the Macs, for a Primary and for a Secondary.</summary>
    public static IServiceCollection AddTimeMachine(this IServiceCollection services, string dataPath)
    {
        // The files are written anew at every start; only what Samba itself keeps has to outlive the container.
        services.AddSingleton(new SambaFiles(OperatingSystem.IsWindows() ? Path.Combine(dataPath, "time-machine", "run") : "/run/matbu/time-machine", Path.Combine(dataPath, "time-machine", "samba")));
        services.AddSingleton<ISambaServer, SambaServer>();
        services.AddSingleton<TimeMachineReports>();
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<TimeMachineHost>(provider, dataPath));
        services.AddSingleton<TimeMachineAccessWorker>();
        return services;
    }
}
