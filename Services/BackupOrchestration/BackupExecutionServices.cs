using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services;

public interface IBackupPhaseRunner
{
    Task RunAsync(BackupRun run, string name, int sequence, Func<Task> action, CancellationToken cancellationToken);
}

public sealed class BackupPhaseRunner(ControlDbContext db) : IBackupPhaseRunner
{
    public async Task RunAsync(BackupRun run, string name, int sequence, Func<Task> action, CancellationToken cancellationToken)
    {
        run.CurrentPhase = name;
        run.HeartbeatAt = DateTimeOffset.UtcNow;
        var step = run.Steps.FirstOrDefault(x => x.Sequence == sequence) ?? new BackupRunStep
        {
            BackupRunId = run.Id,
            Sequence = sequence,
            Name = name,
            Status = "Running",
            StartedAt = DateTimeOffset.UtcNow
        };
        if (step.Id == 0 && !run.Steps.Contains(step))
        {
            run.Steps.Add(step);
            db.BackupRunSteps.Add(step);
        }
        step.Status = "Running";
        step.StartedAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        try
        {
            await action();
            step.Status = "Succeeded";
            step.CompletedAt = DateTimeOffset.UtcNow;
            step.ProcessedBytes = run.ProcessedBytes;
        }
        catch (Exception exception)
        {
            step.Status = "Failed";
            step.SafeError = BackupExecutionSafety.Safe(exception);
            step.CompletedAt = DateTimeOffset.UtcNow;
            throw;
        }
        finally
        {
            try { await db.SaveChangesAsync(CancellationToken.None); }
            catch (DbUpdateConcurrencyException) when (cancellationToken.IsCancellationRequested) { }
        }
    }
}

public interface IBackupCancellationWatcher
{
    Task WatchAsync(Guid runId, Func<long> processedBytes, CancellationTokenSource cancellation);
}

public sealed class BackupCancellationWatcher(
    IServiceScopeFactory scopes,
    IOptions<BackupExecutionOptions> configured) : IBackupCancellationWatcher
{
    private readonly BackupExecutionOptions _options = configured.Value;

    public async Task WatchAsync(Guid runId, Func<long> processedBytes, CancellationTokenSource cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(_options.PollSeconds, 1, 30)));
        while (await timer.WaitForNextTickAsync(cancellation.Token))
        {
            await using var scope = scopes.CreateAsyncScope();
            var progressDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var row = await progressDb.BackupRuns.SingleOrDefaultAsync(x => x.Id == runId, cancellation.Token);
            if (row is null || row.Status == BackupRunStatus.Cancelling)
            {
                cancellation.Cancel();
                return;
            }
            row.ProcessedBytes = processedBytes();
            row.HeartbeatAt = DateTimeOffset.UtcNow;
            try { await progressDb.SaveChangesAsync(cancellation.Token); }
            catch (DbUpdateConcurrencyException) { }
        }
    }
}

public interface IBackupTerminalStateService
{
    Task FinishFailedAsync(BackupRun run, CancellationToken cancellationToken);
    Task ForceTerminalAsync(Guid runId, BackupRunStatus status, string error);
}

public sealed class BackupTerminalStateService(ControlDbContext db, IServiceScopeFactory scopes) : IBackupTerminalStateService
{
    public async Task FinishFailedAsync(BackupRun run, CancellationToken cancellationToken)
    {
        if (run.Status != BackupRunStatus.RetryScheduled) run.CompletedAt = DateTimeOffset.UtcNow;
        run.HeartbeatAt = DateTimeOffset.UtcNow;
        run.Version++;
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { }
    }

    public async Task ForceTerminalAsync(Guid runId, BackupRunStatus status, string error)
    {
        await using var scope = scopes.CreateAsyncScope();
        var terminalDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await terminalDb.BackupRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Status, status)
            .SetProperty(x => x.CurrentPhase, status.ToString())
            .SetProperty(x => x.SafeError, error)
            .SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow)
            .SetProperty(x => x.HeartbeatAt, DateTimeOffset.UtcNow));
    }
}

internal static class BackupExecutionSafety
{
    internal static string Safe(Exception exception) => exception is OperationCanceledException
        ? "Cancelled."
        : exception.Message.Length <= 2000 ? exception.Message : exception.Message[..2000];
}

internal readonly record struct BackupCancellationTransition(BackupRunStatus Status, string SafeError);

internal static class BackupExecutionTransitions
{
    internal static BackupCancellationTransition ForCancellation(bool applicationStopping, int attempt, int retryCount)
    {
        if (applicationStopping && attempt <= retryCount)
            return new(BackupRunStatus.RetryScheduled,
                "Application stopped during backup; a full dump retry is scheduled.");

        return applicationStopping
            ? new(BackupRunStatus.Failed, "Backup interrupted after retries were exhausted.")
            : new(BackupRunStatus.Cancelled, "Cancelled.");
    }
}
