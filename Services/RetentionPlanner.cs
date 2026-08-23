using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Domain;
using CitusManager.Data;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed record RetentionBackupSet(string Id, int GroupId, CitusManager.Domain.PhysicalBackupType Type, string? ParentId,
    long? Bytes, bool Available, IReadOnlyList<string> WalSegments);
public sealed record RetentionPoint(Guid Id, DateTimeOffset CreatedAt, BackupRestorability Restorability,
    IReadOnlyList<string> BackupSetIds, IReadOnlyList<string> RequiredWalSegments, bool ManifestValid,
    int ManifestVersion, bool RestoreDrillEvidence, bool ActiveOperation, bool Pinned, bool LegalHold);
public sealed record RetentionInventory(Guid ClusterId, Guid RepositoryProfileId, string RepositoryId, string Stanza,
    string TopologyFingerprint, IReadOnlyList<RetentionPoint> Points, IReadOnlyList<RetentionBackupSet> BackupSets);
public sealed record RetentionCandidate(Guid RecoveryPointId, IReadOnlyList<string> BackupSetIds,
    IReadOnlyList<string> WalSegments, long? Bytes, IReadOnlyList<string> Reasons, IReadOnlyList<string> Blockers);
public sealed record RetentionDryRun(int SchemaVersion, Guid ClusterId, Guid RepositoryProfileId, string RepositoryId,
    string Stanza, IReadOnlyList<Guid> RetainedPointIds, IReadOnlyList<string> KeptBackupSetIds,
    IReadOnlyList<string> KeptWalSegments, IReadOnlyList<RetentionCandidate> Candidates,
    IReadOnlyList<string> GlobalBlockers, string InventoryFingerprint, string PlanHash);

public static class ClusterAwareRetentionPlanner
{
    public static RetentionDryRun Build(RecoveryRetentionPolicy policy, RetentionInventory inventory, DateTimeOffset now)
    {
        if (policy.ClusterId != inventory.ClusterId || policy.RepositoryProfileId != inventory.RepositoryProfileId ||
            !StringComparer.Ordinal.Equals(policy.RepositoryId, inventory.RepositoryId) ||
            !StringComparer.Ordinal.Equals(policy.Stanza, inventory.Stanza))
            throw new InvalidOperationException("RetentionScopeMismatch");
        if (inventory.Points.Count > 100_000 || inventory.BackupSets.Count > 500_000)
            throw new InvalidOperationException("RetentionInventoryLimitExceeded");

        var sets = inventory.BackupSets.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var ordered = inventory.Points.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        var retained = new HashSet<Guid>();
        for (var i = 0; i < ordered.Length; i++)
        {
            var point = ordered[i];
            if (i < policy.MinimumPoints || point.CreatedAt >= now.AddDays(-policy.MaximumAgeDays) || point.Pinned ||
                point.LegalHold || point.ActiveOperation || point.RestoreDrillEvidence)
                retained.Add(point.Id);
        }

        var keepSets = new HashSet<string>(StringComparer.Ordinal);
        var keepWal = new HashSet<string>(StringComparer.Ordinal);
        var availableWal = inventory.BackupSets.Where(x => x.Available).SelectMany(x => x.WalSegments).ToHashSet(StringComparer.Ordinal);
        var global = new HashSet<string>(StringComparer.Ordinal);
        foreach (var point in ordered.Where(x => retained.Contains(x.Id)))
        {
            if (!point.ManifestValid || point.ManifestVersion is not (1 or 2)) global.Add("RetainedManifestInvalid");
            foreach (var wal in point.RequiredWalSegments) keepWal.Add(wal);
            if (point.RequiredWalSegments.Any(x => !availableWal.Contains(x))) global.Add("RetainedWalMissing");
            foreach (var id in point.BackupSetIds) AddAncestry(id, sets, keepSets, global);
        }

        var candidates = new List<RetentionCandidate>();
        foreach (var point in ordered.Where(x => !retained.Contains(x.Id)))
        {
            var closure = new HashSet<string>(StringComparer.Ordinal);
            var blockers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in point.BackupSetIds) AddAncestry(id, sets, closure, blockers);
            if (point.LegalHold) blockers.Add("LegalHold");
            if (point.Pinned) blockers.Add("Pinned");
            if (point.ActiveOperation) blockers.Add("ActiveOperation");
            if (!point.ManifestValid) blockers.Add("ManifestInvalid");
            if (point.RequiredWalSegments.Any(x => !availableWal.Contains(x))) blockers.Add("WalMissing");
            var deletable = closure.Where(x => !keepSets.Contains(x)).Order(StringComparer.Ordinal).ToArray();
            var wal = point.RequiredWalSegments.Where(x => !keepWal.Contains(x)).Order(StringComparer.Ordinal).ToArray();
            long? bytes = 0;
            foreach (var id in deletable)
            {
                if (!sets.TryGetValue(id, out var set) || set.Bytes is null) { bytes = null; break; }
                bytes += set.Bytes.Value;
            }
            candidates.Add(new(point.Id, deletable, wal, bytes, ["OutsidePolicyWindow"], blockers.Order().ToArray()));
        }

        var fingerprint = Hash(Canonical(new { inventory.ClusterId, inventory.RepositoryProfileId, inventory.RepositoryId,
            inventory.Stanza, inventory.TopologyFingerprint,
            Points = ordered.Select(x => new { x.Id, x.CreatedAt, x.Restorability, x.BackupSetIds, x.RequiredWalSegments,
                x.ManifestValid, x.ManifestVersion, x.RestoreDrillEvidence, x.ActiveOperation, x.Pinned, x.LegalHold }),
            Sets = inventory.BackupSets.OrderBy(x => x.Id).Select(x => new { x.Id, x.GroupId, x.Type, x.ParentId, x.Bytes, x.Available, x.WalSegments }) }));
        var payload = new { SchemaVersion = 1, inventory.ClusterId, inventory.RepositoryProfileId, inventory.RepositoryId,
            inventory.Stanza, RetainedPointIds = retained.Order().ToArray(), KeptBackupSetIds = keepSets.Order().ToArray(),
            KeptWalSegments = keepWal.Order().ToArray(), Candidates = candidates, GlobalBlockers = global.Order().ToArray(),
            InventoryFingerprint = fingerprint };
        return new(1, inventory.ClusterId, inventory.RepositoryProfileId, inventory.RepositoryId, inventory.Stanza,
            retained.Order().ToArray(), keepSets.Order().ToArray(), keepWal.Order().ToArray(), candidates,
            global.Order().ToArray(), fingerprint, Hash(Canonical(payload)));
    }

    private static void AddAncestry(string id, IReadOnlyDictionary<string, RetentionBackupSet> sets,
        HashSet<string> target, HashSet<string> blockers)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (!string.IsNullOrEmpty(id))
        {
            if (!seen.Add(id)) { blockers.Add("BackupAncestryCycle"); return; }
            if (!sets.TryGetValue(id, out var set)) { blockers.Add("MissingBackupSet"); return; }
            if (!set.Available) blockers.Add("BackupSetUnavailable");
            target.Add(id);
            if (set.Type != CitusManager.Domain.PhysicalBackupType.Full && string.IsNullOrEmpty(set.ParentId))
            { blockers.Add("BackupAncestryMissing"); return; }
            id = set.ParentId ?? string.Empty;
        }
    }

    public static string Canonical<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed record RetentionExpirationRequest(Guid ClusterId, Guid RepositoryProfileId, string RepositoryId, string Stanza,
    IReadOnlyList<string> ExactBackupSetIds, IReadOnlyList<string> RequiredKeptBackupSetIds,
    IReadOnlyList<string> RequiredKeptWalSegments, string PlanHash, string InventoryFingerprint,
    string AuthorizationHash, DateTimeOffset AuthorizationExpiresAt);
