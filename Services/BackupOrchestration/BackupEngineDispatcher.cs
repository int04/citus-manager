using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public readonly record struct BackupExecutionContext(Guid RunId, BackupEngine Engine);

public interface IBackupEngine
{
    BackupEngine Kind { get; }
    Task ExecuteAsync(BackupExecutionContext context, CancellationToken cancellationToken);
}

public sealed class UnsupportedBackupEngineException(BackupEngine engine)
    : InvalidOperationException($"Backup engine '{engine}' is not enabled.")
{
    public BackupEngine Engine { get; } = engine;
}

public sealed class BackupEngineDispatcher
{
    private readonly IReadOnlyDictionary<BackupEngine, IBackupEngine> _engines;
    public BackupEngineDispatcher(IEnumerable<IBackupEngine> engines)
    {
        _engines = engines.ToDictionary(x => x.Kind);
    }

    public async Task DispatchAsync(BackupExecutionContext context, CancellationToken cancellationToken)
    {
        if (!_engines.TryGetValue(context.Engine, out var engine))
            throw new UnsupportedBackupEngineException(context.Engine);

        await engine.ExecuteAsync(context, cancellationToken);
    }
}

public interface IBackupRunExecutor
{
    Task ExecuteAsync(Guid runId, CancellationToken cancellationToken);
}

// Compatibility boundary retained for workers and callers using the v1 executor contract.
public sealed class BackupRunExecutor(ControlDbContext db, BackupEngineDispatcher dispatcher,
    IRecoveryFeatureGate featureGate) : IBackupRunExecutor
{
    public async Task ExecuteAsync(Guid runId, CancellationToken cancellationToken)
    {
        var snapshot = await db.BackupRuns.AsNoTracking()
            .Where(x => x.Id == runId)
            .Select(x => new { x.Id, x.ClusterId, x.Engine })
            .SingleAsync(cancellationToken);

        try
        {
            // Queued work is not grandfathered: deactivation blocks the first mutation.
            await featureGate.EnsureNewWorkAllowedAsync(snapshot.Engine, snapshot.ClusterId, cancellationToken);
            await dispatcher.DispatchAsync(new(snapshot.Id, snapshot.Engine), cancellationToken);
        }
        catch (RecoveryFeatureRejectedException exception)
        {
            var run = await db.BackupRuns.SingleAsync(x => x.Id == runId, CancellationToken.None);
            if (run.Status is not (BackupRunStatus.Queued or BackupRunStatus.RetryScheduled)) throw;
            var now = DateTimeOffset.UtcNow;
            run.Status = BackupRunStatus.Failed;
            run.CurrentPhase = "FeatureGateRejected";
            run.SafeError = $"Recovery feature '{exception.Feature}' rejected ({exception.Code}).";
            run.HeartbeatAt = now;
            run.CompletedAt = now;
            run.Restorability = BackupRestorability.Incomplete;
            run.RecoverySetComplete = false;
            run.Version++;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
