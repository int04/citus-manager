using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using CaptureWalCoverageProbePayloadV1 = CitusManager.Contracts.CaptureWalCoverageProbePayloadV1;
using CaptureWalCoverageProbeResultV1 = CitusManager.Contracts.CaptureWalCoverageProbeResultV1;

namespace CitusManager.Services;

public sealed class PhysicalRecoveryPointReconciliationOptions
{
    public const string SectionName = "Backup:RecoveryPointReconciliation";
    public bool Enabled { get; set; } = true;
    public int InitialDelaySeconds { get; set; } = 45;
    public int IntervalMinutes { get; set; } = 30;
    public int EvidenceFreshnessMinutes { get; set; } = 120;
    public int MaxPointsPerSweep { get; set; } = 50;
    public int MaxGroupsPerPoint { get; set; } = 50;
}

public sealed record PhysicalRecoveryPointReconciliationOutcome(
    Guid RecoveryPointId, bool Executed, bool Busy, BackupRestorability Status,
    bool Degraded, string? Reason);

public interface IPhysicalRecoveryPointReconciliationService
{
    Task<IReadOnlyList<PhysicalRecoveryPointReconciliationOutcome>> ReconcileDueAsync(CancellationToken cancellationToken);
    Task<PhysicalRecoveryPointReconciliationOutcome> ReconcileAsync(Guid recoveryPointId, CancellationToken cancellationToken);
}

internal enum RecoveryPointEvidenceDecision { Healthy, Inconclusive, Invalid, Expired }
internal sealed record ExactWalRevalidation(RecoveryPointEvidenceDecision Decision, Guid? JobId, DateTimeOffset? CoveredAt);

internal static class PhysicalRecoveryPointReconciliationRules
{
    public static bool IsTerminal(BackupRestorability status) =>
        status is BackupRestorability.Invalid or BackupRestorability.Expired;

    public static bool IsOrdinarySweepEligible(BackupRestorability status) =>
        status is BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed;

    public static void EnsureRestoreEligible(ClusterRecoveryPoint? point, DateTimeOffset now, TimeSpan freshness)
    {
        if (point is null || point.Restorability is not (BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed) ||
            point.ReconciliationDegraded || point.LastReconciledAt is null || now - point.LastReconciledAt > freshness ||
            point.ExpiresAt is { } expiry && expiry <= now)
            throw new InvalidOperationException("Physical recovery point is invalid, expired, degraded, or lacks fresh dependency evidence.");
    }

    public static BackupRestorability Transition(BackupRestorability current, RecoveryPointEvidenceDecision decision) => decision switch
    {
        RecoveryPointEvidenceDecision.Invalid when current is BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed
            => BackupRestorability.Invalid,
        RecoveryPointEvidenceDecision.Expired when current != BackupRestorability.Invalid => BackupRestorability.Expired,
        _ => current
    };
}