public sealed record RetentionExpirationReadback(bool CommandAccepted, IReadOnlyList<string> ExistingBackupSetIds,
    IReadOnlyList<string> ExistingWalSegments, string InventoryFingerprint);
public interface IRetentionExpirationAdapter
{
    Task<RetentionExpirationReadback> ExpireAndReadBackAsync(RetentionExpirationRequest request, CancellationToken ct);
}

public interface IRetentionInventoryCollector
{
    Task<RetentionInventory> CollectAsync(RecoveryRetentionPolicy policy, CancellationToken ct);
}
public static class RetentionWalReadbackRules
{
    public static string IntervalToken(CitusManager.Contracts.CaptureWalCoverageProbeResultV1 result)
    {
        if (!result.CoverageProven || result.IntervalSegmentCount is < 1 or > 100 ||
            result.IntervalStartSegment is not { Length: 24 } || result.IntervalStopSegment is not { Length: 24 } ||
            result.IntervalEvidenceSha256 is not { Length: 64 } || result.ArchiveId is null ||
            !result.IntervalEvidenceSha256.All(Uri.IsHexDigit)) throw new InvalidOperationException("RetentionWalIntervalEvidenceInvalid");
        return string.Join(':', result.ArchiveId, result.TimelineId, result.SystemIdentifier, result.IntervalStartSegment,
            result.IntervalStopSegment, result.IntervalSegmentCount, result.IntervalEvidenceSha256);
    }
    public static string[] Bound(IReadOnlyList<string> segments)
    {
        var exact = segments.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (exact.Length > 100 || exact.Any(x => x.Length != 24 || !x.All(Uri.IsHexDigit)))
            throw new InvalidOperationException("RetentionWalLookupLimitOrSegmentInvalid");
        return exact;
    }
    public static string StopSegment(string token)
    {
        var parts = token.Split(':');
        if (parts.Length != 7 || parts[4].Length != 24 || !parts[4].All(Uri.IsHexDigit))
            throw new InvalidOperationException("RetentionWalIntervalEvidenceInvalid");
        return parts[4];
    }
    public static string[] BoundIntervals(IReadOnlyList<string> tokens)
    {
        var exact = tokens.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (exact.Length > 100) throw new InvalidOperationException("RetentionWalLookupLimitExceeded");
        foreach (var token in exact) _ = StopSegment(token);
        return exact;
    }
    public static bool Exact(IReadOnlyList<string> required, IReadOnlyList<string> proven) =>
        BoundIntervals(required).SequenceEqual(BoundIntervals(proven), StringComparer.Ordinal);
}

public static class RetentionExecutionGuard
{
    public static void Validate(RecoveryRetentionPolicy policy, RecoveryRetentionPlan plan, RetentionDryRun dryRun,
        string currentInventoryFingerprint, DateTimeOffset now)
    {
        if (policy.ManagementMode != RepositoryManagementMode.ManagerControlled || !policy.ManagerExpirationEnabled)
            throw new InvalidOperationException("ManagerExpirationDisabled");
        var initial = plan.Status == RetentionPlanStatus.Approved && plan.MutationFencedAt is null;
        var resume = plan.Status == RetentionPlanStatus.Executing && plan.MutationFencedAt is not null;
        if ((!initial && !resume) || plan.ExpiresAt <= now)
            throw new InvalidOperationException("RetentionAuthorizationInvalid");
        if (plan.FirstApprovedBy is null || plan.SecondApprovedBy is null || plan.FirstApprovedBy == plan.SecondApprovedBy ||
            plan.AuthorizationHash is null) throw new InvalidOperationException("TwoPersonApprovalRequired");
        if (plan.PlanHash != dryRun.PlanHash || plan.InventoryFingerprint != currentInventoryFingerprint ||
            dryRun.GlobalBlockers.Count != 0 || dryRun.Candidates.Any(x => x.Blockers.Count != 0))
            throw new InvalidOperationException("RetentionPlanDriftOrBlocked");
    }
}

public sealed class RetentionOptions
{
    public const string SectionName = "Backup:Retention";
    public bool ManagerControlledExpirationEnabled { get; init; }
    public int AuthorizationLifetimeMinutes { get; init; } = 10;
    public int MaximumBulkSets { get; init; } = 100;
    public bool ExternalReconciliationEnabled { get; init; } = true;
    public int ReconciliationPollMinutes { get; init; } = 30;
    public int MaximumPoliciesPerSweep { get; init; } = 25;
}

public static class ExternalRetentionDriftDetector
{
    public static IReadOnlyDictionary<Guid, string> Detect(RetentionInventory inventory)
    {
        var sets = inventory.BackupSets.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var result = new Dictionary<Guid, string>();
        foreach (var point in inventory.Points)
        {
            if (!point.ManifestValid) { result[point.Id] = "ManifestInvalid"; continue; }
            if (point.RequiredWalSegments.Count == 0) { result[point.Id] = "WalEvidenceMissing"; continue; }
            var availableWal = inventory.BackupSets.Where(x => x.Available).SelectMany(x => x.WalSegments).ToHashSet(StringComparer.Ordinal);
            if (point.RequiredWalSegments.Any(x => !availableWal.Contains(x)))
            { result[point.Id] = "ExternalWalMissing"; continue; }
            foreach (var id in point.BackupSetIds)
            {
                var cursor = id; var seen = new HashSet<string>(StringComparer.Ordinal);
                while (!string.IsNullOrEmpty(cursor))
                {
                    if (!seen.Add(cursor)) { result[point.Id] = "BackupAncestryCycle"; break; }
                    if (!sets.TryGetValue(cursor, out var set) || !set.Available)
                    { result[point.Id] = "ExternalDependencyMissing"; break; }
                    cursor = set.ParentId ?? string.Empty;
                }
                if (result.ContainsKey(point.Id)) break;
            }
        }
        return result;
    }
}

