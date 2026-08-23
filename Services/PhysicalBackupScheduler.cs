using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed class PhysicalBackupSchedulerOptions
{
    public const string SectionName = "Backup:PhysicalScheduler";
    public int JobTimeoutMinutes { get; set; } = 360;
    public int LeaseSeconds { get; set; } = 90;
}

public sealed record PhysicalBackupAgentBinding(
    int GroupId, int NodeId, string SourceRole, string Host, int Port,
    Guid AgentId, long AgentInstanceRowId, string InstanceId, string HostIdentityHash,
    string SystemIdentifier, int TimelineId, int PostgresMajor, long? ReplicationLagBytes,
    string RepositoryId, string Stanza);

public sealed record PhysicalBackupExecutionPlanV1(
    int SchemaVersion, Guid RunId, int RunAttempt, Guid ClusterId, string TopologyFingerprint,
    PhysicalBackupType BackupType, BackupSourcePreference SourcePreference,
    long MaxStandbyLagBytes, int MaxStandbyIdentityAgeSeconds,
    int MaxConcurrentNodes, int MaxConcurrentPerHost,
    PhysicalRepositoryProfileSnapshot Repository,
    IReadOnlyList<PhysicalBackupAgentBinding> Bindings,
    DateTimeOffset CapturedAt);

public interface IPhysicalBackupLeaseService
{
    Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId, string ownerInstanceId,
        CancellationToken cancellationToken);
}

public interface IPhysicalBackupLeaseHandle : IAsyncDisposable
{
    CancellationToken LeaseLost { get; }
}

public sealed class PhysicalBackupLeaseService(
    IServiceScopeFactory scopes,
    Microsoft.Extensions.Options.IOptions<PhysicalBackupSchedulerOptions> options,
    TimeProvider timeProvider) : IPhysicalBackupLeaseService
{
    private readonly TimeSpan _ttl = TimeSpan.FromSeconds(Math.Clamp(options.Value.LeaseSeconds, 30, 300));

    public async Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId,
        string ownerInstanceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resourceKey) || resourceKey.Length > 512 || runId == Guid.Empty ||
            string.IsNullOrWhiteSpace(ownerInstanceId) || ownerInstanceId.Length > 128)
            throw new ArgumentException("Physical backup lease binding is invalid.");
        var now = timeProvider.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken);
        var row = await db.PhysicalBackupLeases.SingleOrDefaultAsync(x => x.ResourceKey == resourceKey,
            cancellationToken);
        // Not re-entrant, even for the same run/manager: two node tasks must not share one host slot.
        if (row is not null && row.ExpiresAt > now)
            return null;
        if (row is null)
        {
            row = new PhysicalBackupLease { ResourceKey = resourceKey };
            db.PhysicalBackupLeases.Add(row);
        }
        row.OwnerRunId = runId;
        row.OwnerInstanceId = ownerInstanceId;
        row.AcquiredAt = now;
        row.ExpiresAt = now.Add(_ttl);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }
        return new DurableLeaseHandle(scopes, timeProvider, resourceKey, runId, ownerInstanceId, _ttl);
    }

    private sealed class DurableLeaseHandle : IPhysicalBackupLeaseHandle
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly TimeProvider _time;
        private readonly string _key;
        private readonly Guid _runId;
        private readonly string _owner;
        private readonly TimeSpan _ttl;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _lost = new();
        private readonly Task _renewal;
        public CancellationToken LeaseLost => _lost.Token;

        public DurableLeaseHandle(IServiceScopeFactory scopes, TimeProvider time, string key,
            Guid runId, string owner, TimeSpan ttl)
        {
            _scopes = scopes; _time = time; _key = key; _runId = runId; _owner = owner; _ttl = ttl;
            _renewal = RenewLoopAsync();
        }

        private async Task RenewLoopAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromTicks(_ttl.Ticks / 3), _time);
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    await using var scope = _scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                    var updated = await db.PhysicalBackupLeases
                        .Where(x => x.ResourceKey == _key && x.OwnerRunId == _runId && x.OwnerInstanceId == _owner)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, _time.GetUtcNow().Add(_ttl)), _stop.Token);
                    if (updated != 1) { _lost.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch { _lost.Cancel(); }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _renewal; } catch { /* expiry is the fail-safe */ }
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            await db.PhysicalBackupLeases
                .Where(x => x.ResourceKey == _key && x.OwnerRunId == _runId && x.OwnerInstanceId == _owner)
                .ExecuteDeleteAsync(CancellationToken.None);
            _stop.Dispose();
            _lost.Dispose();
        }
    }
}

