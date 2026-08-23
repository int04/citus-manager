using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed record PhysicalRestoreTargetMappingV1(
    int CitusGroupId, Guid TargetAgentId, string TargetInstanceId,
    string ExpectedDataDirectoryHash, string TargetServiceId,
    IReadOnlyList<string> ExpectedTablespaceLocationHashes,
    IReadOnlyList<string>? TargetTablespaceMappingIds = null);

public sealed record CreatePhysicalRestorePlanRequestV1(
    int SchemaVersion, Guid RequestId, Guid RecoveryPointId, Guid TargetClusterId,
    IReadOnlyList<PhysicalRestoreTargetMappingV1> Mappings,
    bool ProductionSourceAcknowledged, bool NetworkIsolationAcknowledged,
    bool CrossClusterRelocationAcknowledged, bool SameClusterOverwriteAcknowledged);

public sealed record PhysicalRestorePlanNodeV1(
    int CitusGroupId, string LogicalRole, Guid SourceBackupSetId,
    string Provider, string RepositoryId, string Stanza, string BackupSetId,
    string SourceSystemIdentifier, int SourceTimelineId, int PostgresMajor,
    Guid TargetAgentId, string TargetHostId, string TargetInstanceId,
    string TargetServiceId, string TargetDataDirectoryHash,
    string TargetSystemIdentifier, int TargetTimelineId,
    IReadOnlyList<string> TargetTablespaceLocationHashes,
    DateTimeOffset TargetIdentityObservedAt,
    IReadOnlyList<string>? TargetTablespaceMappingIds = null,
    int? SourceCitusNodeId = null, string? SourceHost = null, int? SourcePort = null,
    string? TargetEndpointHost = null, int? TargetEndpointPort = null);

public sealed record PhysicalRestorePlanV1(
    int SchemaVersion, Guid RecoveryPointId, Guid SourceClusterId, Guid TargetClusterId,
    string RecoveryPointName, string CoordinatorRestorePointLsn,
    string ManifestSha256, string TopologyFingerprint,
    int RequiredPostgresMajor, string RequiredCitusVersion,
    bool RelocationRequired, bool NetworkIsolationRequired,
    DateTimeOffset RecoveryPointLastReconciledAt, string RequestSha256,
    IReadOnlyList<PhysicalRestorePlanNodeV1> Nodes);

public sealed record PhysicalRestorePlanResponseV1(
    Guid RestoreRunId, string Status, string PlanHash, Guid RecoveryPointId,
    Guid SourceClusterId, Guid TargetClusterId, bool RelocationRequired,
    DateTimeOffset CreatedAt, DateTimeOffset ConfirmationExpiresAt,
    string ConfirmationPhrase, IReadOnlyList<PhysicalRestorePlanNodeV1> Nodes);

public interface IPhysicalRestorePlanService
{
    Task<PhysicalRestorePlanResponseV1> CreateAsync(
        CreatePhysicalRestorePlanRequestV1 request, Guid actorId, CancellationToken cancellationToken);
    Task<bool> VerifyAndConsumeConfirmationAsync(
        Guid restoreRunId, string confirmationPhrase, Guid actorId, CancellationToken cancellationToken);
}