public sealed class ExternalRetentionDriftService(ControlDbContext db, TimeProvider time, IRetentionInventoryCollector collector)
{
    public async Task<int> ApplyAsync(Guid policyId, CancellationToken ct)
    {
        var policy = await db.RecoveryRetentionPolicies.AsNoTracking().SingleAsync(x => x.Id == policyId, ct);
        if (policy.ManagementMode != RepositoryManagementMode.ExternalRetention)
            throw new InvalidOperationException("ExternalRetentionPolicyRequired");
        var inventory = await collector.CollectAsync(policy, ct);
        var drift = ExternalRetentionDriftDetector.Detect(inventory);
        if (drift.Count == 0) return 0;
        var ids = drift.Keys.ToArray();
        var points = await db.ClusterRecoveryPoints.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        foreach (var point in points)
        {
            point.Restorability = drift[point.Id] == "ExternalDependencyMissing"
                ? BackupRestorability.Expired : BackupRestorability.Invalid;
            point.ReconciliationDegraded = true;
            point.ReconciliationReason = drift[point.Id];
            point.LastReconciledAt = time.GetUtcNow();
            point.ReconciliationEvidenceJson = ClusterAwareRetentionPlanner.Canonical(new
            { schemaVersion = 1, code = drift[point.Id], observedAt = time.GetUtcNow(), inventoryFingerprint =
                ClusterAwareRetentionPlanner.Hash(ClusterAwareRetentionPlanner.Canonical(inventory)) });
            point.Version++;
            db.AuditEvents.Add(ClusterService.Audit(null, "retention.external-drift", "recovery-point", point.Id,
                new { code = drift[point.Id] }));
        }
        await db.SaveChangesAsync(ct);
        return points.Count;
    }
}

public sealed class DisabledRetentionExpirationAdapter : IRetentionExpirationAdapter
{
    public Task<RetentionExpirationReadback> ExpireAndReadBackAsync(RetentionExpirationRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("ManagerExpirationAdapterDisabled");
}

public sealed class AgentRetentionInventoryCollector(ControlDbContext db, IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter waiter, TimeProvider time) : IRetentionInventoryCollector
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RetentionInventory> CollectAsync(RecoveryRetentionPolicy policy, CancellationToken ct)
    {
        var profile = await db.PhysicalRepositoryProfiles.AsNoTracking().SingleAsync(x => x.Id == policy.RepositoryProfileId &&
            x.RepositoryId == policy.RepositoryId && x.IsEnabled, ct);
        var persisted = await db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == policy.ClusterId &&
            x.ProviderRepositoryId == policy.RepositoryId && x.ProviderStanza == policy.Stanza).ToListAsync(ct);
        var groups = persisted.Select(x => x.CitusGroupId).Distinct().ToArray();
        if (groups.Length != 1) throw new InvalidOperationException("RetentionInventoryScopeAmbiguous");
        var binding = await db.BackupRunNodes.AsNoTracking().Where(x => x.BackupRun!.ClusterId == policy.ClusterId &&
            x.CitusGroupId == groups[0] && x.ProviderStanza == policy.Stanza && x.AgentId != null && x.InstanceId != "")
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("RetentionAgentBindingMissing");
        var instance = await db.BackupAgentInstances.AsNoTracking().SingleAsync(x =>
            x.AgentId == binding.AgentId && x.InstanceId == binding.InstanceId, ct);
        if (persisted.Any(x => x.SystemIdentifier != instance.SystemIdentifier || x.TimelineId != instance.TimelineId ||
            x.PostgresMajor != instance.PostgresMajor)) throw new InvalidOperationException("RetentionProviderIdentityDrift");

        var infoPayload = JsonSerializer.SerializeToElement(new CitusManager.Contracts.PgBackRestJobPayloadV1(
            instance.InstanceId, policy.RepositoryId, policy.Stanza, profile.MinimumProviderVersion, profile.RequiredEncryption), JsonOptions);
        var infoId = await protocol.QueueAsync(new(instance.AgentId, instance.Id, BackupAgentOperation.PgBackRestInfo, 1,
            infoPayload, $"retention-info:{policy.Id:N}:{time.GetUtcNow().UtcTicks}", 10), ct);
        var infoJob = await waiter.WaitAsync(infoId, token => db.BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == infoId, token),
            TimeSpan.FromMinutes(10), ct);
        if (infoJob.Status != NodeOperationStatus.Succeeded || infoJob.ResultJson is null)
            throw new InvalidOperationException("RetentionProviderInventoryUnavailable");
        var info = JsonSerializer.Deserialize<CitusManager.Contracts.PgBackRestJobResultV1>(infoJob.ResultJson, JsonOptions)
            ?? throw new InvalidOperationException("RetentionProviderInventoryUnavailable");
        if (info.Operation != "PgBackRestInfo" || info.RepositoryId != policy.RepositoryId || info.Stanza != policy.Stanza ||
            !info.Healthy || info.Inventory.Count > 100_000) throw new InvalidOperationException("RetentionProviderInventoryInvalid");
        var provider = info.Inventory.ToDictionary(x => x.Label, StringComparer.Ordinal);

        var points = await db.ClusterRecoveryPoints.AsNoTracking().Include(x => x.Nodes).ThenInclude(x => x.NodeBackupSet)
            .Where(x => x.ClusterId == policy.ClusterId && x.Nodes.Any(n => n.NodeBackupSet != null &&
                n.NodeBackupSet.ProviderRepositoryId == policy.RepositoryId && n.NodeBackupSet.ProviderStanza == policy.Stanza))
            .OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var walRequirements = points.SelectMany(point => point.Nodes.Where(n => n.NodeBackupSet != null &&
                n.NodeBackupSet.ProviderRepositoryId == policy.RepositoryId && n.NodeBackupSet.ProviderStanza == policy.Stanza)
            .Select(node => new { Point = point, Node = node, Set = node.NodeBackupSet! }))
            .Where(x => !string.IsNullOrWhiteSpace(x.Node.WalCoverageSegment)).ToArray();
        var exactWal = RetentionWalReadbackRules.Bound(walRequirements.Select(x => x.Node.WalCoverageSegment!).ToArray());
        var distinctWal = exactWal.Select(segment => walRequirements.First(x => x.Node.WalCoverageSegment == segment)).ToArray();
        if (walRequirements.Any(x => string.IsNullOrWhiteSpace(x.Node.WalCoverageProbeLsn)))
            throw new InvalidOperationException("RetentionWalLookupLimitOrEvidenceMissing");
        var provenWal = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var requirement in distinctWal)
        {
            var runNode = await db.BackupRunNodes.AsNoTracking().SingleOrDefaultAsync(x =>
                x.BackupRunId == requirement.Point.BackupRunId && x.CitusGroupId == groups[0], ct)
                ?? throw new InvalidOperationException("RetentionWalBindingMissing");
            var payload = JsonSerializer.SerializeToElement(new CitusManager.Contracts.CaptureWalCoverageProbePayloadV1(
                instance.InstanceId, policy.RepositoryId, policy.Stanza, requirement.Set.SystemIdentifier,
                requirement.Set.TimelineId, requirement.Set.PostgresMajor, requirement.Point.CoordinatorRestorePointLsn,
                runNode.Id, false, 60, 500, requirement.Node.WalCoverageProbeLsn,
                requirement.Node.WalCoverageSegment, requirement.Set.BackupStartLsn), JsonOptions);
            var id = await protocol.QueueAsync(new(instance.AgentId, instance.Id, BackupAgentOperation.CaptureWalCoverageProbe,
                1, payload, $"retention-wal:{policy.Id:N}:{requirement.Node.WalCoverageSegment}:{info.ObservedAt.UtcTicks}", 10), ct);
            var job = await waiter.WaitAsync(id, token => db.BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == id, token),
                TimeSpan.FromMinutes(10), ct);
            if (job.Status != NodeOperationStatus.Succeeded || job.ResultJson is null) throw new InvalidOperationException("RetentionWalLookupFailed");
            var result = JsonSerializer.Deserialize<CitusManager.Contracts.CaptureWalCoverageProbeResultV1>(job.ResultJson, JsonOptions)
                ?? throw new InvalidOperationException("RetentionWalLookupFailed");
            if (!result.CoverageProven || result.ProbeSegment != requirement.Node.WalCoverageSegment ||
                result.SystemIdentifier != requirement.Set.SystemIdentifier || result.TimelineId != requirement.Set.TimelineId)
                throw new InvalidOperationException("RetentionWalLookupFailed");
            provenWal[result.ProbeSegment] = RetentionWalReadbackRules.IntervalToken(result);
        }

        var graphSets = new List<RetentionBackupSet>(info.Inventory.Count);
        foreach (var item in info.Inventory)
        {
            var row = persisted.SingleOrDefault(x => x.ProviderBackupSetId == item.Label);
            graphSets.Add(new(item.Label, groups[0], item.Type switch { "full" => Domain.PhysicalBackupType.Full,
                    "diff" => Domain.PhysicalBackupType.Differential, "incr" => Domain.PhysicalBackupType.Incremental,
                    _ => throw new InvalidOperationException("RetentionProviderInventoryInvalid") }, item.PriorBackupLabel,
                row?.RepositorySizeBytes, !item.HasError, provenWal.Values.Order().ToArray()));
        }
        var graphPoints = points.Select(point =>
        {
            var nodes = point.Nodes.Where(n => n.NodeBackupSet is not null && n.NodeBackupSet.ProviderRepositoryId == policy.RepositoryId &&
                n.NodeBackupSet.ProviderStanza == policy.Stanza).ToArray();
            return new RetentionPoint(point.Id, point.CreatedAt, point.Restorability,
                nodes.Select(x => x.NodeBackupSet!.ProviderBackupSetId).ToArray(),
                nodes.Select(x => provenWal[x.WalCoverageSegment!]).ToArray(),
                true, 2, point.LastRestoreDrillAt is not null, false, false, false);
        }).ToArray();
        return new(policy.ClusterId, policy.RepositoryProfileId, policy.RepositoryId, policy.Stanza,
            string.Join('|', points.Select(x => x.TopologyFingerprint).Distinct().Order()), graphPoints, graphSets);
    }
}