public sealed class PhysicalRecoveryPointReconciliationService(
    IServiceScopeFactory scopes,
    IPhysicalBackupLeaseService leases,
    IBackupStorageProviderFactory storageFactory,
    IBackupSecretProtector secrets,
    IManifestKeyResolver keyResolver,
    IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter completionWaiter,
    IOptions<PhysicalRecoveryPointReconciliationOptions> configured,
    TimeProvider timeProvider,
    ILogger<PhysicalRecoveryPointReconciliationService> logger)
    : IPhysicalRecoveryPointReconciliationService
{
    internal const string AlertPrefix = "physical-recovery-point:";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly PhysicalRecoveryPointReconciliationOptions _options = configured.Value;

    public async Task<IReadOnlyList<PhysicalRecoveryPointReconciliationOutcome>> ReconcileDueAsync(CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var limit = Math.Clamp(_options.MaxPointsPerSweep, 1, 50);
        var ids = await db.ClusterRecoveryPoints.AsNoTracking()
            .Where(x => x.Engine == BackupEngine.PhysicalPitr &&
                (x.Restorability == BackupRestorability.RecoverySetValidated ||
                 x.Restorability == BackupRestorability.RestoreDrillPassed) &&
                (x.NextReconcileAt == null || x.NextReconcileAt <= now))
            .OrderBy(x => x.NextReconcileAt ?? DateTimeOffset.UnixEpoch)
            .ThenBy(x => x.LastReconciledAt ?? DateTimeOffset.UnixEpoch).ThenBy(x => x.Id)
            .Take(limit).Select(x => x.Id).ToArrayAsync(ct);
        var outcomes = new List<PhysicalRecoveryPointReconciliationOutcome>(ids.Length);
        foreach (var id in ids) outcomes.Add(await ReconcileAsync(id, ct));
        return outcomes;
    }

    public async Task<PhysicalRecoveryPointReconciliationOutcome> ReconcileAsync(Guid pointId, CancellationToken ct)
    {
        if (pointId == Guid.Empty) throw new ArgumentException("Recovery point identity is required.", nameof(pointId));
        await using (var preflightScope = scopes.CreateAsyncScope())
        {
            var preflightDb = preflightScope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var existing = await preflightDb.ClusterRecoveryPoints.AsNoTracking()
                .Where(x => x.Id == pointId)
                .Select(x => new { x.Restorability, x.ReconciliationDegraded, x.ReconciliationReason })
                .SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Recovery point not found.");
            if (PhysicalRecoveryPointReconciliationRules.IsTerminal(existing.Restorability))
                return new(pointId, false, false, existing.Restorability,
                    existing.ReconciliationDegraded, existing.ReconciliationReason);
        }
        var owner = $"point-reconcile-{Guid.NewGuid():N}";
        await using var lease = await leases.TryAcquireAsync($"recovery-point-reconcile:{pointId:N}", pointId, owner, ct);
        if (lease is null) return new(pointId, false, true, BackupRestorability.Unknown, false, null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        try { return await ReconcileLeasedAsync(pointId, linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Recovery point {RecoveryPointId} reconciliation was inconclusive.", pointId);
            return await PersistAsync(pointId, RecoveryPointEvidenceDecision.Inconclusive,
                "Dependency evidence could not be conclusively revalidated.", null, CancellationToken.None);
        }
    }

    private async Task<PhysicalRecoveryPointReconciliationOutcome> ReconcileLeasedAsync(Guid pointId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var point = await db.ClusterRecoveryPoints.AsNoTracking().Include(x => x.Nodes).ThenInclude(x => x.NodeBackupSet)
            .Include(x => x.BackupRun!).ThenInclude(x => x!.DestinationCopies)
            .SingleOrDefaultAsync(x => x.Id == pointId, ct) ?? throw new KeyNotFoundException("Recovery point not found.");
        var now = timeProvider.GetUtcNow();
        if (PhysicalRecoveryPointReconciliationRules.IsTerminal(point.Restorability))
            return new(point.Id, true, false, point.Restorability, point.ReconciliationDegraded, point.ReconciliationReason);
        if (point.ExpiresAt is { } explicitExpiry && explicitExpiry <= now ||
            point.ExpiresAt is null && !point.BackupRun!.IsPinned && RetentionExpired(point.BackupRun.PolicySnapshotJson, point.CreatedAt, now))
            return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Expired,
                "Recovery point passed its explicit retention age policy.", new { checkedAt = now }, ct);

        var maxGroups = Math.Clamp(_options.MaxGroupsPerPoint, 1, RecoveryScaleGuards.MaximumMandatoryGroups);
        if (point.Nodes.Count is < 1 || point.Nodes.Count > maxGroups || point.Nodes.Count != point.MandatoryGroupCount ||
            point.CoveredGroupCount != point.MandatoryGroupCount || point.Nodes.Select(x => x.CitusGroupId).Distinct().Count() != point.Nodes.Count)
            return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                "Recovery-point topology or coverage mapping no longer matches committed evidence.", new { checkedAt = now }, ct);

        ManifestV2 manifest;
        try
        {
            manifest = await ReadRequiredManifestAsync(point, ct);
        }
        catch (ManifestIntegrityException)
        {
            return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                "Required recovery manifest is missing or failed integrity validation.", new { checkedAt = now }, ct);
        }
        catch (FileNotFoundException)
        {
            return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                "Required recovery manifest is missing or failed integrity validation.", new { checkedAt = now }, ct);
        }

        if (!ManifestMatches(point, manifest))
            return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                "Signed manifest topology or dependency mapping does not match the committed point.", new { checkedAt = now }, ct);

        var freshness = TimeSpan.FromMinutes(Math.Clamp(_options.EvidenceFreshnessMinutes, 5, 1440));
        var groupEvidence = new List<object>(point.Nodes.Count);
        foreach (var node in point.Nodes.OrderBy(x => x.CitusGroupId))
        {
            var set = node.NodeBackupSet;
            if (set is null || set.ClusterId != point.ClusterId || set.CitusGroupId != node.CitusGroupId ||
                set.Origin != NodeBackupSetOrigin.ManagerCreated || set.SystemIdentifier != node.SystemIdentifier ||
                set.TimelineId != node.TimelineId ||
                set.Provider != "PgBackRest" || string.IsNullOrWhiteSpace(set.ProviderRepositoryId) ||
                string.IsNullOrWhiteSpace(set.ProviderStanza) || string.IsNullOrWhiteSpace(set.ProviderBackupSetId))
                return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                    "A referenced exact provider backup set is missing or has identity drift.", new { checkedAt = now, group = node.CitusGroupId }, ct);
            var observation = await db.NodeBackupSetReconciliationObservations.AsNoTracking()
                .Where(x => x.NodeBackupSetId == set.Id).OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.Id)
                .FirstOrDefaultAsync(ct);
            if (observation is null || now - observation.ObservedAt > freshness)
                return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Inconclusive,
                    "Provider evidence is stale or temporarily unavailable; reconciliation will retry.",
                    new { checkedAt = now, group = node.CitusGroupId }, ct);
            if (!observation.ExistsAtProvider)
                return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                    "A referenced exact provider backup set no longer exists.", new { checkedAt = now, group = node.CitusGroupId }, ct);
            if (!set.IsCurrentlyAvailable)
                return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Inconclusive,
                    "Provider inventory is temporarily unavailable; reconciliation will retry.",
                    new { checkedAt = now, group = node.CitusGroupId }, ct);
            if (observation.SystemIdentifierDrifted || observation.TimelineDrifted || observation.PostgresMajorDrifted ||
                observation.WalGapDetected || observation.ObservedSystemIdentifier != node.SystemIdentifier ||
                observation.ObservedTimelineId != node.TimelineId || observation.ObservedPostgresMajor != set.PostgresMajor)
                return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Invalid,
                    observation.WalGapDetected ? "A WAL archive gap was detected for a referenced recovery set." :
                    "PostgreSQL physical identity drift was detected for a referenced recovery set.",
                    new { checkedAt = now, group = node.CitusGroupId }, ct);
            var exact = await RevalidateExactWalAsync(db, point, node, set, now, ct);
            if (exact.Decision == RecoveryPointEvidenceDecision.Invalid)
                return await PersistAsync(point.Id, exact.Decision,
                    "The exact historical WAL archive segment required by this point is unavailable.",
                    new { checkedAt = now, group = node.CitusGroupId, exact.JobId }, ct);
            if (exact.Decision == RecoveryPointEvidenceDecision.Inconclusive)
                return await PersistAsync(point.Id, exact.Decision,
                    "Exact WAL archive evidence could not be conclusively refreshed; reconciliation will retry.",
                    new { checkedAt = now, group = node.CitusGroupId, exact.JobId }, ct);
            groupEvidence.Add(new { group = node.CitusGroupId, backupSetId = set.Id,
                observationId = observation.Id, observation.ObservedAt, exact.JobId, exact.CoveredAt,
                segment = node.WalCoverageSegment });
        }
        return await PersistAsync(point.Id, RecoveryPointEvidenceDecision.Healthy, null,
            new { checkedAt = now, groups = groupEvidence }, ct);
    }

    private async Task<ExactWalRevalidation> RevalidateExactWalAsync(ControlDbContext db,
        ClusterRecoveryPoint point, ClusterRecoveryPointNode node, NodeBackupSet set,
        DateTimeOffset now, CancellationToken ct)
    {
        var runNode = await db.BackupRunNodes.AsNoTracking().Where(x => x.BackupRunId == point.BackupRunId &&
                x.CitusGroupId == node.CitusGroupId && x.AgentId != null && x.InstanceId != "")
            .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        if (runNode?.AgentId is null) return new(RecoveryPointEvidenceDecision.Invalid, null, null);
        var instance = await db.BackupAgentInstances.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AgentId == runNode.AgentId && x.InstanceId == runNode.InstanceId, ct);
        if (instance is null) return new(RecoveryPointEvidenceDecision.Inconclusive, null, null);
        var payload = new CaptureWalCoverageProbePayloadV1(runNode.InstanceId, set.ProviderRepositoryId,
            set.ProviderStanza, node.SystemIdentifier, node.TimelineId, set.PostgresMajor,
            point.CoordinatorRestorePointLsn, runNode.Id, false, 5, 250,
            node.WalCoverageProbeLsn, node.WalCoverageSegment);
        var bucket = now.UtcTicks / TimeSpan.FromMinutes(Math.Clamp(_options.IntervalMinutes, 5, 1440)).Ticks;
        var jobId = await protocol.QueueAsync(new(runNode.AgentId.Value, instance.Id,
            BackupAgentOperation.CaptureWalCoverageProbe, 1, JsonSerializer.SerializeToElement(payload, JsonOptions),
            $"point-wal-revalidate:{point.Id:N}:{node.CitusGroupId}:{bucket}", 1), ct);
        var job = await completionWaiter.WaitAsync(jobId, readCt => ReadJobAsync(jobId, readCt),
            TimeSpan.FromMinutes(1), ct);
        if (job.Status != NodeOperationStatus.Succeeded || job.ResultJson is null)
            return new(job.SafeError == "The required historical WAL archive segment is unavailable."
                ? RecoveryPointEvidenceDecision.Invalid : RecoveryPointEvidenceDecision.Inconclusive, jobId, null);
        CaptureWalCoverageProbeResultV1 result;
        try { result = JsonSerializer.Deserialize<CaptureWalCoverageProbeResultV1>(job.ResultJson, JsonOptions)!; }
        catch (JsonException) { return new(RecoveryPointEvidenceDecision.Invalid, jobId, null); }
        var bindingValid = result is not null && result.InstanceId == runNode.InstanceId && result.RepositoryId == set.ProviderRepositoryId &&
            result.Stanza == set.ProviderStanza && result.BackupRunNodeId == runNode.Id &&
            result.CoordinatorRestorePointLsn == point.CoordinatorRestorePointLsn &&
            result.ProbeLsn == node.WalCoverageProbeLsn && result.ProbeSegment == node.WalCoverageSegment &&
            result.SystemIdentifier == node.SystemIdentifier && result.TimelineId == node.TimelineId &&
            result.PostgresMajor == set.PostgresMajor && WalEvidenceCovered(result.ProbeSegment, result.ArchiveMin, result.ArchiveMax);
        var valid = bindingValid && result!.CoverageProven;
        return new(valid ? RecoveryPointEvidenceDecision.Healthy : RecoveryPointEvidenceDecision.Invalid,
            jobId, valid ? result!.CoveredAt : null);
    }

    private async Task<BackupAgentJob> ReadJobAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ControlDbContext>().BackupAgentJobs.AsNoTracking()
            .SingleAsync(x => x.Id == id, ct);
    }

    private async Task<ManifestV2> ReadRequiredManifestAsync(ClusterRecoveryPoint point, CancellationToken ct)
    {
        var copy = point.BackupRun?.DestinationCopies.OrderBy(x => x.StorageProfileId).FirstOrDefault()
            ?? throw new ManifestIntegrityException("Required manifest destination is unavailable.");
        if (!copy.ManifestCommitted || copy.Status != BackupCopyStatus.Succeeded)
            throw new ManifestIntegrityException("Required manifest destination is not committed.");
        StorageProfileVersion snapshot;
        try { snapshot = JsonSerializer.Deserialize<StorageProfileVersion>(secrets.Unprotect(copy.ProtectedStorageSnapshot), JsonOptions)!; }
        catch (Exception ex) { throw new ManifestIntegrityException("Required manifest storage binding is invalid.", ex); }
        if (snapshot is null || snapshot.StorageProfileId != copy.StorageProfileId || snapshot.Version != copy.StorageProfileVersion)
            throw new ManifestIntegrityException("Required manifest storage binding is invalid.");
        var storage = storageFactory.Create(snapshot);
        var path = PhysicalRecoveryPointManifestService.ManifestPath(point.ClusterId, point.Id);
        if (!await storage.ExistsAsync(path, ct)) throw new FileNotFoundException("Required manifest is missing.");
        await using var stream = await storage.OpenReadAsync(path, ct);
        var manifest = await new ManifestV2Reader(keyResolver, new ManifestReadLimits { MaxNodes = RecoveryScaleGuards.MaximumMandatoryGroups }).ReadAsync(stream, ct);
        if (!string.Equals(manifest.Signature.Value, point.ManifestHmac, StringComparison.Ordinal) ||
            !string.Equals(JsonSerializer.Serialize(manifest, JsonOptions), JsonSerializer.Serialize(
                new ManifestV2Reader(keyResolver, new ManifestReadLimits { MaxNodes = RecoveryScaleGuards.MaximumMandatoryGroups }).Read(
                    System.Text.Encoding.UTF8.GetBytes(point.ManifestJson)), JsonOptions), StringComparison.Ordinal))
            throw new ManifestIntegrityException("Required manifest differs from the committed control-plane copy.");
        return manifest;
    }

    internal static bool ManifestMatches(ClusterRecoveryPoint point, ManifestV2 manifest)
    {
        if (manifest.BackupId != point.Id || manifest.Cluster.ClusterId != point.ClusterId ||
            manifest.Cluster.TopologyFingerprint != point.TopologyFingerprint || manifest.RecoveryPoint is null ||
            manifest.RecoveryPoint.CoordinatorLsn != point.CoordinatorRestorePointLsn ||
            manifest.RecoverySet.MandatoryGroupCount != point.MandatoryGroupCount ||
            manifest.RecoverySet.CoveredGroupCount != point.CoveredGroupCount || !manifest.RecoverySet.Complete ||
            manifest.RecoverySet.Nodes.Count != point.Nodes.Count) return false;
        return point.Nodes.All(node => manifest.RecoverySet.Nodes.SingleOrDefault(x => x.CitusGroupId == node.CitusGroupId) is { } item &&
            item.SystemIdentifier == node.SystemIdentifier && item.TimelineId == node.TimelineId &&
            item.WalCoverageProbeLsn == node.WalCoverageProbeLsn && item.WalCoverageSegment == node.WalCoverageSegment &&
            node.NodeBackupSet is { } set && item.Provider == set.Provider && item.RepositoryId == set.ProviderRepositoryId &&
            item.Stanza == set.ProviderStanza && item.BackupSetId == set.ProviderBackupSetId && item.PostgresMajor == set.PostgresMajor &&
            item.ProviderMetadataSha256 == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(set.ProviderMetadataJson ?? string.Empty))));
    }

    internal static bool WalEvidenceCovered(string? segment, string? archiveStart, string? archiveStop) =>
        segment is { Length: 24 } && archiveStart is { Length: 24 } && archiveStop is { Length: 24 } &&
        string.CompareOrdinal(archiveStart, segment) <= 0 && string.CompareOrdinal(segment, archiveStop) <= 0;

    internal static bool RetentionExpired(string policyJson, DateTimeOffset createdAt, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(policyJson);
            if (!doc.RootElement.TryGetProperty("retentionMaxAgeDays", out var value) || !value.TryGetInt32(out var days) || days <= 0) return false;
            return createdAt.AddDays(Math.Clamp(days, 1, 36500)) <= now;
        }
        catch (JsonException) { return false; }
    }

    private async Task<PhysicalRecoveryPointReconciliationOutcome> PersistAsync(Guid pointId,
        RecoveryPointEvidenceDecision decision, string? reason, object? evidence, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var point = await db.ClusterRecoveryPoints.Include(x => x.BackupRun).SingleAsync(x => x.Id == pointId, ct);
        var now = timeProvider.GetUtcNow(); var old = point.Restorability;
        // A concurrent sweep may have terminalized the point after this caller's preflight.
        // Terminal evidence is immutable; never clear/replace it or touch its alert cadence.
        if (PhysicalRecoveryPointReconciliationRules.IsTerminal(old))
            return new(point.Id, true, false, old, point.ReconciliationDegraded, point.ReconciliationReason);
        point.Restorability = PhysicalRecoveryPointReconciliationRules.Transition(old, decision);
        // Invalid/Expired are terminal here: a healthy sweep never silently promotes them.
        point.ReconciliationDegraded = decision == RecoveryPointEvidenceDecision.Inconclusive;
        point.ReconciliationReason = reason;
        point.ReconciliationEvidenceJson = evidence is null ? null : JsonSerializer.Serialize(evidence, JsonOptions);
        point.LastReconciledAt = now;
        point.ReconciliationFailureCount = decision == RecoveryPointEvidenceDecision.Healthy ? 0 : point.ReconciliationFailureCount + 1;
        point.NextReconcileAt = now.Add(TimeSpan.FromMinutes(decision == RecoveryPointEvidenceDecision.Inconclusive ? 5 :
            Math.Clamp(_options.IntervalMinutes, 5, 1440)));
        point.ValidatedAt = decision == RecoveryPointEvidenceDecision.Healthy && old is BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed
            ? now : point.ValidatedAt;
        point.Version++;
        if (point.BackupRun is not null && point.Restorability is BackupRestorability.Invalid or BackupRestorability.Expired)
        {
            point.BackupRun.Restorability = point.Restorability;
            point.BackupRun.RecoverySetComplete = false;
            point.BackupRun.CurrentPhase = point.Restorability.ToString();
            point.BackupRun.Version++;
        }
        if (point.Restorability != old)
        {
            db.AuditEvents.Add(ClusterService.Audit(null, $"backup.recovery-point.{point.Restorability.ToString().ToLowerInvariant()}",
                "cluster-recovery-point", point.Id, new { previous = old.ToString(), reason }));
            await OpenAlertOnceAsync(db, point, reason ?? "Recovery point is no longer eligible for restore.", now, ct);
        }
        await db.SaveChangesAsync(ct);
        return new(point.Id, true, false, point.Restorability, point.ReconciliationDegraded, point.ReconciliationReason);
    }

    private static async Task OpenAlertOnceAsync(ControlDbContext db, ClusterRecoveryPoint point,
        string reason, DateTimeOffset now, CancellationToken ct)
    {
        var fingerprint = $"{AlertPrefix}{point.Id:N}";
        var alert = await db.Alerts.SingleOrDefaultAsync(x => x.ClusterId == point.ClusterId &&
            x.Fingerprint == fingerprint && x.State != AlertState.Resolved, ct);
        if (alert is null) db.Alerts.Add(new AlertRecord { ClusterId = point.ClusterId, Fingerprint = fingerprint,
            Title = "Physical recovery point is not restorable", Detail = reason, Severity = AlertSeverity.Critical,
            FirstSeenAt = now, LastSeenAt = now });
        else { alert.LastSeenAt = now; alert.Detail = reason; }
    }
}

public sealed class PhysicalRecoveryPointReconciliationWorker(
    IServiceScopeFactory scopes,
    IOptions<PhysicalRecoveryPointReconciliationOptions> configured,
    TimeProvider timeProvider,
    ILogger<PhysicalRecoveryPointReconciliationWorker> logger) : BackgroundService
{
    private readonly PhysicalRecoveryPointReconciliationOptions _options = configured.Value;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled) return;
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_options.InitialDelaySeconds, 0, 3600)), timeProvider, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(_options.IntervalMinutes, 5, 1440)), timeProvider);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IPhysicalRecoveryPointReconciliationService>()
                    .ReconcileDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Physical recovery-point reconciliation sweep failed."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