/// <summary>
/// READ/WRITE control-plane preflight only. It freezes verified evidence but never queues an agent job,
/// stops PostgreSQL, mutates a data directory, or starts restore execution.
/// </summary>
public sealed class PhysicalRestorePlanService(
    ControlDbContext db,
    IBackupStorageProviderFactory storageFactory,
    IBackupSecretProtector secrets,
    IManifestKeyResolver manifestKeys,
    IConfiguration configuration,
    TimeProvider timeProvider,
    IRecoveryFeatureGate featureGate) : IPhysicalRestorePlanService
{
    private const int MaximumGroups = RecoveryScaleGuards.MaximumMandatoryGroups;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PhysicalRestorePlanResponseV1> CreateAsync(
        CreatePhysicalRestorePlanRequestV1 request, Guid actorId, CancellationToken ct)
    {
        ValidateRequest(request, actorId);
        var now = timeProvider.GetUtcNow();
        var requestDigest = RequestDigest(request, actorId);
        var existing = await db.RestoreRuns.AsNoTracking().Include(x => x.Nodes)
            .SingleOrDefaultAsync(x => x.PlanRequestId == request.RequestId, ct);
        if (existing is not null) return ExistingResponse(existing, requestDigest);
        if (await db.RestoreRuns.AsNoTracking().AnyAsync(x => x.PlanScopeKey ==
            $"physical:{request.RecoveryPointId:N}:{request.TargetClusterId:N}", ct))
            throw new InvalidOperationException("An immutable plan already owns this recovery-point/target scope.");

        var point = await db.ClusterRecoveryPoints.AsNoTracking()
            .Include(x => x.BackupRun!).ThenInclude(x => x!.DestinationCopies)
            .Include(x => x.Nodes).ThenInclude(x => x.NodeBackupSet).ThenInclude(x => x!.ReconciliationObservations)
            .SingleOrDefaultAsync(x => x.Id == request.RecoveryPointId, ct)
            ?? throw new KeyNotFoundException("Physical recovery point not found.");
        await featureGate.EnsureNewWorkAllowedAsync(Domain.BackupEngine.PhysicalPitr, point.ClusterId, ct);
        await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        var freshness = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue(
            "Backup:RecoveryPointReconciliation:EvidenceFreshnessMinutes", 120), 5, 1440));
        PhysicalRecoveryPointReconciliationRules.EnsureRestoreEligible(point, now, freshness);
        if (point.Engine != Domain.BackupEngine.PhysicalPitr || point.BackupRun is null ||
            point.MandatoryGroupCount is < 1 or > MaximumGroups || point.Nodes.Count != point.MandatoryGroupCount)
            throw new InvalidOperationException("Recovery point is not a complete physical recovery set.");

        var source = await db.Clusters.AsNoTracking().SingleAsync(x => x.Id == point.ClusterId, ct);
        var target = await db.Clusters.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == request.TargetClusterId && x.IsEnabled, ct)
            ?? throw new InvalidOperationException("Target cluster is unavailable.");
        var relocation = source.Id != target.Id;
        if (!request.ProductionSourceAcknowledged || !request.NetworkIsolationAcknowledged)
            throw new InvalidOperationException("Production-source and isolated-target acknowledgements are required.");
        if (relocation && !request.CrossClusterRelocationAcknowledged)
            throw new InvalidOperationException("Cross-cluster relocation must be explicitly acknowledged.");
        if (!relocation && (!request.SameClusterOverwriteAcknowledged ||
            !configuration.GetValue<bool>("Backup:AllowSameClusterPhysicalRestore")))
            throw new InvalidOperationException("Same-cluster physical restore is disabled or lacks explicit overwrite acknowledgement.");

        var manifest = await ReadAndVerifyManifestAsync(point, ct);
        if (!PhysicalRecoveryPointReconciliationRules.IsOrdinarySweepEligible(point.Restorability) ||
            !PhysicalRecoveryPointReconciliationService.ManifestMatches(point, manifest) ||
            manifest.Validation is not { PreflightPassed: true, WalCoveragePassed: true, ArtifactValidationPassed: true } ||
            manifest.Compatibility.RequiredPostgresMajor != manifest.Cluster.PostgresMajor ||
            !manifest.Compatibility.PhysicalRestoreRequiresSamePostgresMajor)
            throw new InvalidOperationException("Signed physical manifest is not restore eligible.");
        EnsureCompatibility(target, manifest);
        ValidateMappingShape(request.Mappings, manifest);

        var mappings = request.Mappings.OrderBy(x => x.CitusGroupId).ToArray();
        var agentIds = mappings.Select(x => x.TargetAgentId).Distinct().ToArray();
        var agents = await db.BackupAgentRegistrations.AsNoTracking().Include(x => x.Instances)
            .Where(x => agentIds.Contains(x.Id)).ToArrayAsync(ct);
        var planNodes = new List<PhysicalRestorePlanNodeV1>(mappings.Length);
        foreach (var mapping in mappings)
        {
            var sourceNode = point.Nodes.Single(x => x.CitusGroupId == mapping.CitusGroupId);
            var manifestNode = manifest.RecoverySet.Nodes.Single(x => x.CitusGroupId == mapping.CitusGroupId);
            var topologyNode = ReadSignedTopologyNode(manifest, mapping.CitusGroupId);
            EnsureProviderEvidence(sourceNode, manifestNode, now, freshness);
            var agent = agents.SingleOrDefault(x => x.Id == mapping.TargetAgentId)
                ?? throw new InvalidOperationException("A mapped target agent is unavailable.");
            if (!VersionAtLeast(agent.AgentVersion, manifest.Compatibility.RequiredAgentMinimumVersion))
                throw new InvalidOperationException("A mapped target agent is below the signed manifest minimum version.");
            var instance = agent.Instances.SingleOrDefault(x => x.InstanceId == mapping.TargetInstanceId)
                ?? throw new InvalidOperationException("A mapped target instance is unavailable.");
            var identity = await ReadFreshIdentityEvidenceAsync(agent, instance, now, ct);
            EnsureTargetBinding(mapping, agent, instance, identity, manifest);
            planNodes.Add(new(mapping.CitusGroupId, manifestNode.LogicalRole, sourceNode.NodeBackupSetId!.Value,
                manifestNode.Provider, manifestNode.RepositoryId, manifestNode.Stanza, manifestNode.BackupSetId,
                manifestNode.SystemIdentifier, manifestNode.TimelineId, manifestNode.PostgresMajor,
                agent.Id, agent.HostId, instance.InstanceId, mapping.TargetServiceId, instance.DataDirectoryHash,
                identity.SystemIdentifier, identity.TimelineId,
                identity.Tablespaces.OrderBy(x => x.Oid).Select(x => x.LocationHash).ToArray(), identity.ObservedAt,
                mapping.TargetTablespaceMappingIds ?? [], topologyNode.NodeId, topologyNode.Host, topologyNode.Port,
                agent.HostId, instance.Port));
        }
        EnsureUniqueTargets(planNodes);

        var manifestBytes = Encoding.UTF8.GetBytes(point.ManifestJson);
        var plan = new PhysicalRestorePlanV1(1, point.Id, source.Id, target.Id, point.Name,
            point.CoordinatorRestorePointLsn,
            Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), point.TopologyFingerprint,
            manifest.Compatibility.RequiredPostgresMajor, manifest.Compatibility.RequiredCitusVersion,
            relocation, true, point.LastReconciledAt!.Value, requestDigest, planNodes);
        var canonical = Canonical(plan);
        var planHash = Convert.ToHexStringLower(SHA256.HashData(canonical));
        var phrase = "RESTORE-" + Base64Url(RandomNumberGenerator.GetBytes(32));
        var expires = now.AddMinutes(Math.Clamp(configuration.GetValue(
            "Backup:PhysicalRestorePlan:ConfirmationLifetimeMinutes", 15), 5, 60));
        var run = new RestoreRun
        {
            Id = Guid.NewGuid(), BackupRunId = point.BackupRunId, SourceClusterId = source.Id,
            TargetClusterId = target.Id, Engine = Domain.BackupEngine.PhysicalPitr, RecoveryPointId = point.Id,
            Status = RestoreRunStatus.Planned, CurrentPhase = "PlanCreated", RestorePlanJson = Encoding.UTF8.GetString(canonical),
            RestorePlanHash = planHash, TargetIdentityHash = TargetIdentityHash(planNodes), RequestedBy = actorId,
            PlanRequestId = request.RequestId, ConfirmationChallengeExpiresAt = expires,
            PlanScopeKey = $"physical:{point.Id:N}:{target.Id:N}",
            ConfirmationChallengeHash = ConfirmationDigest(phrase, planHash, point.Id, target.Id, actorId, expires),
            NetworkIsolationAcknowledged = true, IsSameTarget = !relocation,
            MaintenanceAcknowledged = request.ProductionSourceAcknowledged,
            Nodes = planNodes.Select(x => new RestoreRunNode
            {
                CitusGroupId = x.CitusGroupId, SourceBackupSetId = x.SourceBackupSetId,
                TargetAgentId = x.TargetAgentId, TargetInstanceId = x.TargetInstanceId,
                ExpectedSystemIdentifier = x.TargetSystemIdentifier, ExpectedTimelineId = x.TargetTimelineId,
                TargetHost = x.TargetHostId, TargetPort = agents.Single(a => a.Id == x.TargetAgentId)
                    .Instances.Single(i => i.InstanceId == x.TargetInstanceId).Port,
                Status = NodeOperationStatus.Pending, CurrentPhase = "Planned"
            }).ToList()
        };
        await EnsureEvidenceStillCurrentAsync(point, planNodes, now, freshness, ct);
        db.RestoreRuns.Add(run);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "physical-restore.plan", "restore-run", run.Id,
            new { recoveryPointId = point.Id, sourceClusterId = source.Id, targetClusterId = target.Id,
                planHash, relocation, groups = planNodes.Count, confirmationExpiresAt = expires }));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var raced = await db.RestoreRuns.AsNoTracking().Include(x => x.Nodes)
                .SingleOrDefaultAsync(x => x.PlanRequestId == request.RequestId, ct);
            if (raced is null)
                throw new InvalidOperationException("Another immutable plan owns this recovery-point/target scope.");
            return ExistingResponse(raced, requestDigest);
        }
        return Response(run, planNodes, phrase);
    }

    private async Task EnsureEvidenceStillCurrentAsync(ClusterRecoveryPoint point,
        IReadOnlyList<PhysicalRestorePlanNodeV1> nodes, DateTimeOffset now, TimeSpan freshness, CancellationToken ct)
    {
        var current = await db.ClusterRecoveryPoints.AsNoTracking().Where(x => x.Id == point.Id)
            .Select(x => new { x.Version, x.Restorability, x.ReconciliationDegraded, x.LastReconciledAt, x.ExpiresAt })
            .SingleAsync(ct);
        if (current.Version != point.Version || current.Restorability != point.Restorability ||
            current.ReconciliationDegraded || current.LastReconciledAt != point.LastReconciledAt ||
            current.LastReconciledAt is null || now - current.LastReconciledAt > freshness || current.ExpiresAt <= now)
            throw new DbUpdateConcurrencyException("Recovery-point eligibility changed while the immutable plan was being created.");
        var setIds = nodes.Select(x => x.SourceBackupSetId).ToArray();
        var sets = await db.NodeBackupSets.AsNoTracking().Include(x => x.ReconciliationObservations)
            .Where(x => setIds.Contains(x.Id)).ToArrayAsync(ct);
        if (sets.Length != setIds.Length || sets.Any(set => !set.IsCurrentlyAvailable ||
            set.Origin != NodeBackupSetOrigin.ManagerCreated ||
            set.ReconciliationObservations.OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.Id)
                .FirstOrDefault() is not { ExistsAtProvider: true } latest || now - latest.ObservedAt > freshness ||
            latest.SystemIdentifierDrifted || latest.TimelineDrifted || latest.PostgresMajorDrifted || latest.WalGapDetected))
            throw new DbUpdateConcurrencyException("Provider dependency evidence changed while the immutable plan was being created.");
    }

    public async Task<bool> VerifyAndConsumeConfirmationAsync(
        Guid restoreRunId, string phrase, Guid actorId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.RestoreRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == restoreRunId, ct);
        if (!IsConfirmationValid(run, phrase, actorId, now)) return false;
        return await db.RestoreRuns.Where(x => x.Id == restoreRunId && x.Status == RestoreRunStatus.Planned &&
                x.ConfirmationChallengeUsedAt == null && x.ConfirmationChallengeExpiresAt > now)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.ConfirmationChallengeUsedAt, now)
                .SetProperty(r => r.Version, r => r.Version + 1), ct) == 1;
    }

    internal static bool IsConfirmationValid(RestoreRun? run, string? phrase, Guid actorId, DateTimeOffset now)
    {
        if (run is null || run.Status != RestoreRunStatus.Planned || run.Engine != Domain.BackupEngine.PhysicalPitr ||
            run.RecoveryPointId is null || run.TargetClusterId is null || run.ConfirmationChallengeExpiresAt is null ||
            run.ConfirmationChallengeUsedAt is not null || run.RequestedBy != actorId ||
            run.ConfirmationChallengeExpiresAt <= now || string.IsNullOrWhiteSpace(run.RestorePlanHash) ||
            string.IsNullOrWhiteSpace(run.ConfirmationChallengeHash)) return false;
        var actual = ConfirmationDigest(phrase ?? string.Empty, run.RestorePlanHash, run.RecoveryPointId.Value,
            run.TargetClusterId.Value, actorId, run.ConfirmationChallengeExpiresAt.Value);
        return FixedHexEquals(actual, run.ConfirmationChallengeHash);
    }

    private async Task<ManifestV2> ReadAndVerifyManifestAsync(ClusterRecoveryPoint point, CancellationToken ct)
    {
        var copy = point.BackupRun!.DestinationCopies.OrderBy(x => x.StorageProfileId).FirstOrDefault()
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
        if (!await storage.ExistsAsync(path, ct)) throw new ManifestIntegrityException("Required manifest is missing.");
        await using var stream = await storage.OpenReadAsync(path, ct);
        var remote = await new ManifestV2Reader(manifestKeys, new ManifestReadLimits { MaxNodes = MaximumGroups }).ReadAsync(stream, ct);
        var local = new ManifestV2Reader(manifestKeys, new ManifestReadLimits { MaxNodes = MaximumGroups })
            .Read(Encoding.UTF8.GetBytes(point.ManifestJson));
        if (!FixedTextEquals(JsonSerializer.Serialize(remote, JsonOptions), JsonSerializer.Serialize(local, JsonOptions)) ||
            !FixedTextEquals(remote.Signature.Value, point.ManifestHmac))
            throw new ManifestIntegrityException("Required manifest differs from its committed control-plane copy.");
        return remote;
    }

    private async Task<DiscoverPostgresIdentityResultV1> ReadFreshIdentityEvidenceAsync(
        BackupAgentRegistration agent, BackupAgentInstance instance, DateTimeOffset now, CancellationToken ct)
    {
        var freshness = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue(
            "Backup:PhysicalRestorePlan:TargetEvidenceFreshnessMinutes", 15), 1, 120));
        if (agent.IsRevoked || agent.LastHeartbeatAt is null || now - agent.LastHeartbeatAt > freshness ||
            now - instance.LastDiscoveredAt > freshness || !HasCapabilities(agent.CapabilitiesJson) ||
            !HasCapabilities(instance.CapabilitiesJson))
            throw new InvalidOperationException("Target agent capability or heartbeat evidence is stale or incomplete.");
        var job = await db.BackupAgentJobs.AsNoTracking().Where(x => x.AgentId == agent.Id &&
                x.AgentInstanceId == instance.Id && x.Operation == BackupAgentOperation.DiscoverPostgresIdentity &&
                x.Status == NodeOperationStatus.Succeeded && x.ResultJson != null)
            .OrderByDescending(x => x.IssuedAt).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Fresh read-only target identity evidence is required.");
        DiscoverPostgresIdentityResultV1 result;
        try { result = JsonSerializer.Deserialize<DiscoverPostgresIdentityResultV1>(job.ResultJson!, JsonOptions)!; }
        catch (JsonException) { throw new InvalidOperationException("Target identity evidence is invalid."); }
        if (result is null || now - result.ObservedAt > freshness || result.ObservedAt > now.AddMinutes(1))
            throw new InvalidOperationException("Target identity evidence is stale or invalid.");
        return result;
    }

    private static void EnsureProviderEvidence(ClusterRecoveryPointNode pointNode,
        ManifestNodeBackup manifestNode, DateTimeOffset now, TimeSpan freshness)
    {
        var set = pointNode.NodeBackupSet;
        var latest = set?.ReconciliationObservations.OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.Id).FirstOrDefault();
        if (set is null || pointNode.NodeBackupSetId is null || set.Origin != NodeBackupSetOrigin.ManagerCreated ||
            !set.IsCurrentlyAvailable || set.Provider != manifestNode.Provider ||
            set.ProviderRepositoryId != manifestNode.RepositoryId || set.ProviderStanza != manifestNode.Stanza ||
            set.ProviderBackupSetId != manifestNode.BackupSetId || latest is null || now - latest.ObservedAt > freshness ||
            !latest.ExistsAtProvider || latest.SystemIdentifierDrifted || latest.TimelineDrifted ||
            latest.PostgresMajorDrifted || latest.WalGapDetected)
            throw new InvalidOperationException("Exact provider repository, stanza, backup set, or WAL dependency is unavailable.");
    }

    private static void EnsureTargetBinding(PhysicalRestoreTargetMappingV1 mapping,
        BackupAgentRegistration agent, BackupAgentInstance instance, DiscoverPostgresIdentityResultV1 identity,
        ManifestV2 manifest)
    {
        if (mapping.TargetServiceId != mapping.TargetInstanceId || identity.InstanceId != instance.InstanceId ||
            identity.ServerPort != instance.Port || !FixedHexEquals(identity.DataDirectoryHash, instance.DataDirectoryHash) ||
            !FixedHexEquals(mapping.ExpectedDataDirectoryHash, instance.DataDirectoryHash) ||
            identity.PostgresMajor != manifest.Compatibility.RequiredPostgresMajor ||
            instance.PostgresMajor != identity.PostgresMajor || identity.SystemIdentifier != instance.SystemIdentifier ||
            identity.TimelineId != instance.TimelineId || identity.Tablespaces.Any(x => !IsSha256(x.LocationHash)))
            throw new InvalidOperationException("Target instance, service, data-directory, tablespace, or PostgreSQL identity binding failed.");
        var actualSpaces = identity.Tablespaces.OrderBy(x => x.Oid).Select(x => x.LocationHash).ToArray();
        var requestedSpaces = mapping.ExpectedTablespaceLocationHashes.ToArray();
        if (requestedSpaces.Length != actualSpaces.Length || requestedSpaces.Where(IsSha256).Count() != requestedSpaces.Length ||
            !requestedSpaces.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(actualSpaces.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Target tablespace/mount identity does not match read-only agent evidence.");
        _ = agent;
    }

    internal static void EnsureCompatibility(ClusterProfile target, ManifestV2 manifest)
    {
        if (!TryPostgresMajor(target.PostgreSqlVersion, out var pg) || pg != manifest.Compatibility.RequiredPostgresMajor ||
            string.IsNullOrWhiteSpace(target.CitusVersion) ||
            !string.Equals(Major(target.CitusVersion), Major(manifest.Compatibility.RequiredCitusVersion), StringComparison.Ordinal))
            throw new InvalidOperationException("Target PostgreSQL major or Citus major is incompatible with the recovery set.");
    }

    internal static void ValidateMappingShape(IReadOnlyList<PhysicalRestoreTargetMappingV1> mappings, ManifestV2 manifest)
    {
        if (mappings is null || mappings.Count is < 1 or > MaximumGroups || mappings.Count != manifest.RecoverySet.MandatoryGroupCount ||
            mappings.Any(x => x.TargetAgentId == Guid.Empty || x.CitusGroupId < 0 || !ValidId(x.TargetInstanceId) ||
                !ValidId(x.TargetServiceId) || !IsSha256(x.ExpectedDataDirectoryHash) || x.ExpectedTablespaceLocationHashes is null ||
                (x.TargetTablespaceMappingIds ?? []).Count != x.ExpectedTablespaceLocationHashes.Count ||
                (x.TargetTablespaceMappingIds ?? []).Any(id => !ValidId(id)) ||
                (x.TargetTablespaceMappingIds ?? []).Distinct(StringComparer.Ordinal).Count() != (x.TargetTablespaceMappingIds ?? []).Count) ||
            mappings.Select(x => x.CitusGroupId).Distinct().Count() != mappings.Count ||
            !mappings.Select(x => x.CitusGroupId).Order().SequenceEqual(manifest.RecoverySet.Nodes.Select(x => x.CitusGroupId).Order()) ||
            !manifest.RecoverySet.Nodes.Any(x => x.CitusGroupId == 0 && x.LogicalRole == "coordinator"))
            throw new ArgumentException("Restore mapping must contain every mandatory group and exactly one coordinator.", nameof(mappings));
    }

    internal static void EnsureUniqueTargets(IReadOnlyList<PhysicalRestorePlanNodeV1> nodes)
    {
        if (nodes.Select(x => x.TargetAgentId).Distinct().Count() != nodes.Count ||
            nodes.Select(x => (x.TargetAgentId, x.TargetInstanceId)).Distinct().Count() != nodes.Count ||
            nodes.Select(x => x.TargetDataDirectoryHash).Distinct(StringComparer.OrdinalIgnoreCase).Count() != nodes.Count ||
            nodes.Select(x => (x.TargetAgentId, x.TargetServiceId)).Distinct().Count() != nodes.Count ||
            nodes.Select(x => x.TargetHostId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != nodes.Count)
            throw new InvalidOperationException("Target host, instance, data-directory, or service is duplicated.");
    }

    private static (int NodeId, string Host, int Port) ReadSignedTopologyNode(ManifestV2 manifest, int groupId)
    {
        var candidates = manifest.Cluster.TopologySnapshot.Nodes.Where(element =>
            element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("citusGroupId", out var group) && group.TryGetInt32(out var value) && value == groupId &&
            element.TryGetProperty("citusNodeId", out var node) && node.TryGetInt32(out var nodeValue) && nodeValue > 0)
            .ToArray();
        if (candidates.Length != 1 ||
            !candidates[0].TryGetProperty("sourceHost", out var hostValue) || hostValue.ValueKind != JsonValueKind.String ||
            !candidates[0].TryGetProperty("sourcePort", out var portValue) || !portValue.TryGetInt32(out var port) ||
            string.IsNullOrWhiteSpace(hostValue.GetString()) || port is < 1 or > 65535)
            throw new InvalidOperationException("Signed recovery manifest lacks an exact source node endpoint mapping.");
        return (candidates[0].GetProperty("citusNodeId").GetInt32(), hostValue.GetString()!, port);
    }

    private static bool HasCapabilities(string json)
    {
        try
        {
            var set = (JsonSerializer.Deserialize<BackupAgentCapability[]>(json, JsonOptions) ?? []).ToHashSet();
            return set.Contains(BackupAgentCapability.PostgreSqlIdentityRead) &&
                set.Contains(BackupAgentCapability.PgBackRestRead) && set.Contains(BackupAgentCapability.PgBackRestRestore) &&
                set.Contains(BackupAgentCapability.PostgreSqlServiceControl);
        }
        catch (JsonException) { return false; }
    }

    private static void ValidateRequest(CreatePhysicalRestorePlanRequestV1 request, Guid actorId)
    {
        if (request.SchemaVersion != 1 || request.RequestId == Guid.Empty || request.RecoveryPointId == Guid.Empty ||
            request.TargetClusterId == Guid.Empty || actorId == Guid.Empty || request.Mappings is null)
            throw new ArgumentException("Physical restore plan request is invalid.", nameof(request));
    }

    internal static byte[] Canonical(PhysicalRestorePlanV1 plan)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions));
        return ManifestCanonicalizer.Canonicalize(doc.RootElement);
    }

    private static string RequestDigest(CreatePhysicalRestorePlanRequestV1 request, Guid actorId)
    {
        var stable = request with { Mappings = request.Mappings.OrderBy(x => x.CitusGroupId)
            .Select(x => x with { ExpectedTablespaceLocationHashes = x.ExpectedTablespaceLocationHashes.Order(StringComparer.OrdinalIgnoreCase).ToArray() }).ToArray() };
        using var doc = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(new { actorId, request = stable }, JsonOptions));
        return Convert.ToHexStringLower(SHA256.HashData(ManifestCanonicalizer.Canonicalize(doc.RootElement)));
    }

    private static PhysicalRestorePlanResponseV1 ExistingResponse(RestoreRun run, string requestDigest)
    {
        using var doc = JsonDocument.Parse(run.RestorePlanJson ?? "{}");
        if (!doc.RootElement.TryGetProperty("requestSha256", out var digest) || digest.GetString() != requestDigest)
            throw new InvalidOperationException("The plan request identifier is already bound to different mapping or evidence.");
        var plan = JsonSerializer.Deserialize<PhysicalRestorePlanV1>(run.RestorePlanJson!, JsonOptions)
            ?? throw new InvalidOperationException("Stored physical restore plan is invalid.");
        var actualHash = Convert.ToHexStringLower(SHA256.HashData(Canonical(plan)));
        if (!FixedHexEquals(actualHash, run.RestorePlanHash ?? string.Empty))
            throw new InvalidOperationException("Stored physical restore plan hash is invalid.");
        return Response(run, plan.Nodes, string.Empty);
    }

    private static PhysicalRestorePlanResponseV1 Response(RestoreRun run,
        IReadOnlyList<PhysicalRestorePlanNodeV1> nodes, string phrase) => new(run.Id, run.Status.ToString(),
            run.RestorePlanHash!, run.RecoveryPointId!.Value, run.SourceClusterId, run.TargetClusterId!.Value,
            !run.IsSameTarget, run.CreatedAt, run.ConfirmationChallengeExpiresAt!.Value, phrase, nodes);

    internal static string ConfirmationDigest(string phrase, string planHash, Guid pointId,
        Guid targetClusterId, Guid actorId, DateTimeOffset expiry) => Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{phrase}\n{planHash}\n{pointId:N}\n{targetClusterId:N}\n{actorId:N}\n{expiry.UtcTicks}")));
    private static string TargetIdentityHash(IEnumerable<PhysicalRestorePlanNodeV1> nodes) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", nodes.OrderBy(x => x.CitusGroupId)
            .Select(x => $"{x.CitusGroupId}:{x.TargetAgentId:N}:{x.TargetInstanceId}:{x.TargetDataDirectoryHash}")))));
    internal static bool FixedHexEquals(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left.ToUpperInvariant()), Encoding.ASCII.GetBytes(right.ToUpperInvariant()));
    private static bool FixedTextEquals(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    private static bool IsSha256(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool ValidId(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 255 &&
        value == value.Trim() && value.All(c => !char.IsControl(c));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Major(string value) => value.Split('.', '-', '+')[0];
    private static bool VersionAtLeast(string actual, string minimum)
    {
        var a = actual.Split('-', '+')[0]; var m = minimum.Split('-', '+')[0];
        return Version.TryParse(a, out var av) && Version.TryParse(m, out var mv) && av >= mv;
    }
    private static bool TryPostgresMajor(string? value, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var token = value.Split(' ', '.', '-', '+').FirstOrDefault(x => int.TryParse(x, out _));
        return int.TryParse(token, out major) && major > 0;
    }
}