public sealed class AgentRetentionExpirationAdapter(ControlDbContext db, IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter waiter, IRestoreAuthorizationKeyProvider keys, TimeProvider time) : IRetentionExpirationAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<RetentionExpirationReadback> ExpireAndReadBackAsync(RetentionExpirationRequest request, CancellationToken ct)
    {
        var sets = await db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == request.ClusterId &&
            x.ProviderRepositoryId == request.RepositoryId && x.ProviderStanza == request.Stanza).ToListAsync(ct);
        var groups = sets.Select(x => x.CitusGroupId).Distinct().ToArray();
        if (groups.Length != 1 || request.ExactBackupSetIds.Any(id => sets.All(x => x.ProviderBackupSetId != id)))
            throw new InvalidOperationException("RetentionAgentScopeAmbiguous");
        var binding = await db.BackupRunNodes.AsNoTracking().Where(x => x.CitusGroupId == groups[0] &&
            x.ProviderStanza == request.Stanza && x.AgentId != null && x.InstanceId != string.Empty)
            .OrderByDescending(x => x.CompletedAt).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("RetentionAgentBindingMissing");
        var instance = await db.BackupAgentInstances.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AgentId == binding.AgentId && x.InstanceId == binding.InstanceId, ct)
            ?? throw new InvalidOperationException("RetentionAgentBindingMissing");
        var profile = await db.PhysicalRepositoryProfiles.AsNoTracking().SingleAsync(x =>
            x.Id == request.RepositoryProfileId && x.RepositoryId == request.RepositoryId &&
            x.ManagementMode == RepositoryManagementMode.ManagerControlled && x.IsEnabled, ct);
        var issued = time.GetUtcNow(); var expires = request.AuthorizationExpiresAt;
        var key = keys.Open();
        using var privateKey = key.PrivateKey;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', binding.InstanceId,
            request.RepositoryId, request.Stanza, string.Join(',', request.ExactBackupSetIds), request.PlanHash,
            request.InventoryFingerprint, request.AuthorizationHash))));
        var canonical = string.Join('|', key.KeyId, key.Version, "retention-expiration", digest,
            issued.ToUniversalTime().ToString("O"), expires.ToUniversalTime().ToString("O"));
        var auth = new CitusManager.Contracts.RetentionExpirationAuthorizationV1(key.KeyId, key.Version, "retention-expiration", digest,
            issued, expires, Convert.ToBase64String(privateKey.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)));
        var payload = JsonSerializer.SerializeToElement(new CitusManager.Contracts.PgBackRestExpirePayloadV1(binding.InstanceId,
            request.RepositoryId, request.Stanza, profile.MinimumProviderVersion, profile.RequiredEncryption,
            request.ExactBackupSetIds, request.PlanHash, request.InventoryFingerprint, request.AuthorizationHash, auth));
        var jobId = await protocol.QueueAsync(new(binding.AgentId!.Value, instance.Id, BackupAgentOperation.PgBackRestExpire,
            1, payload, $"retention:{request.PlanHash}:{groups[0]}", Math.Max(1, (int)Math.Ceiling((expires - issued).TotalMinutes))), ct);
        var job = await waiter.WaitAsync(jobId, token => db.BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == jobId, token),
            expires - issued, ct);
        if (job.Status != NodeOperationStatus.Succeeded || string.IsNullOrWhiteSpace(job.ResultJson))
            throw new InvalidOperationException("RetentionAgentExpirationFailed");
        var result = JsonSerializer.Deserialize<CitusManager.Contracts.PgBackRestJobResultV1>(job.ResultJson)
            ?? throw new InvalidOperationException("RetentionAgentReadbackInvalid");
        if (result.RepositoryId != request.RepositoryId || result.Stanza != request.Stanza || result.Operation != "PgBackRestExpire")
            throw new InvalidOperationException("RetentionAgentReadbackInvalid");
        var existing = result.Inventory.Select(x => x.Label).ToArray();
        var requiredWal = RetentionWalReadbackRules.BoundIntervals(request.RequiredKeptWalSegments);
        var provenWal = new List<string>(requiredWal.Length);
        foreach (var requiredInterval in requiredWal)
        {
            var segment = RetentionWalReadbackRules.StopSegment(requiredInterval);
            var node = await db.ClusterRecoveryPointNodes.AsNoTracking().Include(x => x.RecoveryPoint).Include(x => x.NodeBackupSet)
                .Where(x => x.WalCoverageSegment == segment && x.NodeBackupSet != null &&
                    x.NodeBackupSet.ProviderRepositoryId == request.RepositoryId && x.NodeBackupSet.ProviderStanza == request.Stanza)
                .OrderByDescending(x => x.RecoveryPoint!.CreatedAt).FirstOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("RetentionWalBindingMissing");
            var runNode = await db.BackupRunNodes.AsNoTracking().SingleOrDefaultAsync(x =>
                x.BackupRunId == node.RecoveryPoint!.BackupRunId && x.CitusGroupId == node.CitusGroupId, ct)
                ?? throw new InvalidOperationException("RetentionWalBindingMissing");
            var nodeSet = node.NodeBackupSet ?? throw new InvalidOperationException("RetentionWalBindingMissing");
            var recovery = node.RecoveryPoint ?? throw new InvalidOperationException("RetentionWalBindingMissing");
            var walPayload = JsonSerializer.SerializeToElement(new CitusManager.Contracts.CaptureWalCoverageProbePayloadV1(
                binding.InstanceId, request.RepositoryId, request.Stanza, nodeSet.SystemIdentifier,
                nodeSet.TimelineId, nodeSet.PostgresMajor, recovery.CoordinatorRestorePointLsn,
                runNode.Id, false, 60, 500, node.WalCoverageProbeLsn, segment, nodeSet.BackupStartLsn), JsonOptions);
            var walId = await protocol.QueueAsync(new(binding.AgentId!.Value, instance.Id, BackupAgentOperation.CaptureWalCoverageProbe,
                1, walPayload, $"retention-post-expire-wal:{request.PlanHash}:{segment}", 10), ct);
            var walJob = await waiter.WaitAsync(walId, token => db.BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == walId, token),
                TimeSpan.FromMinutes(10), ct);
            if (walJob.Status != NodeOperationStatus.Succeeded || walJob.ResultJson is null)
                throw new InvalidOperationException("RetentionWalReadbackFailed");
            var walResult = JsonSerializer.Deserialize<CitusManager.Contracts.CaptureWalCoverageProbeResultV1>(walJob.ResultJson, JsonOptions)
                ?? throw new InvalidOperationException("RetentionWalReadbackFailed");
            if (!walResult.CoverageProven || walResult.ProbeSegment != segment)
                throw new InvalidOperationException("RetentionWalReadbackFailed");
            provenWal.Add(RetentionWalReadbackRules.IntervalToken(walResult));
        }
        return new(true, existing, provenWal, ClusterAwareRetentionPlanner.Hash(ClusterAwareRetentionPlanner.Canonical(result.Inventory)));
    }
}

