using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services.Snapshots;

public sealed record CreateSnapshotRestorePlanRequest(
    Guid RequestId, Guid BackupRunId, Guid TargetClusterId, Guid ProviderProfileId,
    bool ProductionSourceAcknowledged, bool NetworkIsolationAcknowledged,
    IReadOnlyList<SnapshotRestoreTarget> Targets);

public sealed record SnapshotRestorePlanResponse(
    Guid RestoreRunId, string PlanHash, SnapshotRestorePlan Plan, DateTimeOffset CreatedAt);

public interface ISnapshotRestorePlanService
{
    Task<SnapshotRestorePlanResponse> CreateAsync(CreateSnapshotRestorePlanRequest request,
        Guid actorId, CancellationToken cancellationToken);
}

/// <summary>Verifies the committed signed manifest and atomically creates the immutable restore journal.</summary>
public sealed class SnapshotRestorePlanService(
    ControlDbContext db, IManifestKeyResolver keys, TimeProvider time, IRecoveryFeatureGate featureGate) : ISnapshotRestorePlanService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<SnapshotRestorePlanResponse> CreateAsync(CreateSnapshotRestorePlanRequest request,
        Guid actorId, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.BackupRunId == Guid.Empty || request.TargetClusterId == Guid.Empty ||
            request.ProviderProfileId == Guid.Empty || actorId == Guid.Empty || !request.ProductionSourceAcknowledged ||
            !request.NetworkIsolationAcknowledged)
            throw new InvalidOperationException("Explicit production-source and network-isolation acknowledgements are required.");
        var existing = await db.RestoreRuns.AsNoTracking().SingleOrDefaultAsync(x =>
            x.PlanRequestId == request.RequestId && x.Engine == BackupEngine.CoordinatedSnapshot, ct);
        if (existing is not null)
        {
            var frozen = JsonSerializer.Deserialize<SnapshotRestorePlan>(existing.RestorePlanJson!, Json)
                ?? throw new InvalidOperationException("Existing snapshot restore plan is invalid.");
            return new(existing.Id, existing.RestorePlanHash!, frozen, existing.CreatedAt);
        }

        var backup = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.BackupRunId, ct)
            ?? throw new KeyNotFoundException("Coordinated snapshot backup run not found.");
        await featureGate.EnsureNewWorkAllowedAsync(BackupEngine.CoordinatedSnapshot, backup.ClusterId, ct);
        await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        var source = await db.Clusters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == backup.ClusterId, ct)
            ?? throw new InvalidOperationException("Snapshot source cluster is unavailable.");
        var target = await db.Clusters.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == request.TargetClusterId && x.IsEnabled, ct)
            ?? throw new InvalidOperationException("Snapshot restore target cluster is unavailable.");
        if (backup.Engine != BackupEngine.CoordinatedSnapshot || backup.Status != BackupRunStatus.Succeeded ||
            !backup.RecoverySetComplete || backup.Restorability is not (BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed) ||
            string.IsNullOrWhiteSpace(backup.ManifestJson) || string.IsNullOrWhiteSpace(backup.ManifestHmac))
            throw new InvalidOperationException("Coordinated snapshot backup is not restore eligible.");

        var manifestBytes = Encoding.UTF8.GetBytes(backup.ManifestJson);
        var manifest = new ManifestV2Reader(keys, new ManifestReadLimits { MaxNodes = RecoveryScaleGuards.MaximumMandatoryGroups }).Read(manifestBytes);
        if (manifest.BackupId != backup.Id || manifest.Cluster.ClusterId != source.Id ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(manifest.Signature.Value),
                Encoding.UTF8.GetBytes(backup.ManifestHmac)))
            throw new ManifestIntegrityException("Committed snapshot manifest binding is invalid.");

        var restoreId = Guid.NewGuid();
        var manifestHash = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        var plan = SnapshotRestoreRules.CreatePlan(manifest, manifestHash, request.RequestId, restoreId,
            target.Id, request.ProviderProfileId, request.Targets, true);
        var planHash = SnapshotRestoreRules.PlanHash(plan);
        var volumeStates = plan.Targets.SelectMany(node => node.Volumes.Select(volume =>
            new SnapshotRestoreVolumeState(node.CitusGroupId, volume.SnapshotId, volume.SourceVolumeId,
                volume.TargetDeviceName, SnapshotRestoreVolumePhase.Planned, null, null))).ToArray();
        var state = new SnapshotRestoreState(plan, planHash, SnapshotRestorePhase.Planned, volumeStates, false, false, null);
        var now = time.GetUtcNow();
        var run = new RestoreRun
        {
            Id = restoreId,
            BackupRunId = backup.Id,
            SourceClusterId = source.Id,
            TargetClusterId = target.Id,
            Engine = BackupEngine.CoordinatedSnapshot,
            Status = RestoreRunStatus.Planned,
            RestorePlanJson = JsonSerializer.Serialize(plan, Json),
            RestorePlanHash = planHash,
            PlanRequestId = request.RequestId,
            PlanScopeKey = $"snapshot:{backup.Id:N}:{target.Id:N}",
            NetworkIsolationAcknowledged = true,
            MaintenanceAcknowledged = true,
            RequestedBy = actorId,
            CurrentPhase = SnapshotRestorePhase.Planned.ToString(),
            CreatedAt = now,
            Steps = [new RestoreRunStep { Sequence = 1, Name = ControlDbSnapshotRestoreStateStore.StepName,
                Status = SnapshotRestorePhase.Planned.ToString(), DetailJson = JsonSerializer.Serialize(state, Json),
                StartedAt = now, HeartbeatAt = now }]
        };
        if (await db.RestoreRuns.AsNoTracking().AnyAsync(x => x.PlanScopeKey == run.PlanScopeKey, ct))
            throw new InvalidOperationException("An immutable plan already owns this snapshot/target scope.");
        db.RestoreRuns.Add(run);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "snapshot-restore.plan", "restore-run", run.Id,
            new
            {
                backupRunId = backup.Id,
                sourceClusterId = source.Id,
                targetClusterId = target.Id,
                planHash,
                groups = plan.Targets.Count
            }));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var raced = await db.RestoreRuns.AsNoTracking().SingleOrDefaultAsync(x =>
                x.PlanRequestId == request.RequestId && x.Engine == BackupEngine.CoordinatedSnapshot, ct);
            if (raced is null) throw new InvalidOperationException("Another immutable plan owns this snapshot/target scope.");
            var frozen = JsonSerializer.Deserialize<SnapshotRestorePlan>(raced.RestorePlanJson!, Json)!;
            return new(raced.Id, raced.RestorePlanHash!, frozen, raced.CreatedAt);
        }
        return new(run.Id, planHash, plan, now);
    }
}
