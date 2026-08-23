using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed class PhysicalRestoreOrchestratorOptions
{
    public const string SectionName = "Backup:PhysicalRestoreOrchestrator";
    public int MaximumConcurrency { get; set; } = 4;
    public int MaximumPerHost { get; set; } = 1;
    public int JobTimeoutMinutes { get; set; } = 30;
    public int ConfirmationTokenMinutes { get; set; } = 15;
    public int BarrierTokenMinutes { get; set; } = 2;
    public int IdentityFreshnessMinutes { get; set; } = 5;
    public int RecoveryPointEvidenceFreshnessMinutes { get; set; } = 120;
    public string ProtectedPrivateKeyPkcs8 { get; set; } = string.Empty;
    public string PublicKeyId { get; set; } = string.Empty;
    public int PublicKeyVersion { get; set; }
}

public sealed record RestoreSigningKey(string KeyId, int Version, ECDsa PrivateKey);

public interface IRestoreAuthorizationKeyProvider
{
    RestoreSigningKey Open();
}

/// <summary>The private key must arrive already protected by the application's secret provider.</summary>
public sealed class ProtectedRestoreAuthorizationKeyProvider(
    IBackupSecretProtector protector,
    Microsoft.Extensions.Options.IOptions<PhysicalRestoreOrchestratorOptions> configured)
    : IRestoreAuthorizationKeyProvider
{
    public RestoreSigningKey Open()
    {
        var options = configured.Value;
        if (string.IsNullOrWhiteSpace(options.ProtectedPrivateKeyPkcs8) ||
            string.IsNullOrWhiteSpace(options.PublicKeyId) || options.PublicKeyVersion <= 0)
            throw new InvalidOperationException("Physical restore signing key is unavailable.");
        var bytes = protector.UnprotectBytes(options.ProtectedPrivateKeyPkcs8);
        try
        {
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(bytes, out var read);
            if (read != bytes.Length || key.KeySize < 256) { key.Dispose(); throw new CryptographicException(); }
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
            if (options.PublicKeyId.Length != 64 || !options.PublicKeyId.All(Uri.IsHexDigit) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(fingerprint),
                    Encoding.UTF8.GetBytes(options.PublicKeyId.ToLowerInvariant())))
            { key.Dispose(); throw new CryptographicException("Restore signing public-key identity does not match its private key."); }
            return new(options.PublicKeyId, options.PublicKeyVersion, key);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public sealed record StartPhysicalRestoreRequestV1(string ConfirmationPhrase);
public sealed record PhysicalRestoreProgressV1(Guid RestoreRunId, string Status, string Phase,
    bool AllNodesReachedTarget, IReadOnlyList<PhysicalRestoreNodeProgressV1> Nodes, string? SafeError);
public sealed record PhysicalRestoreNodeProgressV1(int GroupId, string Status, string Phase,
    bool TargetReached, bool Promoted, string? SafeError);

public interface IPhysicalRestoreOrchestrator
{
    Task QueueConfirmedAsync(Guid runId, Guid targetClusterId, string phrase, Guid actorId, CancellationToken cancellationToken);
    Task ExecuteAsync(Guid runId, CancellationToken cancellationToken);
    Task<PhysicalRestoreProgressV1?> GetAsync(Guid runId, Guid targetClusterId, CancellationToken cancellationToken);
}

/// <summary>
/// IMPACT/DESTRUCTIVE state machine. Every mutating phase has one immutable agent idempotency key.
/// A terminal failure is never retried. RecoveryRequired deliberately leaves network-isolated targets untouched.
/// </summary>
public sealed class PhysicalRestoreOrchestrator(
    ControlDbContext db,
    IPhysicalRestorePlanService plans,
    IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter completion,
    IPhysicalBackupLeaseService leases,
    IRestoreAuthorizationKeyProvider keyProvider,
    IServiceScopeFactory scopes,
    Microsoft.Extensions.Options.IOptions<PhysicalRestoreOrchestratorOptions> configured,
    TimeProvider time,
    IRecoveryFeatureGate featureGate) : IPhysicalRestoreOrchestrator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions StrictJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    private readonly PhysicalRestoreOrchestratorOptions _options = configured.Value;

    public async Task QueueConfirmedAsync(Guid runId, Guid targetClusterId, string phrase, Guid actorId, CancellationToken ct)
    {
        var pending = await db.RestoreRuns.AsNoTracking().Where(x => x.Id == runId && x.TargetClusterId == targetClusterId)
            .Select(x => new { x.SourceClusterId }).SingleOrDefaultAsync(ct);
        if (pending is null)
            throw new KeyNotFoundException("Physical restore run not found for the target cluster.");
        await featureGate.EnsureNewWorkAllowedAsync(Domain.BackupEngine.PhysicalPitr, pending.SourceClusterId, ct);
        await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (!await plans.VerifyAndConsumeConfirmationAsync(runId, phrase, actorId, ct))
            throw new InvalidOperationException("Physical restore confirmation is invalid, expired, or already consumed.");
        var changed = await db.RestoreRuns.Where(x => x.Id == runId && x.Status == RestoreRunStatus.Planned &&
                x.ConfirmationChallengeUsedAt != null && x.RequestedBy == actorId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, RestoreRunStatus.Queued)
                .SetProperty(x => x.DestructiveActionAcknowledged, true)
                .SetProperty(x => x.CurrentPhase, "Confirmed")
                .SetProperty(x => x.HeartbeatAt, time.GetUtcNow()), ct);
        if (changed != 1) throw new InvalidOperationException("Physical restore confirmation could not be queued exactly once.");
        db.AuditEvents.Add(ClusterService.Audit(actorId, "physical-restore.confirm", "restore-run", runId,
            new { targetClusterId, confirmationConsumed = true }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task ExecuteAsync(Guid runId, CancellationToken ct)
    {
        var owner = $"restore-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var seed = await LoadAsync(runId, ct);
        if (seed.Status is not (RestoreRunStatus.Queued or RestoreRunStatus.Running)) return;
        if (seed.Status == RestoreRunStatus.Queued)
        {
            var sourceClusterId = await db.RestoreRuns.AsNoTracking().Where(x => x.Id == runId)
                .Select(x => x.SourceClusterId).SingleAsync(ct);
            await featureGate.EnsureNewWorkAllowedAsync(Domain.BackupEngine.PhysicalPitr, sourceClusterId, ct);
            await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        }
        await using var clusterLease = await leases.TryAcquireAsync($"restore-cluster:{seed.TargetClusterId:N}", runId, owner, ct);
        if (clusterLease is null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, clusterLease.LeaseLost);
        var monitor = MonitorRunAsync(runId, linked);
        var mutated = seed.Nodes.Any(x => PhaseOrdinal(x.CurrentPhase) >= PhaseOrdinal("StopInstance"));
        try
        {
            var run = await PreflightAsync(runId, linked.Token);
            RecoveryScaleGuards.RequireBoundedNodeCount(run.Nodes.Count);
            await ExecuteFreshIdentityPreflightAsync(run, linked.Token);
            // Identity discovery may take time. Re-read the immutable plan, BR-0505 eligibility,
            // provider dependencies and target bindings immediately before the first mutation.
            run = await PreflightAsync(runId, linked.Token);
            var signing = keyProvider.Open();
            using var signingPrivateKey = signing.PrivateKey;
            EnsureAgentSigningBindings(run, signing);
            await SetRunningAsync(runId, linked.Token);

            await ExecuteBarrierPhase(run, "StopInstance", BackupAgentOperation.StopInstance, signing, false, linked.Token);
            mutated = true;
            await ExecuteBarrierPhase(run, "PrepareDataDirectory", BackupAgentOperation.PrepareDataDirectory, signing, false, linked.Token);
            await ExecuteBarrierPhase(run, "RestoreBackupSet", BackupAgentOperation.RestoreBackupSet, signing, false, linked.Token);
            await ExecuteBarrierPhase(run, "ConfigureRecovery", BackupAgentOperation.ConfigureRecovery, signing, false, linked.Token);
            await ExecuteBarrierPhase(run, "StartIsolated", BackupAgentOperation.StartIsolated, signing, false, linked.Token);
            await ExecuteBarrierPhase(run, "ObserveRecoveryTarget", BackupAgentOperation.ObserveRecoveryTarget, signing, false, linked.Token);

            await using var barrierScope = scopes.CreateAsyncScope();
            var barrierDb = barrierScope.ServiceProvider.GetRequiredService<ControlDbContext>();
            await using var transaction = await barrierDb.Database.BeginTransactionAsync(linked.Token);
            var barrier = await barrierDb.RestoreRuns.Include(x => x.Nodes).SingleAsync(x => x.Id == runId, linked.Token);
            if (barrier.Status != RestoreRunStatus.Running || barrier.Nodes.Any(x => !x.RecoveryTargetReached || x.CurrentPhase != "ObserveRecoveryTarget"))
                throw new InvalidOperationException("All-node recovery target barrier is not satisfied.");
            barrier.AllNodesReachedTarget = true;
            barrier.CurrentPhase = "TargetBarrierCommitted";
            barrier.HeartbeatAt = time.GetUtcNow();
            barrierDb.AuditEvents.Add(ClusterService.Audit(barrier.RequestedBy, "physical-restore.target-barrier",
                "restore-run", barrier.Id, new { targetClusterId = barrier.TargetClusterId, groups = barrier.Nodes.Count }));
            await barrierDb.SaveChangesAsync(linked.Token);
            await transaction.CommitAsync(linked.Token);

            // Every mapped target is a new primary. Workers promote first while network-isolated;
            // the coordinator promotes last. Resume is reserved for a future explicit standby role.
            var promotionOrder = PromotionOrder(run.Nodes);
            var workerGroups = promotionOrder.Take(promotionOrder.Count - 1).ToHashSet();
            var workers = run.Nodes.Where(x => workerGroups.Contains(x.CitusGroupId)).ToArray();
            if (workers.Length > 0)
                await ExecuteBarrierPhase(run with { Nodes = workers.ToList() }, "Promote", BackupAgentOperation.Promote, signing, true, linked.Token);
            var coordinator = run.Nodes.Where(x => x.CitusGroupId == 0).ToArray();
            if (coordinator.Length != 1) throw new InvalidOperationException("Exactly one coordinator target is required.");
            await ExecuteBarrierPhase(run with { Nodes = coordinator.ToList() }, "Promote", BackupAgentOperation.Promote, signing, true, linked.Token);

            await db.RestoreRuns.Where(x => x.Id == runId && x.Status == RestoreRunStatus.Running && x.AllNodesReachedTarget)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, RestoreRunStatus.Succeeded)
                    .SetProperty(x => x.CurrentPhase, "RestoredIsolated")
                    .SetProperty(x => x.CompletedAt, time.GetUtcNow())
                    .SetProperty(x => x.HeartbeatAt, time.GetUtcNow()), linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || linked.IsCancellationRequested)
        {
            await ApplyTerminalFailureAsync(runId, mutated, cancelled: true);
        }
        catch (Exception)
        {
            await ApplyTerminalFailureAsync(runId, mutated, cancelled: false);
        }
        finally
        {
            linked.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
        }
    }

    private async Task<PhysicalPlanRuntime> PreflightAsync(Guid runId, CancellationToken ct)
    {
        var entity = await db.RestoreRuns.AsNoTracking().Include(x => x.Nodes).SingleAsync(x => x.Id == runId, ct);
        if (entity.Status is not (RestoreRunStatus.Queued or RestoreRunStatus.Running) ||
            !entity.DestructiveActionAcknowledged || entity.ConfirmationChallengeUsedAt is null ||
            string.IsNullOrWhiteSpace(entity.RestorePlanJson) || string.IsNullOrWhiteSpace(entity.RestorePlanHash))
            throw new InvalidOperationException("Confirmed immutable physical restore plan is unavailable.");
        var actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entity.RestorePlanJson)));
        if (!Fixed(actual, entity.RestorePlanHash)) throw new InvalidOperationException("Physical restore plan hash changed.");
        var point = await db.ClusterRecoveryPoints.AsNoTracking().Include(x => x.Nodes)
            .ThenInclude(x => x.NodeBackupSet).ThenInclude(x => x!.ReconciliationObservations)
            .SingleAsync(x => x.Id == entity.RecoveryPointId, ct);
        var now = time.GetUtcNow();
        var evidenceFreshness = TimeSpan.FromMinutes(Math.Clamp(_options.RecoveryPointEvidenceFreshnessMinutes, 5, 1440));
        PhysicalRecoveryPointReconciliationRules.EnsureRestoreEligible(point, now, evidenceFreshness);
        var plan = JsonSerializer.Deserialize<PhysicalRestorePlanV1>(entity.RestorePlanJson, JsonOptions)
            ?? throw new InvalidOperationException("Physical restore plan is invalid.");
        if (plan.RecoveryPointId != point.Id || plan.Nodes.Count != entity.Nodes.Count || plan.Nodes.Count > RecoveryScaleGuards.MaximumMandatoryGroups ||
            !ValidRecoveryTargetName(plan.RecoveryPointName))
            throw new InvalidOperationException("Physical restore plan binding changed.");
        foreach (var node in entity.Nodes)
        {
            var frozen = plan.Nodes.SingleOrDefault(x => x.CitusGroupId == node.CitusGroupId);
            var recoveryNode = point.Nodes.SingleOrDefault(x => x.CitusGroupId == node.CitusGroupId);
            var set = recoveryNode?.NodeBackupSet;
            var latest = set?.ReconciliationObservations.OrderByDescending(x => x.ObservedAt)
                .ThenByDescending(x => x.Id).FirstOrDefault();
            var agent = await db.BackupAgentRegistrations.AsNoTracking().Include(x => x.Instances).SingleAsync(x => x.Id == node.TargetAgentId, ct);
            var instance = agent.Instances.SingleOrDefault(x => x.InstanceId == node.TargetInstanceId);
            if (frozen is null || instance is null || agent.IsRevoked || frozen.TargetAgentId != agent.Id ||
                frozen.TargetInstanceId != instance.InstanceId || frozen.TargetDataDirectoryHash != instance.DataDirectoryHash ||
                frozen.TargetSystemIdentifier != instance.SystemIdentifier || frozen.TargetTimelineId != instance.TimelineId ||
                frozen.PostgresMajor != instance.PostgresMajor || frozen.SourceBackupSetId != node.SourceBackupSetId ||
                recoveryNode?.NodeBackupSetId != frozen.SourceBackupSetId || set is null ||
                set.Origin != NodeBackupSetOrigin.ManagerCreated || !set.IsCurrentlyAvailable ||
                set.Provider != frozen.Provider || set.ProviderRepositoryId != frozen.RepositoryId ||
                set.ProviderStanza != frozen.Stanza || set.ProviderBackupSetId != frozen.BackupSetId ||
                set.SystemIdentifier != frozen.SourceSystemIdentifier || set.TimelineId != frozen.SourceTimelineId ||
                set.PostgresMajor != frozen.PostgresMajor || latest is null || !latest.ExistsAtProvider ||
                now - latest.ObservedAt > evidenceFreshness || latest.SystemIdentifierDrifted || latest.TimelineDrifted ||
                latest.PostgresMajorDrifted || latest.WalGapDetected)
                throw new InvalidOperationException("Physical restore target identity or exact backup set changed.");
        }
        return new(entity.Id, entity.RecoveryPointId!.Value, entity.RestorePlanHash, RecoveryTarget(plan),
            plan.Nodes, entity.Nodes, entity.Status, entity.TargetClusterId, entity.DestructiveActionAcknowledged,
            entity.ConfirmationChallengeUsedAt);
    }

    private void EnsureAgentSigningBindings(PhysicalPlanRuntime run, RestoreSigningKey signing)
    {
        var ids = run.Nodes.Select(x => x.TargetAgentId).Distinct().ToArray();
        var agents = db.BackupAgentRegistrations.AsNoTracking().Where(x => ids.Contains(x.Id)).ToArray();
        if (agents.Length != ids.Length || agents.Any(x => x.RestoreAuthorizationKeyId != signing.KeyId ||
            x.RestoreAuthorizationKeyVersion != signing.Version))
            throw new InvalidOperationException("Enrolled target agents do not match the active restore authorization public key.");
    }

    private async Task ExecuteFreshIdentityPreflightAsync(PhysicalPlanRuntime run, CancellationToken ct)
    {
        var maximum = Math.Clamp(_options.MaximumConcurrency, 1, 8);
        using var semaphore = new SemaphoreSlim(maximum, maximum);
        var passed = await Task.WhenAll(run.Nodes.Select(async node =>
        {
            await semaphore.WaitAsync(ct);
            try { return await ExecuteFreshIdentityNodeAsync(run, node, ct); }
            finally { semaphore.Release(); }
        }));
        if (passed.Any(x => !x))
            throw new InvalidOperationException("Fresh target identity preflight failed before mutation.");
    }

    private async Task<bool> ExecuteFreshIdentityNodeAsync(PhysicalPlanRuntime run, RestoreRunNode node, CancellationToken ct)
    {
        var frozen = run.PlanNodes.Single(x => x.CitusGroupId == node.CitusGroupId);
        await using var scope = scopes.CreateAsyncScope();
        var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var instanceRowId = await scoped.BackupAgentInstances
            .Where(x => x.AgentId == node.TargetAgentId && x.InstanceId == node.TargetInstanceId)
            .Select(x => x.Id).SingleAsync(ct);
        var key = $"restore-preflight:{run.Id:N}:{DeterministicNodeId(run.Id, node.CitusGroupId):N}";
        var payload = new DiscoverPostgresIdentityPayloadV1(node.TargetInstanceId, frozen.TargetDataDirectoryHash);
        var existing = await scoped.BackupAgentJobs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.AgentId == node.TargetAgentId && x.IdempotencyKey == key, ct);
        BackupAgentJob job;
        if (existing is not null)
        {
            if (!IdentityJobMatches(existing, node.TargetAgentId, instanceRowId, payload)) return false;
            job = !BackupAgentJobCompletionWaiter.IsTerminal(existing.Status)
                ? await completion.WaitAsync(existing.Id, token => ReadJobAsync(existing.Id, token),
                    TimeSpan.FromMinutes(10), ct) : existing;
        }
        else
        {
            var jobId = await protocol.QueueAsync(new(node.TargetAgentId, instanceRowId,
                BackupAgentOperation.DiscoverPostgresIdentity, 1,
                JsonSerializer.SerializeToElement(payload, JsonOptions), key, 10), ct);
            job = await completion.WaitAsync(jobId, token => ReadJobAsync(jobId, token), TimeSpan.FromMinutes(10), ct);
        }
        if (job.Status != NodeOperationStatus.Succeeded || job.ResultJson is null) return false;
        DiscoverPostgresIdentityResultV1 result;
        try { result = JsonSerializer.Deserialize<DiscoverPostgresIdentityResultV1>(job.ResultJson, JsonOptions)!; }
        catch (JsonException) { return false; }
        var now = time.GetUtcNow();
        var freshness = TimeSpan.FromMinutes(Math.Clamp(_options.IdentityFreshnessMinutes, 1, 15));
        return result is not null && FreshIdentityMatches(result, frozen, node, now, freshness);
    }

    internal static bool FreshIdentityMatches(DiscoverPostgresIdentityResultV1 result,
        PhysicalRestorePlanNodeV1 frozen, RestoreRunNode node, DateTimeOffset now, TimeSpan freshness) =>
        result.SchemaVersion == 1 && result.InstanceId == node.TargetInstanceId &&
        Fixed(result.DataDirectoryHash, frozen.TargetDataDirectoryHash) &&
        result.SystemIdentifier == frozen.TargetSystemIdentifier && result.TimelineId == frozen.TargetTimelineId &&
        result.PostgresMajor == frozen.PostgresMajor && result.ObservedAt <= now.AddMinutes(1) &&
        now - result.ObservedAt <= freshness && result.Tablespaces.OrderBy(x => x.Oid).Select(x => x.LocationHash)
            .SequenceEqual(frozen.TargetTablespaceLocationHashes, StringComparer.Ordinal);

    internal static bool IdentityJobMatches(BackupAgentJob job, Guid agentId, long instanceRowId,
        DiscoverPostgresIdentityPayloadV1 payload)
    {
        if (job.AgentId != agentId || job.AgentInstanceId != instanceRowId ||
            job.Operation != BackupAgentOperation.DiscoverPostgresIdentity || job.PayloadSchemaVersion != 1) return false;
        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            BackupAgentProtocolService.ValidatePayload(job.Operation, job.PayloadSchemaVersion, document.RootElement);
            var existing = document.RootElement.Deserialize<DiscoverPostgresIdentityPayloadV1>(JsonOptions);
            return existing is not null && existing.InstanceId == payload.InstanceId &&
                Fixed(existing.ExpectedDataDirectoryHash, payload.ExpectedDataDirectoryHash);
        }
        catch (Exception exception) when (exception is JsonException or BackupAgentProtocolException) { return false; }
    }

    private async Task ExecuteBarrierPhase(PhysicalPlanRuntime run, string phase, BackupAgentOperation operation,
        RestoreSigningKey signing, bool barrier, CancellationToken ct)
    {
        await SetPhaseAsync(run.Id, phase, ct);
        var max = Math.Clamp(_options.MaximumConcurrency, 1, 8);
        var hostSlots = Math.Clamp(_options.MaximumPerHost, 1, 8);
        var results = await RunNodePhaseBoundedAsync(run.Nodes, max, hostSlots, async node =>
        {
            IPhysicalBackupLeaseHandle? durableHost = null;
            for (var offset = 0; offset < hostSlots && durableHost is null; offset++)
            {
                var slot = (Math.Abs(node.CitusGroupId) + offset) % hostSlots;
                durableHost = await leases.TryAcquireAsync(
                    $"restore-host:{Hash(node.TargetHost)}:{slot}", run.Id,
                    $"{phase}-{node.CitusGroupId}", ct);
            }
            if (durableHost is null) throw new InvalidOperationException("Target host lease is unavailable.");
            await using (durableHost)
            {
                await using var lease = await leases.TryAcquireAsync(
                    $"restore-instance:{Hash(node.TargetAgentId + "\n" + node.TargetInstanceId)}", run.Id,
                    $"{phase}-{node.CitusGroupId}", ct);
                if (lease is null) throw new InvalidOperationException("Target instance lease is unavailable.");
                using var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(
                    ct, durableHost.LeaseLost, lease.LeaseLost);
                return await ExecuteNodePhaseAsync(run, node, phase, operation, signing, barrier, leaseCts.Token);
            }
        }, ct);
        if (results.Any(x => !x)) throw new InvalidOperationException("Physical restore phase barrier failed.");
    }

    internal static async Task<TResult[]> RunNodePhaseBoundedAsync<TResult>(IReadOnlyList<RestoreRunNode> nodes,
        int maximumConcurrency, int maximumPerHost, Func<RestoreRunNode, Task<TResult>> operation,
        CancellationToken ct)
    {
        RecoveryScaleGuards.RequireBoundedNodeCount(nodes.Count);
        maximumConcurrency = Math.Clamp(maximumConcurrency, 1, 50);
        maximumPerHost = Math.Clamp(maximumPerHost, 1, 16);
        using var global = new SemaphoreSlim(maximumConcurrency, maximumConcurrency);
        var hosts = nodes.Select(x => x.TargetHost).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x, _ => new SemaphoreSlim(maximumPerHost, maximumPerHost), StringComparer.OrdinalIgnoreCase);
        try
        {
            return await Task.WhenAll(nodes.Select(async node =>
            {
                await global.WaitAsync(ct);
                try
                {
                    var host = hosts[node.TargetHost];
                    await host.WaitAsync(ct);
                    try { return await operation(node); }
                    finally { host.Release(); }
                }
                finally { global.Release(); }
            }));
        }
        finally { foreach (var value in hosts.Values) value.Dispose(); }
    }

    private async Task<bool> ExecuteNodePhaseAsync(PhysicalPlanRuntime run, RestoreRunNode node, string phase,
        BackupAgentOperation operation, RestoreSigningKey signing, bool barrier, CancellationToken ct)
    {
        var planNode = run.PlanNodes.Single(x => x.CitusGroupId == node.CitusGroupId);
        var nodeId = DeterministicNodeId(run.Id, node.CitusGroupId);
        var unsigned = new PhysicalPayload(1, run.Id, nodeId, run.RecoveryPointId, node.CitusGroupId, run.PlanHash,
            node.TargetAgentId, node.TargetInstanceId, planNode.TargetServiceId, planNode.TargetDataDirectoryHash,
            planNode.TargetSystemIdentifier, planNode.TargetTimelineId, planNode.PostgresMajor,
            planNode.SourceSystemIdentifier, planNode.SourceTimelineId, planNode.PostgresMajor,
            planNode.RepositoryId, planNode.Stanza, planNode.BackupSetId, run.TargetName,
            planNode.TargetTablespaceMappingIds ?? [], null!);
        if (barrier) await EnsureBarrierCommittedAsync(run.Id, ct);
        var auth = Sign(operation.ToString(), unsigned, signing, barrier);
        var payload = unsigned with { Authorization = auth };
        var key = $"restore:{run.Id:N}:{nodeId:N}:{operation}";
        await using var lookupScope = scopes.CreateAsyncScope();
        var lookupDb = lookupScope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var expectedAgentInstanceId = await lookupDb.BackupAgentInstances
            .Where(x => x.AgentId == node.TargetAgentId && x.InstanceId == node.TargetInstanceId)
            .Select(x => x.Id).SingleAsync(ct);
        var existing = await FindJobAsync(node.TargetAgentId, key, ct);
        BackupAgentJob job;
        if (existing is not null)
        {
            if (!PayloadMatches(existing, payload, operation, expectedAgentInstanceId, signing, barrier))
                throw new InvalidOperationException("Durable restore job binding conflicts with the immutable plan.");
            if (!BackupAgentJobCompletionWaiter.IsTerminal(existing.Status) &&
                !PendingAuthorizationIsLive(existing, time.GetUtcNow()))
                throw new InvalidOperationException("Durable restore job authorization expired before a terminal result.");
            if (!BackupAgentJobCompletionWaiter.IsTerminal(existing.Status))
                job = await completion.WaitAsync(existing.Id, token => ReadJobAsync(existing.Id, token),
                    TimeSpan.FromMinutes(Math.Clamp(_options.JobTimeoutMinutes, 1, 720)), ct);
            else job = existing;
        }
        else
        {
            var jobId = await protocol.QueueAsync(new(node.TargetAgentId, expectedAgentInstanceId, operation, 1,
                JsonSerializer.SerializeToElement(payload, JsonOptions), key,
                Math.Clamp(_options.JobTimeoutMinutes, 1, 30)), ct);
            job = await completion.WaitAsync(jobId, token => ReadJobAsync(jobId, token),
                TimeSpan.FromMinutes(Math.Clamp(_options.JobTimeoutMinutes, 1, 30)), ct);
        }
        if (job.Status != NodeOperationStatus.Succeeded || job.ResultJson is null || !ValidateResult(job.ResultJson, operation, payload))
            return await FailNodeAsync(run.Id, node.CitusGroupId, phase);
        var result = JsonSerializer.Deserialize<PhysicalResult>(job.ResultJson, StrictJsonOptions)!;
        if (operation == BackupAgentOperation.ObserveRecoveryTarget && (result.TargetReached != true || result.Paused != true ||
            result.SystemIdentifier != planNode.SourceSystemIdentifier || result.PostgresMajor != planNode.PostgresMajor ||
            result.TimelineId != planNode.SourceTimelineId)) return await FailNodeAsync(run.Id, node.CitusGroupId, phase);
        await using var updateScope = scopes.CreateAsyncScope();
        var update = updateScope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await update.RestoreRunNodes.Where(x => x.RestoreRunId == run.Id && x.CitusGroupId == node.CitusGroupId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, NodeOperationStatus.Succeeded)
                .SetProperty(x => x.CurrentPhase, phase)
                .SetProperty(x => x.RecoveryTargetReached, x => operation == BackupAgentOperation.ObserveRecoveryTarget || x.RecoveryTargetReached)
                .SetProperty(x => x.Promoted, x => operation == BackupAgentOperation.Promote || x.Promoted)
                .SetProperty(x => x.SafeError, (string?)null), ct);
        return true;
    }

    private PhysicalAuth Sign(string operation, PhysicalPayload payload, RestoreSigningKey key, bool barrier)
    {
        var now = time.GetUtcNow();
        var expires = now.AddMinutes(barrier ? Math.Clamp(_options.BarrierTokenMinutes, 1, 5) :
            Math.Clamp(_options.ConfirmationTokenMinutes, 1, 15));
        var purpose = barrier ? "barrier" : "confirmation";
        var tokenId = $"{key.KeyId}.v{key.Version}.{Guid.NewGuid():N}";
        var digest = BindingDigest(operation, payload);
        var canonical = string.Join('|', 1, tokenId, purpose, operation, digest,
            now.ToUniversalTime().ToString("O"), expires.ToUniversalTime().ToString("O"));
        return new(1, tokenId, purpose, operation, digest, now, expires,
            Convert.ToBase64String(key.PrivateKey.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)));
    }

    internal static string BindingDigest(string operation, PhysicalPayload p) => Hash(string.Join('|', 1, operation,
        p.RestoreRunId.ToString("D"), p.NodeId.ToString("D"), p.RecoveryPointId.ToString("D"), p.GroupId,
        p.PlanHash, p.TargetAgentId.ToString("D"), p.InstanceId, p.ServiceId, p.DataDirectoryHash,
        p.PreRestoreSystemIdentifier, p.PreRestoreTimelineId, p.PreRestorePostgresMajor,
        p.RestoredSystemIdentifier, p.RestoredTimelineId, p.RestoredPostgresMajor, p.RepositoryId, p.Stanza,
        p.BackupSet, p.RecoveryTargetName, string.Join(',', p.TablespaceMappingIds.Order(StringComparer.Ordinal))));

    private static bool ValidateResult(string json, BackupAgentOperation operation, PhysicalPayload payload)
    {
        try
        {
            var result = JsonSerializer.Deserialize<PhysicalResult>(json, StrictJsonOptions);
            return result is not null && result.SchemaVersion == 1 && result.Operation == operation.ToString() &&
                result.InstanceId == payload.InstanceId && Fixed(result.DataDirectoryHash, payload.DataDirectoryHash) &&
                Fixed(result.PlanHash, payload.PlanHash) && result.RestoreRunId == payload.RestoreRunId &&
                result.NodeId == payload.NodeId && !result.RecoveryRequired &&
                Fixed(result.BindingDigest, BindingDigest(operation.ToString(), payload)) &&
                result.MutationCommitted == (operation != BackupAgentOperation.ObserveRecoveryTarget) &&
                result.RecoveryTargetName == payload.RecoveryTargetName &&
                result.PreRestoreSystemIdentifier == payload.PreRestoreSystemIdentifier &&
                result.PreRestoreTimelineId == payload.PreRestoreTimelineId &&
                result.PreRestorePostgresMajor == payload.PreRestorePostgresMajor &&
                result.RestoredSystemIdentifier == payload.RestoredSystemIdentifier &&
                result.RestoredTimelineId == payload.RestoredTimelineId &&
                result.RestoredPostgresMajor == payload.RestoredPostgresMajor;
        }
        catch (JsonException) { return false; }
    }

    internal static bool PayloadMatches(BackupAgentJob job, PhysicalPayload payload, BackupAgentOperation operation,
        long expectedAgentInstanceId, RestoreSigningKey signing, bool barrier)
    {
        if (job.Operation != operation || job.PayloadSchemaVersion != 1 || job.AgentId != payload.TargetAgentId ||
            job.AgentInstanceId != expectedAgentInstanceId) return false;
        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            BackupAgentProtocolService.ValidatePayload(job.Operation, job.PayloadSchemaVersion, document.RootElement);
            var existing = JsonSerializer.Deserialize<PhysicalPayload>(job.PayloadJson, StrictJsonOptions);
            if (existing is null || existing.SchemaVersion != payload.SchemaVersion ||
                existing.RestoreRunId != payload.RestoreRunId || existing.NodeId != payload.NodeId ||
                existing.RecoveryPointId != payload.RecoveryPointId || existing.GroupId != payload.GroupId ||
                !Fixed(existing.PlanHash, payload.PlanHash) || existing.TargetAgentId != payload.TargetAgentId ||
                existing.InstanceId != payload.InstanceId || existing.ServiceId != payload.ServiceId ||
                !Fixed(existing.DataDirectoryHash, payload.DataDirectoryHash) ||
                existing.PreRestoreSystemIdentifier != payload.PreRestoreSystemIdentifier ||
                existing.PreRestoreTimelineId != payload.PreRestoreTimelineId ||
                existing.PreRestorePostgresMajor != payload.PreRestorePostgresMajor ||
                existing.RestoredSystemIdentifier != payload.RestoredSystemIdentifier ||
                existing.RestoredTimelineId != payload.RestoredTimelineId ||
                existing.RestoredPostgresMajor != payload.RestoredPostgresMajor ||
                existing.RepositoryId != payload.RepositoryId || existing.Stanza != payload.Stanza ||
                existing.BackupSet != payload.BackupSet || existing.RecoveryTargetName != payload.RecoveryTargetName ||
                !existing.TablespaceMappingIds.SequenceEqual(payload.TablespaceMappingIds, StringComparer.Ordinal)) return false;
            var auth = existing.Authorization;
            var purpose = barrier ? "barrier" : "confirmation";
            var digest = BindingDigest(operation.ToString(), existing);
            if (auth.SchemaVersion != 1 || auth.Purpose != purpose || auth.Operation != operation.ToString() ||
                !Fixed(auth.BindingDigest, digest) || auth.ExpiresAt <= auth.IssuedAt ||
                string.IsNullOrWhiteSpace(auth.TokenId)) return false;
            var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation,
                auth.BindingDigest, auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
            return signing.PrivateKey.VerifyData(Encoding.UTF8.GetBytes(canonical),
                Convert.FromBase64String(auth.SignatureBase64), HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or CryptographicException or BackupAgentProtocolException)
        { return false; }
    }

    internal static bool PendingAuthorizationIsLive(BackupAgentJob job, DateTimeOffset now)
    {
        if (job.ExpiresAt <= now) return false;
        try
        {
            var payload = JsonSerializer.Deserialize<PhysicalPayload>(job.PayloadJson, StrictJsonOptions);
            return payload?.Authorization.ExpiresAt > now;
        }
        catch (JsonException) { return false; }
    }

    private async Task<PhysicalPlanRuntime> LoadAsync(Guid id, CancellationToken ct)
    {
        var run = await db.RestoreRuns.Include(x => x.Nodes).SingleAsync(x => x.Id == id, ct);
        var plan = string.IsNullOrWhiteSpace(run.RestorePlanJson) ? null : JsonSerializer.Deserialize<PhysicalRestorePlanV1>(run.RestorePlanJson, JsonOptions);
        return new(run.Id, run.RecoveryPointId ?? Guid.Empty, run.RestorePlanHash ?? string.Empty,
            plan?.RecoveryPointName ?? string.Empty, plan?.Nodes ?? [], run.Nodes, run.Status,
            run.TargetClusterId, run.DestructiveActionAcknowledged, run.ConfirmationChallengeUsedAt);
    }
    private async Task<BackupAgentJob?> FindJobAsync(Guid agentId, string key, CancellationToken ct)
    { await using var scope = scopes.CreateAsyncScope(); var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
      return await scoped.BackupAgentJobs.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == agentId && x.IdempotencyKey == key, ct); }
    private async Task<BackupAgentJob> ReadJobAsync(Guid id, CancellationToken ct)
    { await using var scope = scopes.CreateAsyncScope(); var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
      return await scoped.BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == id, ct); }
    private async Task SetRunningAsync(Guid id, CancellationToken ct) => await db.RestoreRuns.Where(x => x.Id == id && x.Status == RestoreRunStatus.Queued)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, RestoreRunStatus.Running).SetProperty(x => x.StartedAt, time.GetUtcNow()), ct);
    private async Task SetPhaseAsync(Guid id, string phase, CancellationToken ct) => await db.RestoreRuns.Where(x => x.Id == id && x.Status == RestoreRunStatus.Running)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentPhase, phase).SetProperty(x => x.HeartbeatAt, time.GetUtcNow()), ct);
    private async Task<bool> FailNodeAsync(Guid id, int group, string phase)
    { await using var scope = scopes.CreateAsyncScope(); var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>(); await scoped.RestoreRunNodes.Where(x => x.RestoreRunId == id && x.CitusGroupId == group)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, NodeOperationStatus.Failed).SetProperty(x => x.CurrentPhase, phase)
            .SetProperty(x => x.SafeError, "Agent physical restore phase failed safely.")); return false; }
    private async Task TerminalAsync(Guid id, RestoreRunStatus status, string error)
    { await using var scope = scopes.CreateAsyncScope(); var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>(); await scoped.RestoreRuns.Where(x => x.Id == id && x.Status != RestoreRunStatus.Succeeded)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.CurrentPhase, status.ToString())
            .SetProperty(x => x.SafeError, error).SetProperty(x => x.CompletedAt, time.GetUtcNow())); }
    internal async Task ApplyTerminalFailureAsync(Guid id, bool mutationObserved, bool cancelled)
    {
        var changed = mutationObserved || await HasMutationIntentAsync(id);
        await TerminalAsync(id, FailureStatus(changed, cancelled), changed
            ? cancelled
                ? "Physical restore lost cancellation or lease after mutation; manual recovery is required."
                : "Physical restore failed after mutation; targets remain isolated and manual recovery is required."
            : cancelled ? "Cancelled before mutation." : "Physical restore preflight failed safely before mutation.");
    }
    private async Task<bool> HasMutationIntentAsync(Guid id)
    { await using var scope = scopes.CreateAsyncScope(); var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
      var prefix = $"restore:{id:N}:"; return await scoped.BackupAgentJobs.AsNoTracking().AnyAsync(x =>
        x.IdempotencyKey.StartsWith(prefix) && x.Operation != BackupAgentOperation.ObserveRecoveryTarget); }
    private async Task EnsureBarrierCommittedAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await using var transaction = await scoped.Database.BeginTransactionAsync(ct);
        var run = await scoped.RestoreRuns.AsNoTracking().Include(x => x.Nodes).SingleAsync(x => x.Id == id, ct);
        if (run.Status != RestoreRunStatus.Running || !run.AllNodesReachedTarget ||
            run.Nodes.Any(x => !x.RecoveryTargetReached))
            throw new InvalidOperationException("Promotion barrier is no longer satisfied.");
        await transaction.CommitAsync(ct);
    }
    private async Task MonitorRunAsync(Guid id, CancellationTokenSource cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(cancellation.Token))
        {
            await using var scope = scopes.CreateAsyncScope();
            var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var status = await scoped.RestoreRuns.Where(x => x.Id == id).Select(x => x.Status).SingleOrDefaultAsync(cancellation.Token);
            if (status is RestoreRunStatus.Cancelling or RestoreRunStatus.RecoveryRequired) { cancellation.Cancel(); return; }
            await scoped.RestoreRuns.Where(x => x.Id == id && x.Status == RestoreRunStatus.Running)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.HeartbeatAt, time.GetUtcNow()), cancellation.Token);
        }
    }
    public async Task<PhysicalRestoreProgressV1?> GetAsync(Guid id, Guid targetClusterId, CancellationToken ct) => await db.RestoreRuns.AsNoTracking()
        .Where(x => x.Id == id && x.TargetClusterId == targetClusterId && x.Engine == Domain.BackupEngine.PhysicalPitr).Select(x => new PhysicalRestoreProgressV1(x.Id,
            x.Status.ToString(), x.CurrentPhase ?? string.Empty, x.AllNodesReachedTarget,
            x.Nodes.OrderBy(n => n.CitusGroupId).Select(n => new PhysicalRestoreNodeProgressV1(n.CitusGroupId,
                n.Status.ToString(), n.CurrentPhase ?? string.Empty, n.RecoveryTargetReached, n.Promoted, n.SafeError)).ToArray(), x.SafeError))
        .SingleOrDefaultAsync(ct);

    internal static Guid DeterministicNodeId(Guid runId, int group)
    { var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{runId:N}:{group}")); return new Guid(hash.AsSpan(0, 16)); }
    internal static int PhaseOrdinal(string? phase) => phase switch { "StopInstance" => 1, "PrepareDataDirectory" => 2,
        "RestoreBackupSet" => 3, "ConfigureRecovery" => 4, "StartIsolated" => 5, "ObserveRecoveryTarget" => 6,
        "Resume" => 7, "Promote" => 8, _ => 0 };
    internal static IReadOnlyList<int> PromotionOrder(IEnumerable<RestoreRunNode> nodes)
    {
        var groups = nodes.Select(x => x.CitusGroupId).ToArray();
        if (groups.Count(x => x == 0) != 1 || groups.Distinct().Count() != groups.Length)
            throw new InvalidOperationException("Exactly one coordinator and unique mandatory groups are required.");
        return [.. groups.Where(x => x != 0).Order(), 0];
    }
    internal static RestoreRunStatus FailureStatus(bool mutationStarted, bool cancelled) => mutationStarted
        ? RestoreRunStatus.RecoveryRequired
        : cancelled ? RestoreRunStatus.Cancelled : RestoreRunStatus.Failed;
    internal static string RecoveryTarget(PhysicalRestorePlanV1 plan) => plan.RecoveryPointName;
    internal static bool ValidRecoveryTargetName(string? value) => value is { Length: > 0 and <= 63 } &&
        Encoding.UTF8.GetByteCount(value) <= 63 && value.All(x => x is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private sealed record PhysicalPlanRuntime(Guid Id, Guid RecoveryPointId, string PlanHash, string TargetName,
        IReadOnlyList<PhysicalRestorePlanNodeV1> PlanNodes, IReadOnlyList<RestoreRunNode> Nodes,
        RestoreRunStatus Status, Guid? TargetClusterId, bool DestructiveActionAcknowledged,
        DateTimeOffset? ConfirmationChallengeUsedAt);
    internal sealed record PhysicalAuth(int SchemaVersion, string TokenId, string Purpose, string Operation,
        string BindingDigest, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string SignatureBase64);
    internal sealed record PhysicalPayload(int SchemaVersion, Guid RestoreRunId, Guid NodeId, Guid RecoveryPointId,
        int GroupId, string PlanHash, Guid TargetAgentId, string InstanceId, string ServiceId, string DataDirectoryHash,
        string PreRestoreSystemIdentifier, int PreRestoreTimelineId, int PreRestorePostgresMajor,
        string RestoredSystemIdentifier, int RestoredTimelineId, int RestoredPostgresMajor,
        string RepositoryId, string Stanza, string BackupSet, string RecoveryTargetName,
        IReadOnlyList<string> TablespaceMappingIds, PhysicalAuth Authorization);
    private sealed record PhysicalResult(int SchemaVersion, string Operation, string InstanceId, string DataDirectoryHash,
        string PlanHash, Guid RestoreRunId, Guid NodeId, bool MutationCommitted, bool RecoveryRequired,
        string BindingDigest, string RecoveryTargetName, string PreRestoreSystemIdentifier, int PreRestoreTimelineId,
        int PreRestorePostgresMajor,
        string RestoredSystemIdentifier, int RestoredTimelineId, int RestoredPostgresMajor, string EvidenceCode,
        DateTimeOffset ObservedAt, bool? TargetReached, bool? Paused, string? SystemIdentifier, int? TimelineId, int? PostgresMajor);
}