public sealed class RetentionPlanService(ControlDbContext db, IRetentionExpirationAdapter adapter,
    Microsoft.Extensions.Options.IOptions<RetentionOptions> configured, TimeProvider time,
    CitusManager.Services.Manifests.IManifestKeyResolver manifestKeys, IRetentionInventoryCollector collector,
    IPhysicalBackupLeaseService leases, CitusManager.Services.BackupArtifacts.IBackupArtifactReader legacyArtifacts,
    CitusManager.Services.BackupStorage.IBackupStorageProviderFactory storageFactory, CitusManager.Security.IBackupSecretProtector secrets,
    IRecoveryFeatureGate featureGate)
{
    private readonly RetentionOptions options = configured.Value;

    public async Task<RecoveryRetentionPlan> CreateDryRunAsync(RecoveryRetentionPolicy policy,
        string? expectedInventoryFingerprint, Guid actor, CancellationToken ct)
    {
        await featureGate.EnsureNewWorkAllowedAsync(BackupEngine.PhysicalPitr, policy.ClusterId, ct);
        await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        var inventory = await collector.CollectAsync(policy, ct);
        inventory = await BindAuthoritativeStateAsync(policy, inventory, ct);
        var dry = ClusterAwareRetentionPlanner.Build(policy, inventory, time.GetUtcNow());
        if (expectedInventoryFingerprint is not null && expectedInventoryFingerprint != dry.InventoryFingerprint)
            throw new InvalidOperationException("RetentionExpectedInventoryDrift");
        var row = new RecoveryRetentionPlan
        {
            PolicyId = policy.Id, ClusterId = policy.ClusterId, RepositoryProfileId = policy.RepositoryProfileId,
            RepositoryId = policy.RepositoryId, Stanza = policy.Stanza, PlanJson = ClusterAwareRetentionPlanner.Canonical(dry),
            PlanHash = dry.PlanHash, InventoryFingerprint = dry.InventoryFingerprint, CreatedAt = time.GetUtcNow(),
            ExpiresAt = time.GetUtcNow().AddMinutes(Math.Clamp(options.AuthorizationLifetimeMinutes, 1, 30)), RequestedBy = actor
        };
        db.RecoveryRetentionPlans.Add(row);
        db.AuditEvents.Add(ClusterService.Audit(actor, "retention.plan-dry-run", "retention-plan", row.Id,
            new { row.PlanHash, candidates = dry.Candidates.Count, blockers = dry.GlobalBlockers.Count }));
        await db.SaveChangesAsync(ct); return row;
    }

    public async Task<RecoveryRetentionPlan> ApproveAsync(Guid id, Guid actor, int expectedVersion, CancellationToken ct)
    {
        var row = await db.RecoveryRetentionPlans.SingleAsync(x => x.Id == id, ct);
        if (row.Version != expectedVersion || row.ExpiresAt <= time.GetUtcNow() || row.Status is not (RetentionPlanStatus.Draft or RetentionPlanStatus.Approved))
            throw new DbUpdateConcurrencyException("RetentionPlanChanged");
        if (row.SecondApprovedBy is not null) throw new InvalidOperationException("RetentionPlanAlreadyApproved");
        if (row.RequestedBy == actor || row.FirstApprovedBy == actor)
            throw new InvalidOperationException("DistinctApproverRequired");
        if (row.FirstApprovedBy is null) row.FirstApprovedBy = actor;
        else { row.SecondApprovedBy = actor; row.Status = RetentionPlanStatus.Approved;
            row.AuthorizationHash = ClusterAwareRetentionPlanner.Hash(string.Join('|', row.Id, row.PlanHash,
                row.InventoryFingerprint, row.FirstApprovedBy, row.SecondApprovedBy, row.ExpiresAt.ToUniversalTime().ToString("O"))); }
        row.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actor, "retention.plan-approve", "retention-plan", row.Id,
            new { approval = row.SecondApprovedBy is null ? 1 : 2 }));
        await db.SaveChangesAsync(ct); return row;
    }

    public async Task ExecuteAsync(Guid id, string? expectedInventoryFingerprint, Guid actor, CancellationToken ct)
    {
        var row = await db.RecoveryRetentionPlans.SingleAsync(x => x.Id == id, ct);
        var policy = await db.RecoveryRetentionPolicies.SingleAsync(x => x.Id == row.PolicyId, ct);
        await featureGate.EnsureNewWorkAllowedAsync(BackupEngine.PhysicalPitr, policy.ClusterId, ct);
        await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        if (!options.ManagerControlledExpirationEnabled) throw new InvalidOperationException("GlobalManagerExpirationDisabled");
        if (await db.BackupRuns.AsNoTracking().AnyAsync(x => x.ClusterId == policy.ClusterId &&
            x.Engine == BackupEngine.PhysicalPitr && (x.Status == BackupRunStatus.Queued || x.Status == BackupRunStatus.Running ||
            x.Status == BackupRunStatus.RetryScheduled || x.Status == BackupRunStatus.Cancelling), ct) ||
            await db.RestoreDrillRuns.AsNoTracking().AnyAsync(x => x.SourceClusterId == policy.ClusterId &&
            (x.Status == RestoreDrillStatus.Queued || x.Status == RestoreDrillStatus.Running || x.Status == RestoreDrillStatus.CleaningUp), ct))
            throw new InvalidOperationException("RetentionActiveOperation");
        var current = await BindAuthoritativeStateAsync(policy, await collector.CollectAsync(policy, ct), ct);
        var dry = ClusterAwareRetentionPlanner.Build(policy, current, time.GetUtcNow());
        if (expectedInventoryFingerprint is not null && expectedInventoryFingerprint != dry.InventoryFingerprint)
            throw new InvalidOperationException("RetentionExpectedInventoryDrift");
        RetentionExecutionGuard.Validate(policy, row, dry, dry.InventoryFingerprint, time.GetUtcNow());
        var sets = dry.Candidates.SelectMany(x => x.BackupSetIds).Distinct(StringComparer.Ordinal).ToArray();
        if (sets.Length > options.MaximumBulkSets) throw new InvalidOperationException("RetentionBulkLimitExceeded");
        ct.ThrowIfCancellationRequested();
        var leaseKey = "retention:" + ClusterAwareRetentionPlanner.Hash(row.RepositoryId + "|" + row.Stanza);
        var owner = "retention-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
        await using var lease = await leases.TryAcquireAsync(leaseKey, row.Id, owner, ct)
            ?? throw new InvalidOperationException("RetentionLeaseBusy");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        row.Status = RetentionPlanStatus.Executing; row.MutationFencedAt ??= time.GetUtcNow(); row.Version++;
        await FenceCandidatesAsync(row, dry, actor, CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None);
        try
        {
            var receipt = await adapter.ExpireAndReadBackAsync(new(row.ClusterId, row.RepositoryProfileId, row.RepositoryId,
                row.Stanza, sets, dry.KeptBackupSetIds, dry.KeptWalSegments, row.PlanHash, row.InventoryFingerprint,
                row.AuthorizationHash!, row.ExpiresAt), linked.Token);
            if (!receipt.CommandAccepted || sets.Any(receipt.ExistingBackupSetIds.Contains) ||
                dry.KeptBackupSetIds.Any(x => !receipt.ExistingBackupSetIds.Contains(x)) ||
                !RetentionWalReadbackRules.Exact(dry.KeptWalSegments, receipt.ExistingWalSegments))
                throw new InvalidOperationException("RetentionReadbackUnsafe");
            await FinalizeSuccessAsync(row, dry, receipt, actor, CancellationToken.None);
            row.Status = RetentionPlanStatus.Succeeded;
        }
        catch (OperationCanceledException) { row.Status = RetentionPlanStatus.RecoveryRequired; row.SafeErrorCode = "ExpirationOutcomeUncertain"; throw; }
        catch { row.Status = RetentionPlanStatus.RecoveryRequired; row.SafeErrorCode = "ExpirationReadbackFailed"; throw; }
        finally { row.Version++; db.AuditEvents.Add(ClusterService.Audit(actor, "retention.plan-execute", "retention-plan", row.Id,
            new { row.Status, row.SafeErrorCode })); await db.SaveChangesAsync(CancellationToken.None); }
    }

    private async Task FenceCandidatesAsync(RecoveryRetentionPlan row, RetentionDryRun dry, Guid actor, CancellationToken ct)
    {
        var ids = dry.Candidates.Select(x => x.RecoveryPointId).Distinct().ToArray();
        var points = await db.ClusterRecoveryPoints.Include(x => x.BackupRun).Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        foreach (var point in points)
        {
            point.Restorability = BackupRestorability.Invalid; point.ReconciliationDegraded = true;
            point.ReconciliationReason = "RetentionMutationInProgress"; point.LastReconciledAt = time.GetUtcNow();
            point.ReconciliationEvidenceJson = ClusterAwareRetentionPlanner.Canonical(new { schemaVersion = 1,
                code = "RetentionMutationInProgress", row.PlanHash, row.RepositoryId, row.Stanza, observedAt = time.GetUtcNow() });
            point.Version++; if (point.BackupRun is not null) { point.BackupRun.Restorability = BackupRestorability.Invalid; point.BackupRun.Version++; }
            db.AuditEvents.Add(ClusterService.Audit(actor, "retention.point-fenced", "recovery-point", point.Id,
                new { row.PlanHash, row.RepositoryId, row.Stanza }));
        }
    }

    private async Task FinalizeSuccessAsync(RecoveryRetentionPlan row, RetentionDryRun dry,
        RetentionExpirationReadback receipt, Guid actor, CancellationToken ct)
    {
        var deleted = dry.Candidates.SelectMany(x => x.BackupSetIds).Distinct(StringComparer.Ordinal).ToArray();
        var sets = await db.NodeBackupSets.Where(x => x.ClusterId == row.ClusterId && x.ProviderRepositoryId == row.RepositoryId &&
            x.ProviderStanza == row.Stanza && deleted.Contains(x.ProviderBackupSetId)).ToListAsync(ct);
        foreach (var set in sets)
        {
            if (receipt.ExistingBackupSetIds.Contains(set.ProviderBackupSetId)) throw new InvalidOperationException("RetentionReadbackUnsafe");
            set.IsCurrentlyAvailable = false; set.LastReconciledAt = time.GetUtcNow();
            db.NodeBackupSetReconciliationObservations.Add(new() { NodeBackupSetId = set.Id, ExistsAtProvider = false,
                ObservedSystemIdentifier = set.SystemIdentifier, ObservedTimelineId = set.TimelineId,
                ObservedPostgresMajor = set.PostgresMajor, ProviderObservationJson = ClusterAwareRetentionPlanner.Canonical(new
                { schemaVersion = 1, code = "ExpiredByRetentionPlan", row.PlanHash, receipt.InventoryFingerprint }), ObservedAt = time.GetUtcNow() });
        }
        var ids = dry.Candidates.Select(x => x.RecoveryPointId).Distinct().ToArray();
        var points = await db.ClusterRecoveryPoints.Include(x => x.BackupRun).Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        foreach (var point in points)
        {
            point.Restorability = BackupRestorability.Expired; point.ReconciliationDegraded = false;
            point.ReconciliationReason = "ExpiredByRetentionPlan"; point.LastReconciledAt = time.GetUtcNow();
            point.ReconciliationEvidenceJson = ClusterAwareRetentionPlanner.Canonical(new { schemaVersion = 1,
                code = "ExpiredByRetentionPlan", row.PlanHash, row.RepositoryId, row.Stanza, deletedSets = deleted, observedAt = time.GetUtcNow() });
            point.Version++; if (point.BackupRun is not null) { point.BackupRun.Restorability = BackupRestorability.Expired; point.BackupRun.Version++; }
            db.AuditEvents.Add(ClusterService.Audit(actor, "retention.point-expired", "recovery-point", point.Id,
                new { row.PlanHash, row.RepositoryId, row.Stanza, deletedSets = deleted.Length }));
        }
    }

    public async Task ResumeRecoveryAsync(Guid id, string expectedInventoryFingerprint, Guid actor, int expectedVersion, CancellationToken ct)
    {
        var row = await db.RecoveryRetentionPlans.SingleAsync(x => x.Id == id, ct);
        if (row.Status != RetentionPlanStatus.RecoveryRequired || row.Version != expectedVersion || row.MutationFencedAt is null)
            throw new DbUpdateConcurrencyException("RetentionRecoveryStateChanged");
        var policy = await db.RecoveryRetentionPolicies.SingleAsync(x => x.Id == row.PolicyId, ct);
        var inventory = await BindAuthoritativeStateAsync(policy, await collector.CollectAsync(policy, ct), ct);
        var dry = ClusterAwareRetentionPlanner.Build(policy, inventory, time.GetUtcNow());
        if (dry.InventoryFingerprint != expectedInventoryFingerprint)
            throw new InvalidOperationException("RetentionRecoveryProofMismatch");
        if (row.ExpiresAt <= time.GetUtcNow())
        { await ReconcileReadbackOnlyAsync(row, inventory, actor, ct); return; }
        if (dry.PlanHash != row.PlanHash || dry.GlobalBlockers.Count != 0 || dry.Candidates.Any(x => x.Blockers.Count != 0))
            throw new InvalidOperationException("RetentionRecoveryProofMismatch");
        row.Status = RetentionPlanStatus.Executing; row.SafeErrorCode = null; row.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actor, "retention.recovery-resume", "retention-plan", row.Id,
            new { row.PlanHash, row.InventoryFingerprint })); await db.SaveChangesAsync(ct);
        await ExecuteAsync(row.Id, expectedInventoryFingerprint, actor, ct);
    }

    public async Task ReconcileReadbackOnlyAsync(RecoveryRetentionPlan row, RetentionInventory current, Guid actor, CancellationToken ct)
    {
        var frozen = JsonSerializer.Deserialize<RetentionDryRun>(row.PlanJson)
            ?? throw new InvalidOperationException("RetentionFrozenPlanInvalid");
        var existing = current.BackupSets.Where(x => x.Available).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var candidateSets = frozen.Candidates.SelectMany(x => x.BackupSetIds).Distinct(StringComparer.Ordinal).ToArray();
        var keptOk = frozen.KeptBackupSetIds.All(existing.Contains) && RetentionWalReadbackRules.Exact(frozen.KeptWalSegments,
            current.BackupSets.Where(x => x.Available).SelectMany(x => x.WalSegments).Distinct(StringComparer.Ordinal).ToArray());
        var present = candidateSets.Count(existing.Contains);
        if (!keptOk || present is > 0 && present < candidateSets.Length)
        { row.Status = RetentionPlanStatus.RecoveryRequired; row.SafeErrorCode = "RetentionReadbackPartialOrUnsafe"; }
        else if (present == 0)
        {
            var receipt = new RetentionExpirationReadback(true, existing.ToArray(), frozen.KeptWalSegments,
                ClusterAwareRetentionPlanner.Hash(ClusterAwareRetentionPlanner.Canonical(current)));
            await FinalizeSuccessAsync(row, frozen, receipt, actor, ct); row.Status = RetentionPlanStatus.Succeeded; row.SafeErrorCode = null;
        }
        else { row.Status = RetentionPlanStatus.Invalidated; row.SafeErrorCode = "RetentionNoMutationObservedReplanRequired"; }
        row.Version++; db.AuditEvents.Add(ClusterService.Audit(actor, "retention.readback-only", "retention-plan", row.Id,
            new { row.Status, row.SafeErrorCode, candidateSets = candidateSets.Length, present })); await db.SaveChangesAsync(ct);
    }

    public async Task ReconcileStaleAsync(Guid id, CancellationToken ct)
    {
        var row = await db.RecoveryRetentionPlans.SingleAsync(x => x.Id == id, ct);
        if (row.Status != RetentionPlanStatus.Executing || row.MutationFencedAt is null) return;
        var policy = await db.RecoveryRetentionPolicies.SingleAsync(x => x.Id == row.PolicyId, ct);
        var current = await BindAuthoritativeStateAsync(policy, await collector.CollectAsync(policy, ct), ct);
        if (row.ExpiresAt <= time.GetUtcNow()) await ReconcileReadbackOnlyAsync(row, current, Guid.Empty, ct);
        else await ExecuteAsync(id, null, Guid.Empty, ct);
    }

    private async Task<RetentionInventory> BindAuthoritativeStateAsync(RecoveryRetentionPolicy policy,
        RetentionInventory inventory, CancellationToken ct)
    {
        if (inventory.ClusterId != policy.ClusterId || inventory.RepositoryProfileId != policy.RepositoryProfileId)
            throw new InvalidOperationException("RetentionScopeMismatch");
        var now = time.GetUtcNow(); var pointIds = inventory.Points.Select(x => x.Id).ToArray();
        var dbPoints = await db.ClusterRecoveryPoints.AsNoTracking().Include(x => x.Nodes).ThenInclude(x => x.NodeBackupSet)
            .Where(x => x.ClusterId == policy.ClusterId && x.Nodes.Any(n => n.NodeBackupSet != null &&
                n.NodeBackupSet.ProviderRepositoryId == policy.RepositoryId && n.NodeBackupSet.ProviderStanza == policy.Stanza))
            .ToListAsync(ct);
        if (dbPoints.Count != inventory.Points.Count || dbPoints.Any(x => !pointIds.Contains(x.Id)))
            throw new InvalidOperationException("RetentionPointInventoryDrift");
        var protections = await db.RecoveryPointProtections.AsNoTracking().Where(x => pointIds.Contains(x.RecoveryPointId) &&
            x.ReleasedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now)).ToListAsync(ct);
        var activeRestores = await db.RestoreRuns.AsNoTracking().Where(x => x.SourceClusterId == policy.ClusterId &&
            x.Status != RestoreRunStatus.Succeeded && x.Status != RestoreRunStatus.Failed &&
            x.Status != RestoreRunStatus.Cancelled && x.Status != RestoreRunStatus.RecoveryResolved)
            .Select(x => x.RecoveryPointId).Where(x => x != null).ToListAsync(ct);
        var byId = dbPoints.ToDictionary(x => x.Id);
        var bound = new List<RetentionPoint>(inventory.Points.Count);
        foreach (var point in inventory.Points)
        {
            var persisted = byId[point.Id];
            var manifestValid = false; var manifestVersion = 0;
            try
            {
                using var document = JsonDocument.Parse(persisted.ManifestJson);
                manifestVersion = document.RootElement.GetProperty("formatVersion").GetInt32();
                if (manifestVersion == 2)
                {
                    var manifest = new CitusManager.Services.Manifests.ManifestV2Reader(manifestKeys)
                        .Read(Encoding.UTF8.GetBytes(persisted.ManifestJson));
                    manifestValid = manifest.Cluster.ClusterId == persisted.ClusterId &&
                        string.Equals(manifest.Signature.Value, persisted.ManifestHmac, StringComparison.Ordinal);
                }
                else if (manifestVersion == 1)
                {
                    var artifact = await db.BackupArtifacts.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.BackupRunId == persisted.BackupRunId && x.Kind == BackupArtifactKind.ClusterManifest && x.RequiredForRestore, ct);
                    var copy = await db.BackupDestinationCopies.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.BackupRunId == persisted.BackupRunId && x.ManifestCommitted && x.Status == BackupCopyStatus.Succeeded, ct);
                    if (artifact is null || copy is null) throw new CitusManager.Services.Manifests.ManifestIntegrityException("Legacy committed manifest binding is missing.");
                    var snapshot = JsonSerializer.Deserialize<StorageProfileVersion>(secrets.Unprotect(copy.ProtectedStorageSnapshot))
                        ?? throw new CitusManager.Services.Manifests.ManifestIntegrityException("Legacy storage binding is invalid.");
                    var legacy = await new CitusManager.Services.Manifests.ManifestV1Reader(legacyArtifacts)
                        .ReadAsync(artifact.RelativePath, storageFactory.Create(snapshot), ct);
                    manifestValid = legacy.FormatVersion == 1 && legacy.HmacSha256 == persisted.ManifestHmac;
                }
            }
            catch (Exception exception) when (exception is JsonException or CitusManager.Services.Manifests.ManifestIntegrityException)
            { manifestValid = false; }
            var exact = persisted.Nodes.Where(x => x.NodeBackupSet is not null &&
                x.NodeBackupSet.ProviderRepositoryId == policy.RepositoryId && x.NodeBackupSet.ProviderStanza == policy.Stanza)
                .Select(x => x.NodeBackupSet!.ProviderBackupSetId)
                .Order(StringComparer.Ordinal).ToArray();
            if (!exact.SequenceEqual(point.BackupSetIds.Order(StringComparer.Ordinal)))
                throw new InvalidOperationException("RetentionPointDependencyDrift");
            bound.Add(point with
            {
                Restorability = persisted.Restorability,
                ManifestValid = manifestValid && point.ManifestValid,
                ManifestVersion = manifestVersion,
                ActiveOperation = point.ActiveOperation || activeRestores.Contains(point.Id),
                Pinned = protections.Any(x => x.RecoveryPointId == point.Id && x.Kind == RecoveryPointProtectionKind.Pin),
                LegalHold = protections.Any(x => x.RecoveryPointId == point.Id && x.Kind == RecoveryPointProtectionKind.LegalHold)
            });
        }
        var dbSets = await db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == policy.ClusterId &&
            x.ProviderRepositoryId == policy.RepositoryId && x.ProviderStanza == policy.Stanza).ToListAsync(ct);
        var supplied = inventory.BackupSets.ToDictionary(x => x.Id, StringComparer.Ordinal);
        foreach (var set in dbSets)
            if (!supplied.TryGetValue(set.ProviderBackupSetId, out var item) || item.Available != set.IsCurrentlyAvailable ||
                item.GroupId != set.CitusGroupId || item.Type != set.Type || item.Bytes != set.RepositorySizeBytes)
                throw new InvalidOperationException("RetentionBackupInventoryDrift");
        return inventory with { Points = bound };
    }
}

