using System.Collections.Concurrent;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services.Snapshots;

/// <summary>
/// Stores the complete immutable plan and mutation journal in one RestoreRunStep. A per-run gate keeps
/// volume transitions linearizable inside one Manager process; the RestoreRun concurrency token detects
/// competing Manager processes. No provider identifier is inferred from mutable cluster configuration.
/// </summary>
public sealed class ControlDbSnapshotRestoreStateStore(IServiceScopeFactory scopes) : ISnapshotRestoreStateStore
{
    internal const string StepName = "SnapshotRestoreStateV1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    public async Task<SnapshotRestoreState> ReadAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var run = await db.RestoreRuns.AsNoTracking().Include(x => x.Steps)
            .SingleOrDefaultAsync(x => x.Id == id && x.Engine == BackupEngine.CoordinatedSnapshot, ct)
            ?? throw new KeyNotFoundException("Snapshot restore run not found.");
        var step = run.Steps.SingleOrDefault(x => x.Name == StepName)
            ?? throw new InvalidOperationException("Snapshot restore durable state is absent.");
        try
        {
            var state = JsonSerializer.Deserialize<SnapshotRestoreState>(step.DetailJson ?? string.Empty, Json)
                ?? throw new JsonException();
            if (state.Plan.RestoreRunId != id || state.Plan.TargetClusterId != run.TargetClusterId ||
                state.Plan.SourceClusterId != run.SourceClusterId || state.PlanHash != run.RestorePlanHash)
                throw new InvalidOperationException("Snapshot restore durable state binding differs from its run.");
            return state;
        }
        catch (JsonException) { throw new InvalidOperationException("Snapshot restore durable state is invalid."); }
    }

    public Task FenceAsync(Guid id, string hash, int group, string snapshot,
        SnapshotRestoreVolumePhase expected, SnapshotRestoreVolumePhase next, CancellationToken ct) =>
        MutateAsync(id, hash, state => state with
        {
            MutationStarted = true,
            Volumes = Change(state, group, snapshot, expected, item => item with { Phase = next })
        }, ct);

    public Task RecordCloneAsync(Guid id, string hash, int group, string snapshot, string clone, CancellationToken ct) =>
        MutateAsync(id, hash, state => state with
        {
            Volumes = Change(state, group, snapshot, SnapshotRestoreVolumePhase.CloneFenced,
                item => item with { Phase = SnapshotRestoreVolumePhase.Cloned, CloneVolumeId = clone })
        }, ct);

    public Task AdvanceVolumeAsync(Guid id, string hash, int group, string snapshot,
        SnapshotRestoreVolumePhase expected, SnapshotRestoreVolumePhase next, CancellationToken ct) =>
        MutateAsync(id, hash, state => state with { Volumes = Change(state, group, snapshot, expected, item => item with { Phase = next }) }, ct);

    public Task AdvanceRunAsync(Guid id, string hash, SnapshotRestorePhase next, string? error, CancellationToken ct) =>
        MutateAsync(id, hash, state => state with { Phase = next, SafeError = error }, ct);

    private async Task MutateAsync(Guid id, string hash, Func<SnapshotRestoreState, SnapshotRestoreState> change, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd(id, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var run = await db.RestoreRuns.Include(x => x.Steps).SingleOrDefaultAsync(
                x => x.Id == id && x.Engine == BackupEngine.CoordinatedSnapshot, ct)
                ?? throw new KeyNotFoundException("Snapshot restore run not found.");
            if (run.RestorePlanHash != hash) throw new DbUpdateConcurrencyException("Snapshot restore plan binding changed.");
            var step = run.Steps.Single(x => x.Name == StepName);
            var state = JsonSerializer.Deserialize<SnapshotRestoreState>(step.DetailJson!, Json)
                ?? throw new InvalidOperationException("Snapshot restore durable state is invalid.");
            if (state.PlanHash != hash) throw new DbUpdateConcurrencyException("Snapshot restore durable plan binding changed.");
            var updated = change(state);
            EnsureMonotonic(state, updated);
            step.DetailJson = JsonSerializer.Serialize(updated, Json);
            step.Status = updated.Phase.ToString();
            step.SafeError = updated.SafeError;
            step.HeartbeatAt = DateTimeOffset.UtcNow;
            run.CurrentPhase = updated.Phase.ToString();
            run.Status = updated.Phase switch
            {
                SnapshotRestorePhase.Succeeded => RestoreRunStatus.Succeeded,
                SnapshotRestorePhase.Failed => RestoreRunStatus.Failed,
                SnapshotRestorePhase.Cancelled => RestoreRunStatus.Cancelled,
                SnapshotRestorePhase.RecoveryRequired => RestoreRunStatus.RecoveryRequired,
                _ => RestoreRunStatus.Running
            };
            run.SafeError = updated.SafeError;
            run.HeartbeatAt = DateTimeOffset.UtcNow;
            run.Version++;
            await db.SaveChangesAsync(ct);
        }
        finally { gate.Release(); }
    }

    internal static void EnsureMonotonic(SnapshotRestoreState current, SnapshotRestoreState updated)
    {
        if (current.Phase is SnapshotRestorePhase.Succeeded or SnapshotRestorePhase.Failed or
            SnapshotRestorePhase.Cancelled or SnapshotRestorePhase.RecoveryRequired)
        {
            if (updated.Phase != current.Phase || updated != current)
                throw new DbUpdateConcurrencyException("Snapshot restore terminal state is immutable.");
            return;
        }
        if (updated.Phase < current.Phase)
            throw new DbUpdateConcurrencyException("Snapshot restore phase cannot move backwards.");
        if (current.MutationStarted && !updated.MutationStarted || current.TrafficReleased != updated.TrafficReleased ||
            current.Volumes.Count != updated.Volumes.Count)
            throw new DbUpdateConcurrencyException("Snapshot restore durable invariants cannot regress.");
    }

    private static IReadOnlyList<SnapshotRestoreVolumeState> Change(SnapshotRestoreState state, int group,
        string snapshot, SnapshotRestoreVolumePhase expected,
        Func<SnapshotRestoreVolumeState, SnapshotRestoreVolumeState> change)
    {
        var rows = state.Volumes.ToArray();
        var index = Array.FindIndex(rows, x => x.CitusGroupId == group && x.SnapshotId == snapshot);
        if (index < 0 || rows[index].Phase != expected)
            throw new DbUpdateConcurrencyException("Snapshot restore volume transition lost its durable compare-and-swap.");
        rows[index] = change(rows[index]);
        return rows;
    }
}
