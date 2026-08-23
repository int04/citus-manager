namespace CitusManager.Services.Snapshots;

public static class SnapshotRestoreServiceCollectionExtensions
{
    public static IServiceCollection AddSnapshotRestore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<SnapshotRestoreAgentOptions>(configuration.GetSection(SnapshotRestoreAgentOptions.SectionName));
        services.AddScoped<ISnapshotRestorePlanService, SnapshotRestorePlanService>();
        services.AddScoped<ISnapshotRestoreStateStore, ControlDbSnapshotRestoreStateStore>();
        services.AddScoped<ISnapshotRestoreNodeAgent, BackupAgentSnapshotRestoreNodeAgent>();
        services.AddScoped<ISnapshotRestorePostAttachWorkflow, SnapshotRestorePostAttachWorkflow>();
        services.AddScoped<ISnapshotRestoreOrchestrator, SnapshotRestoreOrchestrator>();
        return services;
    }
}
