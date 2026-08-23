using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CitusManager.Tests;

public sealed class BackupEngineDispatcherTests
{
    [Fact]
    public async Task Default_run_engine_dispatches_to_logical_engine()
    {
        var run = new BackupRun { ClusterId = Guid.NewGuid(), Trigger = BackupTrigger.Manual, PolicySnapshotJson = "{}" };
        var logical = new RecordingEngine(BackupEngine.LogicalPortable);
        var dispatcher = new BackupEngineDispatcher([logical]);

        await dispatcher.DispatchAsync(new(run.Id, run.Engine), CancellationToken.None);

        Assert.Equal(1, logical.CallCount);
        Assert.Equal(run.Id, logical.LastContext.RunId);
        Assert.Equal(BackupEngine.LogicalPortable, logical.LastContext.Engine);
    }

    [Fact]
    public void Execution_context_keeps_the_run_engine_snapshot()
    {
        var run = new BackupRun
        {
            ClusterId = Guid.NewGuid(), Trigger = BackupTrigger.Manual, PolicySnapshotJson = "{}",
            Engine = BackupEngine.LogicalPortable
        };
        var context = new BackupExecutionContext(run.Id, run.Engine);

        run.Engine = BackupEngine.PhysicalPitr;

        Assert.Equal(BackupEngine.LogicalPortable, context.Engine);
    }

    [Theory]
    [InlineData(BackupEngine.PhysicalPitr)]
    [InlineData(BackupEngine.CoordinatedSnapshot)]
    public async Task Unsupported_engine_is_rejected_without_logical_fallback_or_run_mutation(BackupEngine engine)
    {
        var run = new BackupRun
        {
            ClusterId = Guid.NewGuid(), Trigger = BackupTrigger.Manual, PolicySnapshotJson = "{}",
            Engine = engine, Status = BackupRunStatus.Queued, Restorability = BackupRestorability.Unknown
        };
        var logical = new RecordingEngine(BackupEngine.LogicalPortable);
        var dispatcher = new BackupEngineDispatcher([logical]);

        var error = await Assert.ThrowsAsync<UnsupportedBackupEngineException>(
            () => dispatcher.DispatchAsync(new(run.Id, run.Engine), CancellationToken.None));

        Assert.Equal(engine, error.Engine);
        Assert.Equal(0, logical.CallCount);
        Assert.Equal(BackupRunStatus.Queued, run.Status);
        Assert.Equal(BackupRestorability.Unknown, run.Restorability);
    }

    [Fact]
    public void Execution_status_and_restorability_remain_independent()
    {
        var run = new BackupRun
        {
            ClusterId = Guid.NewGuid(), Trigger = BackupTrigger.Manual, PolicySnapshotJson = "{}",
            Status = BackupRunStatus.Succeeded
        };

        Assert.Equal(BackupRunStatus.Succeeded, run.Status);
        Assert.Equal(BackupRestorability.Unknown, run.Restorability);
        Assert.False(run.RecoverySetComplete);
    }

    [Fact]
    public void Cancellation_terminal_transitions_preserve_legacy_behavior()
    {
        Assert.Equal(BackupRunStatus.Cancelled,
            BackupExecutionTransitions.ForCancellation(false, 1, 3).Status);
        Assert.Equal(BackupRunStatus.RetryScheduled,
            BackupExecutionTransitions.ForCancellation(true, 1, 3).Status);
        Assert.Equal(BackupRunStatus.Failed,
            BackupExecutionTransitions.ForCancellation(true, 4, 3).Status);
    }

    [Fact]
    public async Task Agent_gate_rejection_terminalizes_queued_run_instead_of_worker_retry_loop()
    {
        await using var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var run = new BackupRun
        {
            ClusterId = Guid.NewGuid(), Trigger = BackupTrigger.Manual,
            PolicySnapshotJson = "{}", Engine = BackupEngine.PhysicalPitr,
            Status = BackupRunStatus.Queued
        };
        db.BackupRuns.Add(run);
        await db.SaveChangesAsync();
        var executor = new BackupRunExecutor(db,
            new BackupEngineDispatcher([new AgentRejectingEngine()]),
            new PermissiveRecoveryFeatureGate());

        await executor.ExecuteAsync(run.Id, default);

        db.ChangeTracker.Clear();
        var saved = await db.BackupRuns.SingleAsync(x => x.Id == run.Id);
        Assert.Equal(BackupRunStatus.Failed, saved.Status);
        Assert.Equal("FeatureGateRejected", saved.CurrentPhase);
        Assert.Contains("FEATURE_NOT_PREFLIGHTED", saved.SafeError);
        Assert.NotNull(saved.CompletedAt);
        Assert.Equal(BackupRestorability.Incomplete, saved.Restorability);
    }

    private sealed class RecordingEngine(BackupEngine kind) : IBackupEngine
    {
        public BackupEngine Kind { get; } = kind;
        public int CallCount { get; private set; }
        public BackupExecutionContext LastContext { get; private set; }

        public Task ExecuteAsync(BackupExecutionContext context, CancellationToken cancellationToken)
        {
            CallCount++;
            LastContext = context;
            return Task.CompletedTask;
        }
    }

    private sealed class AgentRejectingEngine : IBackupEngine
    {
        public BackupEngine Kind => BackupEngine.PhysicalPitr;
        public Task ExecuteAsync(BackupExecutionContext context, CancellationToken cancellationToken) =>
            throw new RecoveryFeatureRejectedException("FEATURE_NOT_PREFLIGHTED", RecoveryFeatures.Agents,
                "Agents must be activated before physical backup work can start.");
    }
}
