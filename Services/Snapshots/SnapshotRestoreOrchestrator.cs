namespace CitusManager.Services.Snapshots;

public interface ISnapshotRestoreOrchestrator
{
    Task ExecuteAsync(Guid restoreRunId, CancellationToken cancellationToken);
}

/// <summary>
/// Durable, resumable snapshot restore. The store fence is persisted before each provider mutation.
/// Cancellation is accepted only before the first fence; afterwards the target remains isolated and
/// RecoveryRequired. This class never releases traffic.
/// </summary>
public sealed class SnapshotRestoreOrchestrator(
    ISnapshotRestoreStateStore store,
    ISnapshotRestoreProviderFactory providers,
    ISnapshotRestoreNodeAgent agents,
    ISnapshotRestorePostAttachWorkflow postAttach,
    IRecoveryFeatureGate featureGate) : ISnapshotRestoreOrchestrator
{
    internal const string CancelledAfterMutation = "BR0704_CANCELLED_AFTER_MUTATION";
    internal const string FailedAfterMutation = "BR0704_FAILED_AFTER_MUTATION";
    internal const string FailedBeforeMutation = "BR0704_FAILED_BEFORE_MUTATION";

    public async Task ExecuteAsync(Guid restoreRunId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            var cancelled = await store.ReadAsync(restoreRunId, CancellationToken.None);
            var cancelledHash = SnapshotRestoreRules.PlanHash(cancelled.Plan);
            if (!Fixed(cancelledHash, cancelled.PlanHash))
                throw new InvalidOperationException("Snapshot restore plan hash changed.");
            if (cancelled.Phase is SnapshotRestorePhase.Succeeded or SnapshotRestorePhase.Failed or
                SnapshotRestorePhase.Cancelled or SnapshotRestorePhase.RecoveryRequired)
                throw new OperationCanceledException(cancellationToken);
            await store.AdvanceRunAsync(restoreRunId, cancelledHash,
                cancelled.MutationStarted ? SnapshotRestorePhase.RecoveryRequired : SnapshotRestorePhase.Cancelled,
                cancelled.MutationStarted ? CancelledAfterMutation : null,
                CancellationToken.None);
            throw new OperationCanceledException(cancellationToken);
        }
        var snapshot = await store.ReadAsync(restoreRunId, cancellationToken);
        if (snapshot.Phase == SnapshotRestorePhase.Planned)
        {
            await featureGate.EnsureNewWorkAllowedAsync(Domain.BackupEngine.CoordinatedSnapshot,
                snapshot.Plan.SourceClusterId, cancellationToken);
            await featureGate.EnsureAgentsNewWorkAllowedAsync(cancellationToken);
        }
        var planHash = SnapshotRestoreRules.PlanHash(snapshot.Plan);
        try
        {
            if (!Fixed(planHash, snapshot.PlanHash)) throw new InvalidOperationException("Snapshot restore plan hash changed.");
            if (!snapshot.Plan.NetworkIsolated || snapshot.Plan.TargetClusterId == snapshot.Plan.SourceClusterId || snapshot.TrafficReleased)
                throw new InvalidOperationException("Snapshot restore target is not a fresh traffic-isolated target.");
            if (snapshot.Phase is SnapshotRestorePhase.Succeeded or SnapshotRestorePhase.Failed or SnapshotRestorePhase.Cancelled) return;
            if (snapshot.Phase == SnapshotRestorePhase.RecoveryRequired)
                throw new InvalidOperationException("Snapshot restore requires explicit operator recovery.");

            var provider = providers.GetRequired(snapshot.Plan.Provider);
            if (snapshot.Phase <= SnapshotRestorePhase.Cloning)
            {
                await CloneAsync(snapshot.Plan, planHash, provider, cancellationToken);
                await store.AdvanceRunAsync(restoreRunId, planHash, SnapshotRestorePhase.Attaching, null, cancellationToken);
            }
            snapshot = await store.ReadAsync(restoreRunId, cancellationToken);
            if (snapshot.Phase <= SnapshotRestorePhase.Attaching)
            {
                await AttachAsync(snapshot.Plan, planHash, provider, cancellationToken);
                await store.AdvanceRunAsync(restoreRunId, planHash, SnapshotRestorePhase.ValidatingStorage, null, cancellationToken);
            }
            snapshot = await store.ReadAsync(restoreRunId, cancellationToken);
            if (snapshot.Phase <= SnapshotRestorePhase.ValidatingStorage)
            {
                await ValidateStorageAsync(snapshot.Plan, planHash, cancellationToken);
                await store.AdvanceRunAsync(restoreRunId, planHash, SnapshotRestorePhase.AllNodesReady, null, cancellationToken);
            }
            snapshot = await store.ReadAsync(restoreRunId, cancellationToken);
            if (snapshot.Phase <= SnapshotRestorePhase.ReconcilingAddresses)
            {
                await store.AdvanceRunAsync(restoreRunId, planHash, SnapshotRestorePhase.ReconcilingAddresses, null, cancellationToken);
                await postAttach.ReconcileAddressesAsync(restoreRunId, cancellationToken);
                await store.AdvanceRunAsync(restoreRunId, planHash, SnapshotRestorePhase.ValidatingCluster, null, cancellationToken);
            }
            snapshot = await store.ReadAsync(restoreRunId, cancellationToken);
            if (snapshot.Phase <= SnapshotRestorePhase.ValidatingCluster)
            {
                await postAttach.ValidateClusterAsync(restoreRunId, cancellationToken);
                await store.AdvanceRunAsync(restoreRunId, planHash, SnapshotRestorePhase.Succeeded, null, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            var current = await store.ReadAsync(restoreRunId, CancellationToken.None);
            if (current.Phase is SnapshotRestorePhase.Succeeded or SnapshotRestorePhase.Failed or
                SnapshotRestorePhase.Cancelled or SnapshotRestorePhase.RecoveryRequired) throw;
            await store.AdvanceRunAsync(restoreRunId, planHash,
                current.MutationStarted ? SnapshotRestorePhase.RecoveryRequired : SnapshotRestorePhase.Cancelled,
                current.MutationStarted ? CancelledAfterMutation : null,
                CancellationToken.None);
            throw;
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            // Another Manager advanced the same durable CAS boundary. This caller made no provider
            // mutation after losing the fence and must not overwrite the current owner.
            throw;
        }
        catch
        {
            var current = await store.ReadAsync(restoreRunId, CancellationToken.None);
            if (current.Phase is SnapshotRestorePhase.Succeeded or SnapshotRestorePhase.Failed or
                SnapshotRestorePhase.Cancelled or SnapshotRestorePhase.RecoveryRequired) throw;
            await store.AdvanceRunAsync(restoreRunId, planHash,
                current.MutationStarted ? SnapshotRestorePhase.RecoveryRequired : SnapshotRestorePhase.Failed,
                current.MutationStarted ? FailedAfterMutation : FailedBeforeMutation,
                CancellationToken.None);
            throw;
        }
    }

    private async Task CloneAsync(SnapshotRestorePlan plan, string planHash, ISnapshotRestoreProvider provider,
        CancellationToken ct)
    {
        await store.AdvanceRunAsync(plan.RestoreRunId, planHash, SnapshotRestorePhase.Cloning, null, ct);
        await BoundedAsync(plan.Targets.SelectMany(target => target.Volumes.Select(volume => (target, volume))).ToArray(),
            provider.MaxParallelRequests, async item =>
            {
                var state = await StateAsync(plan.RestoreRunId, item.target.CitusGroupId, item.volume.SnapshotId, ct);
                if (state.Phase >= SnapshotRestoreVolumePhase.Cloned) return;
                var request = SnapshotRestoreRules.CloneRequest(plan, item.target, item.volume);
                if (state.Phase == SnapshotRestoreVolumePhase.Planned)
                    await store.FenceAsync(plan.RestoreRunId, planHash, item.target.CitusGroupId, item.volume.SnapshotId,
                        SnapshotRestoreVolumePhase.Planned, SnapshotRestoreVolumePhase.CloneFenced, ct);
                var found = await provider.FindCloneAsync(request, ct);
                var clone = found ?? await provider.CreateCloneAsync(request, ct);
                ValidateClone(request, clone);
                await store.RecordCloneAsync(plan.RestoreRunId, planHash, item.target.CitusGroupId,
                    item.volume.SnapshotId, clone.VolumeId, ct);
            }, ct);
    }

    private async Task AttachAsync(SnapshotRestorePlan plan, string planHash, ISnapshotRestoreProvider provider,
        CancellationToken ct)
    {
        await BoundedAsync(plan.Targets.SelectMany(target => target.Volumes.Select(volume => (target, volume))).ToArray(),
            provider.MaxParallelRequests, async item =>
            {
                var state = await StateAsync(plan.RestoreRunId, item.target.CitusGroupId, item.volume.SnapshotId, ct);
                if (state.Phase >= SnapshotRestoreVolumePhase.Attached) return;
                if (state.Phase != SnapshotRestoreVolumePhase.Cloned || string.IsNullOrWhiteSpace(state.CloneVolumeId))
                    throw new InvalidOperationException("Clone evidence is incomplete before attach.");
                var request = SnapshotRestoreRules.CloneRequest(plan, item.target, item.volume);
                var clone = await provider.GetCloneAsync(request, state.CloneVolumeId, ct);
                ValidateClone(request, clone);
                await store.FenceAsync(plan.RestoreRunId, planHash, item.target.CitusGroupId, item.volume.SnapshotId,
                    SnapshotRestoreVolumePhase.Cloned, SnapshotRestoreVolumePhase.AttachFenced, ct);
                var attachment = await provider.GetAttachmentAsync(clone.VolumeId, ct);
                if (attachment is null) attachment = await provider.AttachAsync(request, clone.VolumeId, ct);
                ValidateAttachment(request, clone.VolumeId, attachment);
                await store.AdvanceVolumeAsync(plan.RestoreRunId, planHash, item.target.CitusGroupId,
                    item.volume.SnapshotId, SnapshotRestoreVolumePhase.AttachFenced, SnapshotRestoreVolumePhase.Attached, ct);
            }, ct);
    }

    private async Task ValidateStorageAsync(SnapshotRestorePlan plan, string planHash, CancellationToken ct)
    {
        foreach (var target in plan.Targets.OrderBy(x => x.CitusGroupId))
        {
            var current = await store.ReadAsync(plan.RestoreRunId, ct);
            var bindings = new List<SnapshotStorageBinding>(target.Volumes.Count);
            foreach (var volume in target.Volumes)
            {
                var state = current.Volumes.Single(x => x.CitusGroupId == target.CitusGroupId && x.SnapshotId == volume.SnapshotId);
                if (state.Phase < SnapshotRestoreVolumePhase.Attached || string.IsNullOrWhiteSpace(state.CloneVolumeId))
                    throw new InvalidOperationException("All target volumes must attach before any node starts.");
                bindings.Add(new(volume.TargetDeviceName, state.CloneVolumeId, volume.Roles, volume.Tablespaces));
            }
            var result = await agents.ValidateAndStartIsolatedAsync(plan.RestoreRunId, planHash, target, bindings, ct);
            SnapshotRestoreRules.ValidateStorageResult(target, bindings, result);
            foreach (var volume in target.Volumes)
                await store.AdvanceVolumeAsync(plan.RestoreRunId, planHash, target.CitusGroupId, volume.SnapshotId,
                    SnapshotRestoreVolumePhase.Attached, SnapshotRestoreVolumePhase.Validated, ct);
        }
    }

    private async Task<SnapshotRestoreVolumeState> StateAsync(Guid runId, int groupId, string snapshotId, CancellationToken ct) =>
        (await store.ReadAsync(runId, ct)).Volumes.Single(x => x.CitusGroupId == groupId && x.SnapshotId == snapshotId);

    private static void ValidateClone(SnapshotCloneRequest request, SnapshotCloneVolume clone)
    {
        if (clone.SnapshotId != request.SnapshotId || clone.AvailabilityZone != request.AvailabilityZone ||
            clone.State is not ("creating" or "available" or "in-use") ||
            !clone.Tags.TryGetValue("citus-manager:restore-input-hash", out var hash) || !Fixed(hash, request.InputHash) ||
            !clone.Tags.TryGetValue("citus-manager:restore-run-id", out var run) || run != request.RestoreRunId.ToString("D"))
            throw new InvalidOperationException("Provider clone evidence is foreign, stale, or differs from the immutable plan.");
    }

    private static void ValidateAttachment(SnapshotCloneRequest request, string volumeId, SnapshotAttachment attachment)
    {
        if (attachment.VolumeId != volumeId || attachment.InstanceId != request.TargetInstanceId ||
            attachment.DeviceName != request.TargetDeviceName || attachment.State is not ("attaching" or "attached"))
            throw new InvalidOperationException("Provider attachment differs from the immutable plan.");
    }

    private static async Task BoundedAsync<T>(IReadOnlyList<T> items, int parallel,
        Func<T, Task> operation, CancellationToken ct)
    {
        if (parallel is < 1 or > 50) throw new InvalidOperationException("Snapshot restore provider concurrency is invalid.");
        using var gate = new SemaphoreSlim(parallel, parallel);
        await Task.WhenAll(items.Select(async item => { await gate.WaitAsync(ct); try { await operation(item); } finally { gate.Release(); } }));
    }

    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(left.ToUpperInvariant()),
            System.Text.Encoding.ASCII.GetBytes(right.ToUpperInvariant()));
}