public sealed class PhysicalPitrBackupEngine(
    ControlDbContext db,
    ICitusPhysicalTopologyCollector topologyCollector,
    IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter completionWaiter,
    IPhysicalBackupLeaseService leases,
    IBackupCancellationWatcher cancellationWatcher,
    IServiceScopeFactory scopes,
    Microsoft.Extensions.Options.IOptions<PhysicalBackupSchedulerOptions> configured,
    TimeProvider timeProvider,
    ILogger<PhysicalPitrBackupEngine> logger,
    IRecoveryFeatureGate featureGate) : IBackupEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly PhysicalBackupSchedulerOptions _options = configured.Value;
    public Domain.BackupEngine Kind => Domain.BackupEngine.PhysicalPitr;

    public async Task ExecuteAsync(BackupExecutionContext context, CancellationToken cancellationToken)
    {
        var run = await db.BackupRuns.Include(x => x.Cluster).Include(x => x.Nodes)
            .SingleAsync(x => x.Id == context.RunId, cancellationToken);
        if (run.Engine != Kind || context.Engine != Kind) throw new UnsupportedBackupEngineException(run.Engine);
        if (run.Status is not (BackupRunStatus.Queued or BackupRunStatus.RetryScheduled)) return;
        await featureGate.EnsureNewWorkAllowedAsync(Kind, run.ClusterId, cancellationToken);
        await featureGate.EnsureAgentsNewWorkAllowedAsync(cancellationToken);
        var snapshot = JsonSerializer.Deserialize<BackupPolicySnapshot>(run.PolicySnapshotJson, JsonOptions)
            ?? throw new InvalidDataException("Physical backup policy snapshot is invalid.");
        if (snapshot.Engine != Kind || snapshot.PhysicalRepository is null ||
            snapshot.PhysicalRepository.Provider != "PgBackRest")
            throw new InvalidDataException("Physical backup policy snapshot is incomplete.");

        var owner = $"manager-{Guid.NewGuid():N}";
        await using var clusterLease = await leases.TryAcquireAsync($"cluster:{run.ClusterId:N}", run.Id, owner,
            cancellationToken) ?? throw new InvalidOperationException("Another manager owns the cluster physical-backup lease.");
        using var leaseBound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, clusterLease.LeaseLost);
        var operationToken = leaseBound.Token;
        run.Status = BackupRunStatus.Running;
        run.OperationKind = BackupOperationKind.PhysicalBaseBackupRefresh;
        run.ConsistencyClass = BackupConsistencyClass.BestEffortLogical;
        run.Restorability = BackupRestorability.Incomplete;
        run.RecoverySetComplete = false;
        run.StartedAt ??= timeProvider.GetUtcNow();
        run.CurrentPhase = "DiscoverPhysicalTopology";
        run.SafeError = null;
        await db.SaveChangesAsync(operationToken);
        var cancellationMonitor = cancellationWatcher.WatchAsync(run.Id, () => 0, leaseBound);

        try
        {
            var topology = await topologyCollector.CollectAsync(run.Cluster!, operationToken);
            var plan = await BuildPlanAsync(run, snapshot, topology, operationToken);
            run.EnginePlanJson = JsonSerializer.Serialize(plan, JsonOptions);
            run.MandatoryNodeGroupCount = plan.Bindings.Count;
            run.CurrentPhase = "BackupNodes";
            await UpsertRunNodesAsync(run, plan, operationToken);
            var preservedGroups = run.Nodes.Where(x => x.Status == NodeOperationStatus.Succeeded)
                .Select(x => x.CitusGroupId).ToHashSet();
            run.CompletedMandatoryNodeGroupCount = preservedGroups.Count;
            await db.SaveChangesAsync(operationToken); // immutable decision/bindings precede dispatch

            var pendingBindings = plan.Bindings.Where(x => !preservedGroups.Contains(x.GroupId)).ToArray();
            var outcomes = await RunBoundedAsync(pendingBindings, plan.MaxConcurrentNodes,
                plan.MaxConcurrentPerHost, binding => ExecuteNodeLeasedAsync(
                    run.Id, plan, binding, owner, operationToken), operationToken);

            var rediscovered = await topologyCollector.CollectAsync(run.Cluster!, operationToken);
            var drifted = HasTopologyDrift(plan.TopologyFingerprint, rediscovered.Fingerprint);
            var succeeded = preservedGroups.Count + outcomes.Count(x => x);
            run.CompletedMandatoryNodeGroupCount = succeeded;
            run.ProcessedBytes = await db.BackupRunNodes.Where(x => x.BackupRunId == run.Id).SumAsync(x => x.ProcessedBytes,
                operationToken);
            ApplyTerminalOutcome(run, succeeded, plan.Bindings.Count, drifted, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(operationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Status = BackupRunStatus.Cancelled;
            run.CurrentPhase = "Cancelled";
            run.SafeError = "Cancelled.";
            run.CompletedAt = timeProvider.GetUtcNow();
            run.Restorability = BackupRestorability.Incomplete;
            run.RecoverySetComplete = false;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Physical backup run {RunId} failed safely", run.Id);
            run.Status = BackupRunStatus.Failed;
            run.CurrentPhase = "Failed";
            run.SafeError = BackupExecutionSafety.Safe(exception);
            run.CompletedAt = timeProvider.GetUtcNow();
            run.Restorability = BackupRestorability.Incomplete;
            run.RecoverySetComplete = false;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        finally
        {
            leaseBound.Cancel();
            try { await cancellationMonitor; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task<PhysicalBackupExecutionPlanV1> BuildPlanAsync(BackupRun run, BackupPolicySnapshot policy,
        CitusPhysicalTopologySnapshot topology, CancellationToken ct)
    {
        var bindings = new List<PhysicalBackupAgentBinding>(topology.Groups.Count);
        foreach (var group in topology.Groups.OrderBy(x => x.CitusGroupId))
        {
            var source = SelectSource(group, policy.SourcePreference, policy.MaxStandbyLagBytes,
                TimeSpan.FromSeconds(Math.Clamp(policy.MaxStandbyIdentityAgeSeconds, 30, 3600)), timeProvider.GetUtcNow());
            var host = source.Host.Trim().ToLowerInvariant();
            var candidates = await db.BackupAgentInstances.AsNoTracking().Include(x => x.Agent)
                .Where(x => x.Port == source.Port && !x.Agent!.IsRevoked && x.Agent.HostId.ToLower() == host)
                .OrderBy(x => x.AgentId).ThenBy(x => x.InstanceId).ToArrayAsync(ct);
            var eligible = candidates.Where(x =>
                BackupAgentProtocolRules.CanExecute(x.CapabilitiesJson, BackupAgentOperation.PgBackRestBackup) &&
                BackupAgentProtocolRules.CanExecute(x.Agent!.CapabilitiesJson, BackupAgentOperation.PgBackRestBackup) &&
                x.InstanceId == source.InstanceId && x.SystemIdentifier == source.SystemIdentifier &&
                x.TimelineId == source.TimelineId && x.PostgresMajor == source.PostgresMajor).ToArray();
            if (eligible.Length != 1)
                throw new InvalidOperationException($"Citus group {group.CitusGroupId} requires exactly one eligible bound backup agent instance.");
            var instance = eligible[0];
            var role = group.CitusGroupId == 0 ? "coordinator" : "worker";
            bindings.Add(new(group.CitusGroupId, source.CitusNodeId,
                source.CandidateKind == PhysicalNodeCandidateKind.StandbyCandidate ? "standby" : "primary",
                host, source.Port, instance.AgentId, instance.Id, instance.InstanceId,
                instance.Agent!.HostIdentityHash, source.SystemIdentifier, source.TimelineId, source.PostgresMajor,
                source.ReplicationLagBytes, policy.PhysicalRepository!.RepositoryId,
                policy.PhysicalRepository.ResolveStanza(run.ClusterId, role, group.CitusGroupId)));
        }
        return new(1, run.Id, run.Attempt, run.ClusterId, topology.Fingerprint, policy.ScheduledPhysicalBackupType,
            policy.SourcePreference, policy.MaxStandbyLagBytes, policy.MaxStandbyIdentityAgeSeconds,
            Math.Clamp(policy.MaxConcurrentNodeBackups, 1, 50),
            Math.Clamp(policy.MaxConcurrentNodeBackupsPerHost, 1, 16), policy.PhysicalRepository!,
            bindings, timeProvider.GetUtcNow());
    }

    internal static PhysicalTopologyNode SelectSource(PhysicalTopologyGroup group,
        BackupSourcePreference preference, long maxLagBytes, TimeSpan maxIdentityAge, DateTimeOffset now)
    {
        var eligibleStandbys = group.StandbyCandidates
            .Where(x => x.ReplicationLagBytes is >= 0 && x.ReplicationLagBytes <= maxLagBytes &&
                x.ObservedAt >= now.Subtract(maxIdentityAge) && x.ObservedAt <= now.AddMinutes(1))
            .OrderBy(x => x.ReplicationLagBytes).ThenBy(x => x.CitusNodeId).ToArray();
        return preference switch
        {
            BackupSourcePreference.PrimaryOnly => group.ActivePrimary,
            BackupSourcePreference.PreferStandby when eligibleStandbys.Length > 0 => eligibleStandbys[0],
            BackupSourcePreference.PreferStandby => group.ActivePrimary,
            BackupSourcePreference.StandbyOnly when eligibleStandbys.Length > 0 => eligibleStandbys[0],
            BackupSourcePreference.StandbyOnly => throw new InvalidOperationException(
                $"Citus group {group.CitusGroupId} has no fresh standby within the configured lag threshold."),
            _ => throw new InvalidDataException("Physical backup source preference is invalid.")
        };
    }

    private async Task UpsertRunNodesAsync(BackupRun run, PhysicalBackupExecutionPlanV1 plan, CancellationToken ct)
    {
        foreach (var binding in plan.Bindings)
        {
            var row = run.Nodes.SingleOrDefault(x => x.CitusGroupId == binding.GroupId);
            if (row is null)
            {
                row = new BackupRunNode { BackupRunId = run.Id, CitusGroupId = binding.GroupId };
                run.Nodes.Add(row);
            }
            var preserve = row.Status == NodeOperationStatus.Succeeded &&
                row.CitusNodeId == binding.NodeId && row.AgentId == binding.AgentId &&
                row.InstanceId == binding.InstanceId && row.HostIdentityHash == binding.HostIdentityHash &&
                row.SystemIdentifier == binding.SystemIdentifier && row.TimelineId == binding.TimelineId &&
                row.PostgresMajor == binding.PostgresMajor && row.ProviderStanza == binding.Stanza &&
                !string.IsNullOrWhiteSpace(row.ProviderBackupSetId);
            row.CitusNodeId = binding.NodeId; row.LogicalRole = binding.GroupId == 0 ? "coordinator" : "worker";
            row.SourceRole = binding.SourceRole; row.AgentId = binding.AgentId; row.InstanceId = binding.InstanceId;
            row.HostIdentityHash = binding.HostIdentityHash; row.SystemIdentifier = binding.SystemIdentifier;
            row.TimelineId = binding.TimelineId; row.PostgresMajor = binding.PostgresMajor;
            if (!preserve)
            {
                row.Status = NodeOperationStatus.Pending; row.CurrentPhase = "Queued";
                row.ProviderBackupSetId = null; row.SafeError = null; row.CompletedAt = null;
            }
            row.ProviderStanza = binding.Stanza;
        }
        await Task.CompletedTask;
    }

    private async Task<bool> ExecuteNodeLeasedAsync(Guid runId, PhysicalBackupExecutionPlanV1 plan,
        PhysicalBackupAgentBinding binding, string owner, CancellationToken ct)
    {
        try
        {
            IPhysicalBackupLeaseHandle? hostLease = null;
            for (var slot = 0; slot < plan.MaxConcurrentPerHost && hostLease is null; slot++)
                hostLease = await leases.TryAcquireAsync($"host:{Hash(binding.Host)}:{slot}", runId, owner, ct);
            if (hostLease is null) return await FailNodeAsync(runId, binding.GroupId,
                "No durable per-host backup slot is available.", ct);
            await using (hostLease)
            await using (var stanzaLease = await leases.TryAcquireAsync(
                $"stanza:{Hash(binding.RepositoryId + "\n" + binding.Stanza)}", runId, owner, ct))
            {
                if (stanzaLease is null) return await FailNodeAsync(runId, binding.GroupId,
                    "Another run owns the repository/stanza lease.", ct);
                using var leaseBound = CancellationTokenSource.CreateLinkedTokenSource(
                    ct, hostLease.LeaseLost, stanzaLease.LeaseLost);
                return await ExecuteNodeAsync(runId, plan, binding, leaseBound.Token);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return await FailNodeAsync(runId, binding.GroupId,
            "Physical backup node orchestration failed safely.", CancellationToken.None); }
    }

    private async Task<bool> ExecuteNodeAsync(Guid runId, PhysicalBackupExecutionPlanV1 plan,
        PhysicalBackupAgentBinding binding, CancellationToken ct)
    {
        var backupType = BackupTypeName(plan.BackupType);
        var adoption = await TryAdoptPriorJobAsync(runId, plan, binding, backupType, ct);
        if (adoption is PhysicalJobAdoption.Adopted) return true;
        if (adoption is PhysicalJobAdoption.Waiting) return await FailNodeAsync(runId, binding.GroupId,
            "A prior durable physical backup job is still nonterminal; no duplicate was queued.", ct);
        var retryCount = Math.Clamp((await ReadSnapshotAsync(runId, ct)).RetryCount, 0, 20);
        for (var attempt = 1; attempt <= retryCount + 1; attempt++)
        {
            await UpdateNodeAsync(runId, binding.GroupId, NodeOperationStatus.Running,
                $"BackupAttempt{attempt}", null, ct);
            var payload = JsonSerializer.SerializeToElement(new Contracts.PgBackRestJobPayloadV1(
                binding.InstanceId, binding.RepositoryId, binding.Stanza,
                plan.Repository.MinimumProviderVersion, plan.Repository.RequiredEncryption, backupType,
                ExpectedSystemIdentifier: binding.SystemIdentifier,
                ExpectedTimelineId: binding.TimelineId,
                ExpectedPostgresMajor: binding.PostgresMajor), JsonOptions);
            var jobId = await protocol.QueueAsync(new(binding.AgentId, binding.AgentInstanceRowId,
                BackupAgentOperation.PgBackRestBackup, 1, payload,
                JobIdempotencyKey(runId, plan.RunAttempt, binding.GroupId, attempt),
                Math.Clamp(_options.JobTimeoutMinutes, 1, 720)), ct);
            var job = await completionWaiter.WaitAsync(jobId, token => ReadJobAsync(jobId, token),
                TimeSpan.FromMinutes(Math.Clamp(_options.JobTimeoutMinutes, 1, 720)), ct);
            if (job.Status == NodeOperationStatus.Succeeded && job.ResultJson is not null)
            {
                Contracts.PgBackRestJobResultV1 result;
                try { result = JsonSerializer.Deserialize<Contracts.PgBackRestJobResultV1>(job.ResultJson, JsonOptions)!; }
                catch (JsonException) { return await FailNodeAsync(runId, binding.GroupId, "Agent backup result is invalid.", ct); }
                var created = result.Inventory.SingleOrDefault(x => x.Label == result.CreatedBackupLabel);
                if (created is null) return await FailNodeAsync(runId, binding.GroupId, "Agent backup evidence is incomplete.", ct);
                await PersistSuccessAsync(runId, binding, plan, result, created, ct);
                return true;
            }
            if (attempt > retryCount) break;
        }
        return await FailNodeAsync(runId, binding.GroupId, "Agent physical backup did not complete after bounded retries.", ct);
    }

    private async Task<PhysicalJobAdoption> TryAdoptPriorJobAsync(Guid runId,
        PhysicalBackupExecutionPlanV1 plan, PhysicalBackupAgentBinding binding, string backupType,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var scopedDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var prefix = $"physical:{runId:N}:run:";
        var candidates = await scopedDb.BackupAgentJobs.AsNoTracking()
            .Where(x => x.AgentId == binding.AgentId && x.AgentInstanceId == binding.AgentInstanceRowId &&
                x.Operation == BackupAgentOperation.PgBackRestBackup && x.IdempotencyKey.StartsWith(prefix))
            .OrderByDescending(x => x.IssuedAt).Take(500).ToArrayAsync(ct);
        foreach (var candidate in candidates)
        {
            var decision = EvaluateDurableJob(candidate, runId, binding, plan.Repository, backupType,
                timeProvider.GetUtcNow());
            if (decision == PhysicalDurableJobDecision.Advance) continue;
            var durable = candidate;
            if (decision == PhysicalDurableJobDecision.Wait)
            {
                var remaining = durable.ExpiresAt - timeProvider.GetUtcNow();
                var configured = TimeSpan.FromMinutes(Math.Clamp(_options.JobTimeoutMinutes, 1, 720));
                var timeout = remaining < configured ? remaining : configured;
                if (timeout > TimeSpan.Zero)
                    durable = await completionWaiter.WaitAsync(durable.Id,
                        token => ReadJobAsync(durable.Id, token), timeout, ct);
                decision = EvaluateDurableJob(durable, runId, binding, plan.Repository, backupType,
                    timeProvider.GetUtcNow());
            }
            if (decision == PhysicalDurableJobDecision.Wait) return PhysicalJobAdoption.Waiting;
            if (decision == PhysicalDurableJobDecision.Advance) continue;
            Contracts.PgBackRestJobResultV1 result;
            try { result = JsonSerializer.Deserialize<Contracts.PgBackRestJobResultV1>(durable.ResultJson!, JsonOptions)!; }
            catch (JsonException) { continue; }
            if (result?.Inventory is null || string.IsNullOrWhiteSpace(result.CreatedBackupLabel)) continue;
            var created = result.Inventory.SingleOrDefault(x => x.Label == result.CreatedBackupLabel);
            if (created is null) continue;
            await PersistSuccessAsync(runId, binding, plan, result, created, ct);
            return PhysicalJobAdoption.Adopted;
        }
        return PhysicalJobAdoption.None;
    }

    internal static bool JobKeyMatches(string key, Guid runId, int groupId)
    {
        var parts = key.Split(':', StringSplitOptions.None);
        return parts.Length == 8 && parts[0] == "physical" && parts[1] == runId.ToString("N") &&
            parts[2] == "run" && int.TryParse(parts[3], out var runAttempt) && runAttempt > 0 &&
            parts[4] == "group" && int.TryParse(parts[5], out var group) && group == groupId &&
            parts[6] == "attempt" && int.TryParse(parts[7], out var nodeAttempt) && nodeAttempt > 0;
    }

    internal static bool JobPayloadMatches(BackupAgentJob job, PhysicalBackupAgentBinding binding,
        PhysicalRepositoryProfileSnapshot repository, string backupType)
    {
        if (job.PayloadSchemaVersion != 1 || job.AgentId != binding.AgentId ||
            job.AgentInstanceId != binding.AgentInstanceRowId) return false;
        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            BackupAgentProtocolService.ValidatePayload(job.Operation, job.PayloadSchemaVersion, document.RootElement);
            var payload = document.RootElement.Deserialize<Contracts.PgBackRestJobPayloadV1>(JsonOptions);
            return payload is not null && payload.InstanceId == binding.InstanceId &&
                payload.RepositoryId == binding.RepositoryId && payload.Stanza == binding.Stanza &&
                payload.MinimumProviderVersion == repository.MinimumProviderVersion &&
                payload.RequiredEncryption == repository.RequiredEncryption && payload.BackupType == backupType &&
                payload.ExpectedSystemIdentifier == binding.SystemIdentifier &&
                payload.ExpectedTimelineId == binding.TimelineId &&
                payload.ExpectedPostgresMajor == binding.PostgresMajor;
        }
        catch (JsonException) { return false; }
        catch (BackupAgentProtocolException) { return false; }
    }

    internal static PhysicalDurableJobDecision EvaluateDurableJob(BackupAgentJob job, Guid runId,
        PhysicalBackupAgentBinding binding, PhysicalRepositoryProfileSnapshot repository,
        string backupType, DateTimeOffset now)
    {
        if (!JobKeyMatches(job.IdempotencyKey, runId, binding.GroupId))
            return PhysicalDurableJobDecision.Advance;
        if (!JobPayloadMatches(job, binding, repository, backupType))
            return !BackupAgentJobCompletionWaiter.IsTerminal(job.Status) && job.ExpiresAt > now
                ? PhysicalDurableJobDecision.Wait : PhysicalDurableJobDecision.Advance;
        if (!BackupAgentJobCompletionWaiter.IsTerminal(job.Status))
            return job.ExpiresAt > now ? PhysicalDurableJobDecision.Wait : PhysicalDurableJobDecision.Advance;
        return job.Status == NodeOperationStatus.Succeeded && job.ResultJson is not null
            ? PhysicalDurableJobDecision.AdoptSucceeded : PhysicalDurableJobDecision.Advance;
    }

    private async Task<BackupPolicySnapshot> ReadSnapshotAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var scopedDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var json = await scopedDb.BackupRuns.Where(x => x.Id == runId).Select(x => x.PolicySnapshotJson).SingleAsync(ct);
        return JsonSerializer.Deserialize<BackupPolicySnapshot>(json, JsonOptions)!;
    }

    private async Task<BackupAgentJob> ReadJobAsync(Guid jobId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ControlDbContext>().BackupAgentJobs.AsNoTracking()
            .SingleAsync(x => x.Id == jobId, ct);
    }

    private async Task PersistSuccessAsync(Guid runId, PhysicalBackupAgentBinding binding,
        PhysicalBackupExecutionPlanV1 plan, Contracts.PgBackRestJobResultV1 result,
        Contracts.PgBackRestInventoryItemResultV1 created, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var scopedDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var node = await scopedDb.BackupRunNodes.SingleAsync(x => x.BackupRunId == runId && x.CitusGroupId == binding.GroupId, ct);
        var instance = await scopedDb.BackupAgentInstances.AsNoTracking().Include(x => x.Agent)
            .SingleAsync(x => x.Id == binding.AgentInstanceRowId, ct);
        if (instance.Agent!.IsRevoked || !IdentityMatchesBinding(instance, binding))
            throw new InvalidOperationException("Backup agent PostgreSQL identity drifted during the physical backup.");
        node.Status = NodeOperationStatus.Succeeded; node.CurrentPhase = "BaseBackupComplete";
        node.ProviderBackupSetId = created.Label; node.BackupStartLsn = created.LsnStart;
        node.BackupStopLsn = created.LsnStop; node.ProcessedBytes = 0; node.CompletedAt = timeProvider.GetUtcNow();
        node.DiagnosticJson = JsonSerializer.Serialize(new { schemaVersion = 1, result.ProviderVersion, result.EncryptionEnabled }, JsonOptions);
        var existing = await scopedDb.NodeBackupSets.SingleOrDefaultAsync(x =>
            x.Provider == "PgBackRest" && x.ProviderRepositoryId == binding.RepositoryId &&
            x.ProviderStanza == binding.Stanza && x.ProviderBackupSetId == created.Label, ct);
        var startedAt = DateTimeOffset.FromUnixTimeSeconds(created.StartedAtUnixSeconds);
        var completedAt = DateTimeOffset.FromUnixTimeSeconds(created.StoppedAtUnixSeconds);
        var startLsn = created.LsnStart ?? string.Empty;
        var stopLsn = created.LsnStop ?? string.Empty;
        if (existing is not null && !ExistingSetMatches(existing, plan.ClusterId, binding,
                plan.BackupType, startLsn, stopLsn, startedAt, completedAt))
            throw new InvalidOperationException("Existing physical backup-set identity or evidence conflicts with the durable agent result.");
        if (existing is null)
        {
            scopedDb.NodeBackupSets.Add(new NodeBackupSet
            {
                ClusterId = plan.ClusterId, CitusGroupId = binding.GroupId, Provider = "PgBackRest",
                ProviderRepositoryId = binding.RepositoryId, ProviderStanza = binding.Stanza,
                ProviderBackupSetId = created.Label, Type = plan.BackupType,
                SystemIdentifier = binding.SystemIdentifier, TimelineId = binding.TimelineId,
                PostgresMajor = binding.PostgresMajor, BackupStartLsn = startLsn,
                BackupStopLsn = stopLsn, StartedAt = startedAt, CompletedAt = completedAt,
                ProviderMetadataJson = JsonSerializer.Serialize(result, JsonOptions), IsCurrentlyAvailable = true,
                LastReconciledAt = result.ObservedAt
            });
        }
        else if (existing.Origin == NodeBackupSetOrigin.ExternalInventory)
        {
            // A reconciliation may observe a provider set in the crash window after the agent
            // finished but before this durable result was adopted. Only the fully bound backup
            // job above may promote that inventory-only row to manager-created evidence.
            existing.Origin = NodeBackupSetOrigin.ManagerCreated;
            existing.IsCurrentlyAvailable = true;
        }
        await scopedDb.SaveChangesAsync(ct);
        await scopedDb.BackupRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.CompletedMandatoryNodeGroupCount, x => x.CompletedMandatoryNodeGroupCount + 1)
            .SetProperty(x => x.HeartbeatAt, timeProvider.GetUtcNow()), ct);
    }

    private async Task UpdateNodeAsync(Guid runId, int groupId, NodeOperationStatus status,
        string phase, string? error, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var scopedDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await scopedDb.BackupRunNodes.Where(x => x.BackupRunId == runId && x.CitusGroupId == groupId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.CurrentPhase, phase)
                .SetProperty(x => x.SafeError, error).SetProperty(x => x.HeartbeatAt, timeProvider.GetUtcNow()), ct);
    }

    private async Task<bool> FailNodeAsync(Guid runId, int groupId, string error, CancellationToken ct)
    {
        await UpdateNodeAsync(runId, groupId, NodeOperationStatus.Failed, "Failed", error, ct);
        return false;
    }

    internal static (long ProcessedBytes, long? TotalBytes, int Completed, int Total) AggregateProgress(
        IEnumerable<BackupRunNode> nodes)
    {
        var rows = nodes.ToArray();
        var totals = rows.Where(x => x.TotalBytes.HasValue).Select(x => x.TotalBytes!.Value).ToArray();
        return (rows.Sum(x => Math.Max(0, x.ProcessedBytes)), totals.Length == rows.Length ? totals.Sum() : null,
            rows.Count(x => x.Status == NodeOperationStatus.Succeeded), rows.Length);
    }

    internal static string BackupTypeName(PhysicalBackupType type) => type switch
    {
        PhysicalBackupType.Full => "full",
        PhysicalBackupType.Differential => "diff",
        PhysicalBackupType.Incremental => "incr",
        _ => throw new InvalidDataException("Physical backup type is invalid.")
    };

    internal static string JobIdempotencyKey(Guid runId, int runAttempt, int groupId, int nodeAttempt) =>
        $"physical:{runId:N}:run:{runAttempt}:group:{groupId}:attempt:{nodeAttempt}";

    internal static bool IdentityMatchesBinding(BackupAgentInstance instance,
        PhysicalBackupAgentBinding binding) =>
        instance.AgentId == binding.AgentId && instance.Id == binding.AgentInstanceRowId &&
        instance.InstanceId == binding.InstanceId && instance.SystemIdentifier == binding.SystemIdentifier &&
        instance.TimelineId == binding.TimelineId && instance.PostgresMajor == binding.PostgresMajor;

    internal static bool ExistingSetMatches(NodeBackupSet existing, Guid clusterId,
        PhysicalBackupAgentBinding binding, PhysicalBackupType backupType, string startLsn,
        string stopLsn, DateTimeOffset startedAt, DateTimeOffset completedAt) =>
        existing.ClusterId == clusterId && existing.CitusGroupId == binding.GroupId &&
        existing.Provider == "PgBackRest" && existing.ProviderRepositoryId == binding.RepositoryId &&
        existing.ProviderStanza == binding.Stanza && existing.SystemIdentifier == binding.SystemIdentifier &&
        existing.TimelineId == binding.TimelineId && existing.PostgresMajor == binding.PostgresMajor &&
        existing.Type == backupType && existing.BackupStartLsn == startLsn &&
        existing.BackupStopLsn == stopLsn && existing.StartedAt == startedAt &&
        existing.CompletedAt == completedAt;

    internal static bool HasTopologyDrift(string frozenFingerprint, string rediscoveredFingerprint) =>
        !string.Equals(frozenFingerprint, rediscoveredFingerprint, StringComparison.Ordinal);

    internal static void ApplyTerminalOutcome(BackupRun run, int succeeded, int mandatory,
        bool topologyDrifted, DateTimeOffset completedAt)
    {
        run.CompletedMandatoryNodeGroupCount = succeeded;
        run.CompletedAt = completedAt;
        run.HeartbeatAt = completedAt;
        run.RecoverySetComplete = false;
        run.Restorability = BackupRestorability.Incomplete;
        if (topologyDrifted)
        {
            run.Status = BackupRunStatus.Failed;
            run.CurrentPhase = "TopologyDrift";
            run.SafeError = "Physical topology identity or timeline changed during backup; rediscovery is required.";
        }
        else if (succeeded != mandatory)
        {
            run.Status = BackupRunStatus.Failed;
            run.CurrentPhase = "Incomplete";
            run.SafeError = "One or more mandatory replication groups did not complete a physical base backup.";
        }
        else
        {
            run.Status = BackupRunStatus.Succeeded;
            run.CurrentPhase = "BaseBackupRefreshComplete";
            run.SafeError = null;
        }
    }

    internal static async Task<TResult[]> RunBoundedAsync<TResult>(IReadOnlyList<PhysicalBackupAgentBinding> items,
        int maxGlobal, int maxPerHost, Func<PhysicalBackupAgentBinding, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        maxGlobal = Math.Clamp(maxGlobal, 1, 50);
        maxPerHost = Math.Clamp(maxPerHost, 1, 16);
        using var global = new SemaphoreSlim(maxGlobal, maxGlobal);
        var hosts = items.Select(x => x.Host).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x, _ => new SemaphoreSlim(maxPerHost, maxPerHost), StringComparer.OrdinalIgnoreCase);
        try
        {
            return await Task.WhenAll(items.Select(async item =>
            {
                await global.WaitAsync(cancellationToken);
                try
                {
                    var host = hosts[item.Host];
                    await host.WaitAsync(cancellationToken);
                    try { return await action(item); }
                    finally { host.Release(); }
                }
                finally { global.Release(); }
            }));
        }
        finally { foreach (var semaphore in hosts.Values) semaphore.Dispose(); }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal enum PhysicalJobAdoption { None, Waiting, Adopted }
internal enum PhysicalDurableJobDecision { Advance, Wait, AdoptSucceeded }