public sealed class RetentionReconciliationWorker(IServiceScopeFactory scopes,
    Microsoft.Extensions.Options.IOptions<RetentionOptions> configured, TimeProvider time,
    ILogger<RetentionReconciliationWorker> logger) : BackgroundService
{
    private readonly RetentionOptions options = configured.Value;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.ExternalReconciliationEnabled && !options.ManagerControlledExpirationEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(options.ReconciliationPollMinutes, 5, 1440)), time);
        do
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogWarning(exception, "Retention reconciliation sweep failed safely."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var limit = Math.Clamp(options.MaximumPoliciesPerSweep, 1, 100);
        var policies = options.ExternalReconciliationEnabled
            ? await db.RecoveryRetentionPolicies.AsNoTracking().Where(x => x.ManagementMode == RepositoryManagementMode.ExternalRetention)
                .OrderBy(x => x.CreatedAt).Take(limit).Select(x => x.Id).ToArrayAsync(ct)
            : [];
        var drift = scope.ServiceProvider.GetRequiredService<ExternalRetentionDriftService>();
        var leaseProvider = scope.ServiceProvider.GetRequiredService<IPhysicalBackupLeaseService>();
        foreach (var id in policies)
        {
            try
            {
                await using var lease = await leaseProvider.TryAcquireAsync("retention-reconcile:" + id.ToString("N"), id,
                    "retention-worker-" + Environment.ProcessId, ct);
                if (lease is null) continue;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
                await drift.ApplyAsync(id, linked.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "External retention inventory unknown for policy {PolicyId}.", id);
                var policy = await db.RecoveryRetentionPolicies.AsNoTracking().SingleAsync(x => x.Id == id, CancellationToken.None);
                var fingerprint = "retention-provider-unknown-" + id.ToString("N");
                var alert = await db.Alerts.SingleOrDefaultAsync(x => x.ClusterId == policy.ClusterId && x.Fingerprint == fingerprint &&
                    x.State != AlertState.Resolved, CancellationToken.None);
                if (alert is null) db.Alerts.Add(new AlertRecord { ClusterId = policy.ClusterId, Fingerprint = fingerprint,
                    Title = "Retention provider inventory is unknown", Detail = "No recovery point was expired because provider/archive evidence was unavailable.",
                    Severity = AlertSeverity.Critical, FirstSeenAt = time.GetUtcNow(), LastSeenAt = time.GetUtcNow() });
                else alert.LastSeenAt = time.GetUtcNow();
                db.AuditEvents.Add(ClusterService.Audit(null, "retention.external-drift-unknown", "retention-policy", id,
                    new { code = "ProviderInventoryUnknown" })); await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        var stale = options.ManagerControlledExpirationEnabled
            ? await db.RecoveryRetentionPlans.AsNoTracking().Where(x => x.Status == RetentionPlanStatus.Executing && x.MutationFencedAt != null)
            .OrderBy(x => x.MutationFencedAt).Take(limit).Select(x => x.Id).ToArrayAsync(ct)
            : [];
        foreach (var id in stale)
        {
            try { await scope.ServiceProvider.GetRequiredService<RetentionPlanService>().ReconcileStaleAsync(id, ct); }
            catch (Exception exception) { logger.LogWarning(exception, "Stale retention plan {PlanId} remains recovery-required.", id); }
        }
    }
}
