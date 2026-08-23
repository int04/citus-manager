using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services.Snapshots;

public sealed class CoordinatedSnapshotOptions
{
    public const string SectionName = "Backup:Snapshots:Orchestrator";
    public int MaxParallelCreates { get; set; } = 4;
    public int CompletionTimeoutSeconds { get; set; } = 3600;
    public int StatusPollMilliseconds { get; set; } = 1000;
    public int CleanupTimeoutSeconds { get; set; } = 120;
    public int MaximumTopologyAgeSeconds { get; set; } = 60;
}

public sealed record SnapshotPlanTablespaceV1(uint Oid, string LocationHash);
public sealed record SnapshotPlanVolumeV1(string VolumeId, IReadOnlyList<SnapshotVolumeRole> Roles,
    IReadOnlyList<SnapshotPlanTablespaceV1> Tablespaces);
public sealed record SnapshotPlanNodeV1(int CitusGroupId, long CitusNodeId, Guid RequestId,
    string ConsistencyGroupId, string ProviderInstanceId, string SystemIdentifier, int TimelineId,
    int PostgresMajor,
    IReadOnlyList<SnapshotPlanVolumeV1> RequiredVolumes);
public sealed record CoordinatedSnapshotPlanV1(int SchemaVersion, Guid BackupRunId, Guid ClusterId,
    Guid ProviderProfileId, string Provider, string TopologyFingerprint, DateTimeOffset TopologyCapturedAt,
    int BlockTimeoutMilliseconds, int AcknowledgementBudgetMilliseconds, int SafetyMarginMilliseconds,
    IReadOnlyList<SnapshotPlanNodeV1> Nodes);

public sealed record CoordinatedSnapshotStatusV1(Guid BackupRunId, string Phase, int MandatoryGroups,
    int AcknowledgedGroups, int CompletedGroups, double CoveragePercent, long AgeSeconds,
    bool BlockProvenInactive, bool Restorable, string? SafeError);

public interface ICoordinatedSnapshotOrchestrator
{
    Task ExecuteAsync(Guid backupRunId, CancellationToken cancellationToken);
    Task<CoordinatedSnapshotStatusV1> StatusAsync(Guid backupRunId, CancellationToken cancellationToken);
}

public sealed class CoordinatedSnapshotBackupEngine(ICoordinatedSnapshotOrchestrator orchestrator) : IBackupEngine
{
    public BackupEngine Kind => BackupEngine.CoordinatedSnapshot;
    public Task ExecuteAsync(BackupExecutionContext context, CancellationToken cancellationToken) =>
        orchestrator.ExecuteAsync(context.RunId, cancellationToken);
}

public sealed class CoordinatedSnapshotOrchestrator(
    ControlDbContext db,
    ICitusPhysicalTopologyService topologyService,
    ISnapshotProviderFactory providerFactory,
    ISnapshotTargetProfileSourceFactory targetsFactory,
    ICitusClusterChangesBlockService blockService,
    IArtifactCommitter artifactCommitter,
    IBackupStorageProviderFactory storageFactory,
    IBackupSecretProtector secrets,
    IManifestKeyResolver manifestKeys,
    IPhysicalBackupLeaseService leases,
    IOptions<CitusClusterChangesBlockOptions> blockOptions,
    IOptions<CoordinatedSnapshotOptions> configured,
    TimeProvider clock,
    IRecoveryFeatureGate featureGate) : ICoordinatedSnapshotOrchestrator
{
    private const int MaximumGroups = RecoveryScaleGuards.MaximumMandatoryGroups;
    private const string ManifestName = "manifest.v2.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly CoordinatedSnapshotOptions _options = configured.Value;
    private readonly CitusClusterChangesBlockOptions _blockOptions = blockOptions.Value;

    public async Task ExecuteAsync(Guid backupRunId, CancellationToken cancellationToken)
    {
        var run = await db.BackupRuns.Include(x => x.Cluster).Include(x => x.Policy)
            .Include(x => x.DestinationCopies).SingleOrDefaultAsync(x => x.Id == backupRunId, cancellationToken)
            ?? throw new KeyNotFoundException("Snapshot backup run not found.");
        if (run.Status is BackupRunStatus.Queued or BackupRunStatus.RetryScheduled)
        {
            await featureGate.EnsureNewWorkAllowedAsync(BackupEngine.CoordinatedSnapshot, run.ClusterId, cancellationToken);
            await featureGate.EnsureAgentsNewWorkAllowedAsync(cancellationToken);
        }
        ValidateRun(run);
        var owner = $"snapshot-orchestrator-{Guid.NewGuid():N}";
        await using var lease = await leases.TryAcquireAsync($"snapshot-orchestration:{run.Id:N}", run.Id, owner, cancellationToken)
            ?? throw new InvalidOperationException("Another manager owns this coordinated snapshot run.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.LeaseLost);
        var ct = linked.Token;
        var state = await GetOrCreatePlanAsync(run, ct);
        var plan = ParsePlan(state);
        var provider = providerFactory.GetRequired(state.Provider);
        ValidateCapabilities(provider.Capabilities, plan.Nodes.Count);

        try
        {
            await PrepareAllAsync(state, plan, provider, ct);
            await ExecuteOrAdoptCreateWindowAsync(run, state, plan, provider, ct);
            await WaitCompletedAsync(run, state, plan, provider, ct);
            var after = await topologyService.GetAsync(run.ClusterId, ct);
            if (!string.Equals(after.Fingerprint, plan.TopologyFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("Citus topology changed after the coordinated snapshot window.");
            await CommitManifestAsync(run, state, plan, after, ct);
            var now = clock.GetUtcNow();
            state.Phase = SnapshotOrchestrationPhase.SnapshotSetValidated;
            state.CompletedAt = now; state.HeartbeatAt = now; state.SafeError = null;
            run.Status = BackupRunStatus.Succeeded; run.CompletedAt = now; run.CurrentPhase = "SnapshotSetValidated";
            run.MandatoryNodeGroupCount = plan.Nodes.Count; run.CompletedMandatoryNodeGroupCount = plan.Nodes.Count;
            run.RecoverySetComplete = true; run.Restorability = BackupRestorability.RecoverySetValidated;
            run.ConsistencyClass = BackupConsistencyClass.ClusterChangeBlockedSnapshot;
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException)
        {
            await CleanupOwnedIfBlockProvenInactiveAsync(run.Id, state, provider);
            await FailAsync(run.Id, "SNAPSHOT_CANCELLED", CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            await CleanupOwnedIfBlockProvenInactiveAsync(run.Id, state, provider);
            await FailAsync(run.Id, SafeCode(exception), CancellationToken.None);
            throw;
        }
    }

    public async Task<CoordinatedSnapshotStatusV1> StatusAsync(Guid backupRunId, CancellationToken ct)
    {
        var state = await db.SnapshotOrchestrationRuns.AsNoTracking().Include(x => x.Attempts)
            .SingleOrDefaultAsync(x => x.BackupRunId == backupRunId, ct)
            ?? throw new KeyNotFoundException("Snapshot orchestration state not found.");
        var block = await db.SnapshotBlockOperations.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == backupRunId, ct);
        var count = state.Attempts.Count;
        var ack = state.Attempts.Count(x => x.Phase >= SnapshotCreateAttemptPhase.Acknowledged &&
            x.Phase is not SnapshotCreateAttemptPhase.Incomplete and not SnapshotCreateAttemptPhase.Deleted and not SnapshotCreateAttemptPhase.Uncertain);
        var completed = state.Attempts.Count(x => x.Phase == SnapshotCreateAttemptPhase.Completed);
        var ageOrigin = block?.BlockStartTime ?? state.StartedAt;
        return new(backupRunId, state.Phase.ToString(), count, ack, completed,
            count == 0 ? 0 : Math.Round(100d * completed / count, 2),
            Math.Max(0, (long)(clock.GetUtcNow() - ageOrigin).TotalSeconds),
            block?.Phase == SnapshotBlockPhase.Inactive,
            state.Phase == SnapshotOrchestrationPhase.SnapshotSetValidated, state.SafeError);
    }

    private async Task<SnapshotOrchestrationRun> GetOrCreatePlanAsync(BackupRun run, CancellationToken ct)
    {
        var existing = await db.SnapshotOrchestrationRuns.Include(x => x.Attempts)
            .SingleOrDefaultAsync(x => x.BackupRunId == run.Id, ct);
        if (existing is not null) return existing;
        var policy = run.Policy!;
        var profile = policy.SnapshotProviderProfileId is { } profileId
            ? await db.SnapshotProviderProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == profileId && x.IsEnabled, ct)
            : null;
        if (profile is null) throw new InvalidOperationException("An enabled snapshot provider profile is required.");
        var topology = await topologyService.GetAsync(run.ClusterId, ct);
        if (topology.Groups.Count is < 1 or > MaximumGroups ||
            clock.GetUtcNow() - topology.CapturedAt > TimeSpan.FromSeconds(Math.Clamp(_options.MaximumTopologyAgeSeconds, 5, 300)))
            throw new InvalidOperationException("A fresh bounded active-primary topology is required.");
        var targets = targetsFactory.GetRequired(profile.Provider).GetTargets(profile.Id, run.ClusterId);
        if (targets.Count != topology.Groups.Count || targets.Select(x => x.CitusGroupId).Distinct().Count() != targets.Count)
            throw new InvalidOperationException("Snapshot target profiles do not exactly cover mandatory Citus groups.");
        var nodes = topology.Groups.OrderBy(x => x.CitusGroupId).Select(group =>
        {
            var target = targets.SingleOrDefault(x => x.CitusGroupId == group.CitusGroupId &&
                x.CitusNodeId == group.ActivePrimary.CitusNodeId)
                ?? throw new InvalidOperationException("Snapshot target does not match the captured active primary.");
            ValidateVolumeRoles(target, group.ActivePrimary);
            var requestId = DeterministicGuid($"snapshot-request:{run.Id:N}:{group.CitusGroupId}");
            var consistency = $"cm-{run.Id:N}-{group.CitusGroupId}";
            return new SnapshotPlanNodeV1(group.CitusGroupId, group.ActivePrimary.CitusNodeId, requestId,
                consistency, target.ProviderInstanceId, group.ActivePrimary.SystemIdentifier,
                group.ActivePrimary.TimelineId, group.ActivePrimary.PostgresMajor,
                target.RequiredVolumes.OrderBy(x => x.VolumeId, StringComparer.Ordinal)
                    .Select(x => new SnapshotPlanVolumeV1(x.VolumeId, x.Roles.Order().ToArray(),
                        x.Tablespaces.OrderBy(t => t.Oid).Select(t => new SnapshotPlanTablespaceV1(
                            t.Oid, t.LocationHash.ToLowerInvariant())).ToArray())).ToArray());
        }).ToArray();
        ValidateBudgets(policy);
        var plan = new CoordinatedSnapshotPlanV1(1, run.Id, run.ClusterId, profile.Id, profile.Provider,
            topology.Fingerprint, topology.CapturedAt, _blockOptions.BlockTimeoutMilliseconds,
            _blockOptions.SnapshotAcknowledgementBudgetMilliseconds, _blockOptions.SafetyMarginMilliseconds, nodes);
        var json = JsonSerializer.Serialize(plan, JsonOptions);
        var now = clock.GetUtcNow();
        var state = new SnapshotOrchestrationRun { BackupRunId = run.Id, ClusterId = run.ClusterId,
            ProviderProfileId = profile.Id, Provider = profile.Provider, TopologyFingerprint = topology.Fingerprint,
            PlanJson = json, PlanInputHash = Sha(json), StartedAt = now, HeartbeatAt = now };
        db.SnapshotOrchestrationRuns.Add(state);
        run.EnginePlanJson = json; run.MandatoryNodeGroupCount = nodes.Length; run.CurrentPhase = "PreparingSnapshots";
        await db.SaveChangesAsync(ct);
        return state;
    }

    private async Task PrepareAllAsync(SnapshotOrchestrationRun state, CoordinatedSnapshotPlanV1 plan,
        ISnapshotProvider provider, CancellationToken ct)
    {
        foreach (var node in plan.Nodes)
        {
            var existing = await db.SnapshotCreateAttempts.SingleOrDefaultAsync(x =>
                x.SnapshotOrchestrationRunId == state.Id && x.CitusGroupId == node.CitusGroupId, ct);
            if (existing is not null)
            {
                ValidatePrepared(existing, plan, node);
                continue;
            }
            var request = Request(plan, node);
            var prepared = await provider.PrepareAsync(request, ct);
            ValidatePreparedResult(prepared, request);
            db.SnapshotCreateAttempts.Add(new SnapshotCreateAttempt
            {
                SnapshotOrchestrationRunId = state.Id, CitusGroupId = node.CitusGroupId,
                CitusNodeId = node.CitusNodeId, RequestId = node.RequestId,
                ConsistencyGroupId = node.ConsistencyGroupId, RequestToken = prepared.RequestToken,
                InputHash = prepared.InputHash, PreparedJson = JsonSerializer.Serialize(prepared, JsonOptions),
                PreparedAt = clock.GetUtcNow()
            });
            await db.SaveChangesAsync(ct);
        }
        if (await db.SnapshotCreateAttempts.CountAsync(x => x.SnapshotOrchestrationRunId == state.Id, ct) != plan.Nodes.Count)
            throw new InvalidOperationException("Every provider request must be prepared before cluster changes are blocked.");
        state.Phase = SnapshotOrchestrationPhase.Prepared; state.HeartbeatAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private async Task ExecuteOrAdoptCreateWindowAsync(BackupRun run, SnapshotOrchestrationRun state,
        CoordinatedSnapshotPlanV1 plan, ISnapshotProvider provider, CancellationToken ct)
    {
        var priorBlock = await db.SnapshotBlockOperations.SingleOrDefaultAsync(x => x.RunId == run.Id, ct);
        if (priorBlock is not null)
        {
            if (priorBlock.Phase != SnapshotBlockPhase.Inactive)
            {
                var live = await blockService.StatusAsync(run.ClusterId, ct);
                if (!live.IsInactive)
                {
                    state.Phase = SnapshotOrchestrationPhase.BlockReleaseUncertain;
                    throw new InvalidOperationException("An owned cluster-change block is not proven inactive; watchdog or operator recovery is required.");
                }
                priorBlock.Phase = SnapshotBlockPhase.Inactive; priorBlock.CompletedAt ??= clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
            }
            var attempts = await Attempts(state.Id, ct);
            if (attempts.Any(x => x.Phase >= SnapshotCreateAttemptPhase.CreateAttemptFenced))
            {
                await AdoptFencedAttemptsAsync(attempts, provider, ct);
                var adopted = await Attempts(state.Id, ct);
                ValidateExactAcknowledgements(adopted, plan);
                var adoptedSafeDeadline = priorBlock.DeadlineAt.AddMilliseconds(-plan.SafetyMarginMilliseconds);
                if (priorBlock.CompletedAt is null || adopted.Any(x => x.AcknowledgedAt is null ||
                        x.AcknowledgedAt < priorBlock.StartedAt || x.AcknowledgedAt > priorBlock.CompletedAt ||
                        x.AcknowledgedAt > adoptedSafeDeadline))
                    throw new InvalidOperationException("Adopted acknowledgements were not durably recorded inside the owned block window.");
                return;
            }
            throw new InvalidOperationException("The previous block window ended before any durable snapshot create fence; a new run is required.");
        }

        IAsyncDisposable? block = null;
        Exception? createFailure = null;
        try
        {
            var immediatelyBeforeBlock = await topologyService.GetAsync(run.ClusterId, ct);
            if (!string.Equals(immediatelyBeforeBlock.Fingerprint, plan.TopologyFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("Citus topology changed after provider preparation and before the block window.");
            state.Phase = SnapshotOrchestrationPhase.Blocking; await db.SaveChangesAsync(ct);
            block = await blockService.AcquireAsync(run.ClusterId, run.Id, $"snapshot-{Environment.ProcessId}",
                run.RequestedBy ?? Guid.Empty, ct);
            state.Phase = SnapshotOrchestrationPhase.Creating; run.CurrentPhase = "CreatingSnapshots";
            await db.SaveChangesAsync(ct);
            var ownedBlock = await db.SnapshotBlockOperations.AsNoTracking().SingleAsync(x => x.RunId == run.Id, ct);
            var acknowledgementDeadline = ownedBlock.DeadlineAt.AddMilliseconds(-plan.SafetyMarginMilliseconds);
            var remainingAcknowledgement = acknowledgementDeadline - clock.GetUtcNow();
            if (remainingAcknowledgement <= TimeSpan.Zero)
                throw new TimeoutException("No safe provider acknowledgement budget remains inside the block window.");
            using var acknowledgement = CancellationTokenSource.CreateLinkedTokenSource(ct);
            acknowledgement.CancelAfter(remainingAcknowledgement < TimeSpan.FromMilliseconds(plan.AcknowledgementBudgetMilliseconds)
                ? remainingAcknowledgement : TimeSpan.FromMilliseconds(plan.AcknowledgementBudgetMilliseconds));
            var attempts = await Attempts(state.Id, acknowledgement.Token);
            var parallel = Math.Min(Math.Clamp(_options.MaxParallelCreates, 1, MaximumGroups),
                provider.Capabilities.MaxParallelRequests);
            foreach (var attempt in attempts)
            {
                if (attempt.Phase != SnapshotCreateAttemptPhase.Prepared)
                    throw new InvalidOperationException("A fresh block window may only consume prepared create attempts.");
                attempt.Phase = SnapshotCreateAttemptPhase.CreateAttemptFenced;
                attempt.CreateAttemptFencedAt = clock.GetUtcNow(); attempt.SafeError = null;
                await db.SaveChangesAsync(acknowledgement.Token); // commit every durable fence before provider fan-out
            }
            var outcomes = await SnapshotProviderRules.ExecuteBoundedAsync(attempts, parallel,
                async (attempt, token) =>
                {
                    try
                    {
                        var prepared = ParsePrepared(attempt);
                        var ack = await provider.CreateAsync(prepared, token);
                        ValidateAcknowledgement(prepared, ack);
                        return new CreateOutcome(attempt.Id, ack, null);
                    }
                    catch (Exception exception) { return new CreateOutcome(attempt.Id, null, exception); }
                }, acknowledgement.Token);
            foreach (var outcome in outcomes)
            {
                var attempt = attempts.Single(x => x.Id == outcome.AttemptId);
                if (outcome.Acknowledgement is not null)
                {
                    attempt.AcknowledgementJson = JsonSerializer.Serialize(outcome.Acknowledgement, JsonOptions);
                    attempt.AcknowledgedAt = clock.GetUtcNow();
                    if (attempt.AcknowledgedAt > acknowledgementDeadline)
                    {
                        attempt.Phase = SnapshotCreateAttemptPhase.Uncertain;
                        attempt.SafeError = "SNAPSHOT_ACK_DEADLINE_MISSED";
                    }
                    else attempt.Phase = SnapshotCreateAttemptPhase.Acknowledged;
                }
                else
                {
                    attempt.SafeError = "SNAPSHOT_CREATE_FAILED"; attempt.Phase = SnapshotCreateAttemptPhase.Uncertain;
                }
                await db.SaveChangesAsync(CancellationToken.None);
            }
            var failed = outcomes.FirstOrDefault(x => x.Error is not null);
            if (failed is not null) throw new InvalidOperationException("At least one provider create acknowledgement failed.", failed.Error);
            if (attempts.Any(x => x.Phase != SnapshotCreateAttemptPhase.Acknowledged))
                throw new TimeoutException("At least one acknowledgement missed the durable in-window deadline.");
        }
        catch (Exception exception) { createFailure = exception; }
        finally
        {
            if (block is not null) await block.DisposeAsync();
        }

        var blockRow = await db.SnapshotBlockOperations.AsNoTracking().SingleAsync(x => x.RunId == run.Id, CancellationToken.None);
        ClusterChangesBlockStatus liveStatus;
        try { liveStatus = await blockService.StatusAsync(run.ClusterId, CancellationToken.None); }
        catch { state.Phase = SnapshotOrchestrationPhase.BlockReleaseUncertain; await db.SaveChangesAsync(CancellationToken.None); throw; }
        if (blockRow.Phase != SnapshotBlockPhase.Inactive || !liveStatus.IsInactive)
        {
            state.Phase = SnapshotOrchestrationPhase.BlockReleaseUncertain;
            await db.SaveChangesAsync(CancellationToken.None);
            throw new InvalidOperationException("Cluster-change block release is not proven inactive.");
        }
        state.Phase = SnapshotOrchestrationPhase.BlockReleased; await db.SaveChangesAsync(CancellationToken.None);
        if (createFailure is not null)
        {
            await CleanupIncompleteAsync(state.Id, provider);
            throw new InvalidOperationException("Snapshot create acknowledgement set is incomplete or uncertain.", createFailure);
        }
        ValidateExactAcknowledgements(await Attempts(state.Id, CancellationToken.None), plan);
        var released = await db.SnapshotBlockOperations.AsNoTracking().SingleAsync(x => x.RunId == run.Id, CancellationToken.None);
        var acknowledged = await Attempts(state.Id, CancellationToken.None);
        var safeDeadline = released.DeadlineAt.AddMilliseconds(-plan.SafetyMarginMilliseconds);
        if (released.CompletedAt is null || acknowledged.Any(x => x.AcknowledgedAt is null ||
                x.AcknowledgedAt < released.StartedAt || x.AcknowledgedAt > released.CompletedAt || x.AcknowledgedAt > safeDeadline))
            throw new InvalidOperationException("Every mandatory acknowledgement must be durably recorded inside the owned block window.");
    }

    private async Task AdoptFencedAttemptsAsync(IReadOnlyList<SnapshotCreateAttempt> attempts,
        ISnapshotProvider provider, CancellationToken ct)
    {
        foreach (var attempt in attempts)
        {
            if (attempt.Phase < SnapshotCreateAttemptPhase.CreateAttemptFenced)
            {
                attempt.Phase = SnapshotCreateAttemptPhase.Incomplete;
                attempt.SafeError = "SNAPSHOT_CREATE_NOT_FENCED";
                continue;
            }
            var acknowledgementWasDurableInsideWindow = attempt.AcknowledgementJson is not null;
            await AdoptOneAsync(attempt, provider, ct);
            if (!acknowledgementWasDurableInsideWindow)
            {
                attempt.Phase = SnapshotCreateAttemptPhase.Incomplete;
                attempt.SafeError = "SNAPSHOT_ACK_NOT_DURABLE_IN_WINDOW";
            }
        }
        await db.SaveChangesAsync(ct);
        if (attempts.Any(x => x.Phase != SnapshotCreateAttemptPhase.Acknowledged && x.Phase != SnapshotCreateAttemptPhase.Completed))
        {
            await CleanupIncompleteAsync(attempts[0].SnapshotOrchestrationRunId, provider);
            throw new InvalidOperationException("A fenced snapshot create could not be adopted as one exact complete set.");
        }
    }

    internal async Task<SnapshotCreateAttempt> AdoptOneAsync(SnapshotCreateAttempt attempt,
        ISnapshotProvider provider, CancellationToken ct)
    {
        if (attempt.AcknowledgementJson is not null) return attempt;
        var prepared = ParsePrepared(attempt);
        var ack = await provider.LookupCreateAsync(prepared, ct); // never CreateAsync after durable fence adoption
        if (ack is null)
        {
            var observation = await provider.InspectCreateAsync(prepared, ct);
            attempt.ObservationJson = JsonSerializer.Serialize(observation, JsonOptions);
            attempt.Phase = observation.Snapshots.Count == 0 ? SnapshotCreateAttemptPhase.Incomplete : SnapshotCreateAttemptPhase.Uncertain;
            attempt.SafeError = observation.Snapshots.Count == 0 ? "SNAPSHOT_LOOKUP_EMPTY" : "SNAPSHOT_LOOKUP_PARTIAL";
        }
        else
        {
            ValidateAcknowledgement(prepared, ack);
            attempt.AcknowledgementJson = JsonSerializer.Serialize(ack, JsonOptions);
            attempt.AcknowledgedAt ??= clock.GetUtcNow(); attempt.Phase = SnapshotCreateAttemptPhase.Acknowledged;
            attempt.SafeError = null;
        }
        await db.SaveChangesAsync(ct);
        return attempt;
    }

    private async Task WaitCompletedAsync(BackupRun run, SnapshotOrchestrationRun state, CoordinatedSnapshotPlanV1 plan,
        ISnapshotProvider provider, CancellationToken ct)
    {
        state.Phase = SnapshotOrchestrationPhase.WaitingForCompletion; await db.SaveChangesAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.CompletionTimeoutSeconds, 10, 86_400)));
        var delay = Math.Clamp(_options.StatusPollMilliseconds, 100, 30_000);
        while (true)
        {
            var attempts = await Attempts(state.Id, timeout.Token);
            ValidateExactAcknowledgements(attempts, plan);
            var all = true;
            foreach (var attempt in attempts.Where(x => x.Phase != SnapshotCreateAttemptPhase.Completed))
            {
                var ack = ParseAcknowledgement(attempt);
                var status = await provider.GetStatusAsync(ack, timeout.Token);
                ValidateStatus(ack, status);
                attempt.ObservationJson = JsonSerializer.Serialize(new { status.Status, status.CheckedAt,
                    status.Snapshots, status.AlreadyAbsentSnapshotIds,
                    safeCode = status.SafeError is null ? null : "SNAPSHOT_PROVIDER_STATUS_MESSAGE_REDACTED" }, JsonOptions);
                if (status.Status == SnapshotSetStatus.Error)
                {
                    attempt.Phase = SnapshotCreateAttemptPhase.Incomplete;
                    attempt.SafeError = "SNAPSHOT_PROVIDER_STATUS_ERROR";
                    await db.SaveChangesAsync(timeout.Token);
                    await CleanupIncompleteAsync(state.Id, provider);
                    throw new InvalidOperationException("Snapshot provider did not complete the exact required set.");
                }
                if (status.Status == SnapshotSetStatus.Completed)
                { attempt.Phase = SnapshotCreateAttemptPhase.Completed; attempt.CompletedAt = clock.GetUtcNow(); }
                else all = false;
            }
            run.CompletedMandatoryNodeGroupCount = attempts.Count(x => x.Phase == SnapshotCreateAttemptPhase.Completed);
            run.CurrentPhase = "WaitingForSnapshotCompletion";
            await db.SaveChangesAsync(timeout.Token);
            if (all && attempts.All(x => x.Phase == SnapshotCreateAttemptPhase.Completed)) return;
            await Task.Delay(delay, timeout.Token);
            delay = Math.Min(delay * 2, 30_000);
        }
    }

    internal async Task CleanupIncompleteAsync(Guid stateId, ISnapshotProvider provider)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(_options.CleanupTimeoutSeconds, 1, 300)));
        var attempts = await Attempts(stateId, CancellationToken.None);
        foreach (var attempt in attempts)
        {
            try
            {
                if (attempt.AcknowledgementJson is null && attempt.Phase < SnapshotCreateAttemptPhase.CreateAttemptFenced)
                {
                    attempt.ObservationJson = JsonSerializer.Serialize(new { safeCode = "SNAPSHOT_CREATE_NOT_ISSUED" }, JsonOptions);
                    attempt.Phase = SnapshotCreateAttemptPhase.Deleted; attempt.SafeError = null;
                    continue;
                }
                IReadOnlyList<string> expectedOwnedIds;
                SnapshotDeleteResult result;
                if (attempt.AcknowledgementJson is not null)
                {
                    var acknowledgement = ParseAcknowledgement(attempt);
                    expectedOwnedIds = acknowledgement.Snapshots.Select(x => x.SnapshotId).Order(StringComparer.Ordinal).ToArray();
                    result = await provider.DeleteAsync(acknowledgement, cleanup.Token);
                    attempt.ObservationJson = JsonSerializer.Serialize(result, JsonOptions);
                }
                else
                {
                    var prepared = ParsePrepared(attempt);
                    var observation = await provider.InspectCreateAsync(prepared, cleanup.Token);
                    expectedOwnedIds = observation.Snapshots.Select(x => x.SnapshotId).Order(StringComparer.Ordinal).ToArray();
                    result = await provider.DeleteIncompleteCreateAsync(prepared, cleanup.Token);
                    attempt.ObservationJson = JsonSerializer.Serialize(new
                    { safeCode = "SNAPSHOT_INCOMPLETE_CLEANUP", observation = new
                        { observation.RequestToken, observation.IsCompleteSet, observation.CheckedAt, observation.Snapshots },
                        deletion = result }, JsonOptions);
                }
                var accounted = result.DeletedSnapshotIds.Concat(result.AlreadyAbsentSnapshotIds).Order(StringComparer.Ordinal).ToArray();
                var exact = result.UncertainSnapshotIds.Count == 0 &&
                    result.DeletedSnapshotIds.Distinct(StringComparer.Ordinal).Count() == result.DeletedSnapshotIds.Count &&
                    result.AlreadyAbsentSnapshotIds.Distinct(StringComparer.Ordinal).Count() == result.AlreadyAbsentSnapshotIds.Count &&
                    !result.DeletedSnapshotIds.Intersect(result.AlreadyAbsentSnapshotIds, StringComparer.Ordinal).Any() &&
                    accounted.SequenceEqual(expectedOwnedIds, StringComparer.Ordinal);
                if (!exact && attempt.AcknowledgementJson is not null)
                    attempt.ObservationJson = JsonSerializer.Serialize(new
                    { safeCode = "SNAPSHOT_CLEANUP_ORPHAN_UNCERTAIN", expectedOwnedSnapshotIds = expectedOwnedIds,
                        deletion = result }, JsonOptions);
                attempt.Phase = exact ? SnapshotCreateAttemptPhase.Deleted : SnapshotCreateAttemptPhase.Uncertain;
                attempt.SafeError = exact ? null : "SNAPSHOT_CLEANUP_ORPHAN_UNCERTAIN";
            }
            catch
            {
                attempt.Phase = SnapshotCreateAttemptPhase.Uncertain;
                attempt.SafeError = "SNAPSHOT_CLEANUP_FAILED";
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task CleanupOwnedIfBlockProvenInactiveAsync(Guid runId, SnapshotOrchestrationRun state,
        ISnapshotProvider provider)
    {
        try
        {
            db.ChangeTracker.Clear();
            var block = await db.SnapshotBlockOperations.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == runId, CancellationToken.None);
            if (block?.Phase != SnapshotBlockPhase.Inactive || !(await blockService.StatusAsync(state.ClusterId, CancellationToken.None)).IsInactive)
                return;
            await CleanupIncompleteAsync(state.Id, provider);
        }
        catch
        {
            // Durable attempt rows remain explicit orphan/incomplete evidence. Never clean up without both proofs.
        }
    }

    private async Task CommitManifestAsync(BackupRun run, SnapshotOrchestrationRun state,
        CoordinatedSnapshotPlanV1 plan, CitusPhysicalTopologySnapshot topology, CancellationToken ct)
    {
        state.Phase = SnapshotOrchestrationPhase.CommittingManifest; await db.SaveChangesAsync(ct);
        var attempts = await Attempts(state.Id, ct);
        if (attempts.Any(x => x.Phase != SnapshotCreateAttemptPhase.Completed))
            throw new InvalidOperationException("Only a completed exact snapshot set may be committed.");
        var blockEvidence = await db.SnapshotBlockOperations.AsNoTracking().SingleAsync(x => x.RunId == run.Id, ct);
        if (blockEvidence.Phase != SnapshotBlockPhase.Inactive || blockEvidence.CompletedAt is null)
            throw new InvalidOperationException("Snapshot manifest requires durable inactive block evidence.");
        var metadata = attempts.OrderBy(x => x.CitusGroupId).Select(attempt =>
        {
            var path = ArtifactRelativePath.Validate($"clusters/{run.ClusterId:N}/snapshots/{run.Id:N}/nodes/{attempt.CitusGroupId}/snapshot-metadata.v1.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, run.Id, run.ClusterId,
                attempt.CitusGroupId, attempt.CitusNodeId, attempt.RequestId, attempt.ConsistencyGroupId,
                prepared = ParsePrepared(attempt), acknowledgement = ParseAcknowledgement(attempt),
                block = new { blockEvidence.Id, blockEvidence.RequestorPid, blockEvidence.WorkerPid,
                    blockEvidence.BlockStartTime, blockEvidence.StartedAt, blockEvidence.CompletedAt,
                    blockEvidence.TimeoutMilliseconds, blockEvidence.NodeCount } }, JsonOptions);
            return new SnapshotMetadataArtifact(path, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }).ToArray();
        var manifest = BuildManifest(run, state, plan, topology, attempts, blockEvidence, metadata);
        var written = new ManifestV2Writer(manifestKeys).Write(manifest);
        _ = new ManifestV2Reader(manifestKeys).Read(written.CanonicalBytes);
        var path = ArtifactRelativePath.Validate($"clusters/{run.ClusterId:N}/snapshots/{run.Id:N}/{ManifestName}");
        if (run.DestinationCopies.Count == 0) throw new InvalidOperationException("A required manifest destination is missing.");
        var versions = run.DestinationCopies.ToDictionary(x => x.StorageProfileId, x =>
        {
            var value = JsonSerializer.Deserialize<StorageProfileVersion>(secrets.Unprotect(x.ProtectedStorageSnapshot), JsonOptions)
                ?? throw new InvalidOperationException("Storage snapshot is invalid.");
            if (value.StorageProfileId != x.StorageProfileId || value.Version != x.StorageProfileVersion)
                throw new InvalidOperationException("Storage snapshot binding is invalid.");
            return value;
        });
        var destinations = run.DestinationCopies.OrderBy(x => x.StorageProfileId).Select((copy, index) =>
            new ArtifactCommitDestination(copy.StorageProfileId.ToString("N"),
                new ImmutableSnapshotArtifactStorage(storageFactory.Create(versions[copy.StorageProfileId]),
                    metadata.Append(new SnapshotMetadataArtifact(path, written.CanonicalBytes,
                        Convert.ToHexStringLower(SHA256.HashData(written.CanonicalBytes)))).ToArray()),
                index == 0 ? ArtifactDestinationRequirement.RequiredCandidate : ArtifactDestinationRequirement.Optional,
                copy.ProviderResumeStateJson)).ToArray();
        var result = await artifactCommitter.CommitAsync(new(new SnapshotManifestProducer(metadata, path, written.CanonicalBytes), destinations,
            new ArtifactCommitOptions { MaxConcurrency = 4, MaxDestinations = 64, MaxArtifacts = MaximumGroups + 1,
                MinimumRequiredDestinationCopies = 1, MaxArtifactPlainBytes = 8 * 1024 * 1024,
                MaxArtifactStoredBytes = 8 * 1024 * 1024, MaxTotalPlainBytes = 8 * 1024 * 1024,
                MaxTotalStoredBytes = 8 * 1024 * 1024 }), ct);
        var required = result.Destinations.Single(x => x.Requirement == ArtifactDestinationRequirement.RequiredCandidate);
        if (!result.RequiredDestinationsSatisfied || !required.RequiredArtifactsCommitted)
            throw new InvalidOperationException("Required snapshot manifest destination commit failed.");
        var requiredCopyId = Guid.ParseExact(required.DestinationId, "N");
        var requiredStorage = storageFactory.Create(versions[requiredCopyId]);
        await using (var readback = await requiredStorage.OpenReadAsync(path, ct))
        {
            var read = await new ManifestV2Reader(manifestKeys).ReadAsync(readback, ct);
            if (read.BackupId != run.Id || read.Cluster.ClusterId != run.ClusterId ||
                !read.RecoverySet.Complete || read.RecoverySet.CoveredGroupCount != plan.Nodes.Count)
                throw new ManifestIntegrityException("Required snapshot manifest readback binding failed.");
        }
        foreach (var item in metadata)
        {
            await using var readback = await requiredStorage.OpenReadAsync(item.Path, ct);
            var hash = await ArtifactHashing.HashStreamAsync(readback, item.Bytes.Length, ct);
            if (hash.Length != item.Bytes.Length || hash.Sha256 != item.Sha256)
                throw new ManifestIntegrityException("Required snapshot metadata readback validation failed.");
        }
        state.ManifestPath = path; state.ManifestSha256 = written.Sha256["sha256:".Length..];
        run.ManifestJson = Encoding.UTF8.GetString(written.CanonicalBytes); run.ManifestHmac = written.Manifest.Signature.Value;
        foreach (var copy in run.DestinationCopies)
        {
            var item = result.Destinations.Single(x => x.DestinationId == copy.StorageProfileId.ToString("N"));
            copy.ManifestCommitted = item.RequiredArtifactsCommitted; copy.Status = item.RequiredArtifactsCommitted
                ? BackupCopyStatus.Succeeded : BackupCopyStatus.Failed; copy.CompletedAt = clock.GetUtcNow();
            copy.SafeError = item.SafeError is null ? null : "SNAPSHOT_DESTINATION_COMMIT_FAILED"; copy.UploadedBytes = item.UploadedBytes;
            copy.UploadedObjects = item.UploadedArtifacts; copy.ProviderResumeStateJson = item.ResumeStateJson;
        }
        var expectedArtifacts = metadata.Select(item => new BackupArtifact { BackupRunId = run.Id,
                Kind = BackupArtifactKind.SnapshotMetadata, RelativePath = item.Path,
                PlainLength = item.Bytes.Length, StoredLength = item.Bytes.Length, Sha256 = item.Sha256,
                ContentType = "application/json", RequiredForRestore = true })
            .Append(new BackupArtifact { BackupRunId = run.Id, Kind = BackupArtifactKind.ClusterManifest,
                RelativePath = path, PlainLength = written.CanonicalBytes.Length, StoredLength = written.CanonicalBytes.Length,
                Sha256 = state.ManifestSha256, ContentType = "application/json", RequiredForRestore = true }).ToArray();
        var expectedPaths = expectedArtifacts.Select(x => x.RelativePath).ToArray();
        var existingArtifacts = await db.BackupArtifacts.Where(x => x.BackupRunId == run.Id &&
            expectedPaths.Contains(x.RelativePath)).ToArrayAsync(ct);
        foreach (var expected in expectedArtifacts)
        {
            var existing = existingArtifacts.SingleOrDefault(x => x.RelativePath == expected.RelativePath);
            if (existing is null) db.BackupArtifacts.Add(expected);
            else if (existing.Kind != expected.Kind || existing.PlainLength != expected.PlainLength ||
                existing.StoredLength != expected.StoredLength || existing.Sha256 != expected.Sha256 ||
                !existing.RequiredForRestore)
                throw new ManifestIntegrityException("Durable snapshot artifact metadata changed during crash adoption.");
        }
        await db.SaveChangesAsync(ct); // recovery-set flag is deliberately persisted only by caller after readback
    }

    private static ManifestV2 BuildManifest(BackupRun run, SnapshotOrchestrationRun state,
        CoordinatedSnapshotPlanV1 plan, CitusPhysicalTopologySnapshot topology,
        IReadOnlyList<SnapshotCreateAttempt> attempts, SnapshotBlockOperation blockEvidence,
        IReadOnlyList<SnapshotMetadataArtifact> metadata)
    {
        var pgMajors = plan.Nodes.Select(x => x.PostgresMajor).Distinct().ToArray();
        if (pgMajors.Length != 1 || run.Cluster is null || string.IsNullOrWhiteSpace(run.Cluster.CitusVersion))
            throw new InvalidOperationException("Snapshot manifest requires one PostgreSQL major and exact Citus version.");
        var topologyNodes = topology.Groups.OrderBy(x => x.CitusGroupId).Select(x => JsonSerializer.SerializeToElement(new
        { x.CitusGroupId, x.ActivePrimary.CitusNodeId, x.ActivePrimary.Host, x.ActivePrimary.Port,
            x.ActivePrimary.SystemIdentifier, x.ActivePrimary.TimelineId, x.ActivePrimary.PostgresMajor }, JsonOptions)).ToArray();
        var recoveryNodes = plan.Nodes.OrderBy(x => x.CitusGroupId).Select(node =>
        {
            var attempt = attempts.Single(x => x.CitusGroupId == node.CitusGroupId);
            var ack = ParseAcknowledgement(attempt);
            var prepared = ParsePrepared(attempt);
            return new ManifestSnapshotNode
            {
                CitusGroupId = node.CitusGroupId, LogicalRole = node.CitusGroupId == 0 ? "coordinator" : "worker",
                SourceNodeId = checked((int)node.CitusNodeId),
                SystemIdentifier = node.SystemIdentifier, TimelineId = node.TimelineId, PostgresMajor = node.PostgresMajor,
                Provider = ack.Provider, ProviderAccountId = ack.OwnerAccountId, ProviderRegion = ack.Region,
                ProviderInstanceId = ack.ProviderInstanceId, ProviderRequestId = ack.ProviderRequestId,
                RequestToken = ack.RequestToken, InputHash = ack.InputHash, ConsistencyGroupId = ack.ConsistencyGroupId,
                Volumes = prepared.RequiredVolumes.OrderBy(x => x.VolumeId, StringComparer.Ordinal).Select(volume =>
                    new ManifestSnapshotVolume { VolumeId = volume.VolumeId, DeviceName = volume.DeviceName,
                        IsRoot = volume.IsRoot, Roles = volume.Roles.Select(x => x.ToString()).ToArray(),
                        SnapshotId = ack.Snapshots.Single(x => x.VolumeId == volume.VolumeId).SnapshotId,
                        Tablespaces = volume.Tablespaces.OrderBy(x => x.Oid).Select(x =>
                            new ManifestSnapshotTablespace { Oid = x.Oid,
                                LocationHash = x.LocationHash.ToLowerInvariant() }).ToArray() }).ToArray(),
                OptionalExtensions = Ext(new { node.RequestId })
            };
        }).ToArray();
        var coordinator = topologyNodes.FirstOrDefault(x => x.GetProperty("citusGroupId").GetInt32() == 0);
        if (coordinator.ValueKind == JsonValueKind.Undefined) coordinator = topologyNodes[0];
        return new ManifestV2
        {
            Format = "citus-manager-backup", FormatVersion = 2, BackupId = run.Id,
            OperationKind = "CoordinatedSnapshot", Engine = "CoordinatedSnapshot",
            ConsistencyClass = "ClusterChangeBlockedSnapshot",
            CreatedAt = blockEvidence.BlockStartTime ?? blockEvidence.StartedAt,
            Cluster = new ManifestCluster { ClusterId = run.ClusterId, Name = run.Cluster.Name,
                PostgresMajor = pgMajors[0], CitusVersion = run.Cluster.CitusVersion,
                DatabaseName = run.Cluster.Database, TopologyFingerprint = plan.TopologyFingerprint,
                TopologySnapshot = new ManifestTopologySnapshot { Coordinator = coordinator, Nodes = topologyNodes,
                    DistributedTables = [], ReferenceTables = [], ColocationGroups = [],
                    OptionalExtensions = Ext(new { plan.TopologyCapturedAt, state.PlanInputHash }) } },
            RecoverySet = new ManifestRecoverySet { MandatoryGroupCount = plan.Nodes.Count,
                CoveredGroupCount = recoveryNodes.Length, Complete = recoveryNodes.Length == plan.Nodes.Count,
                Nodes = [], SnapshotNodes = recoveryNodes, OptionalExtensions = Ext(new { blockTimeoutMilliseconds = plan.BlockTimeoutMilliseconds,
                    acknowledgementBudgetMilliseconds = plan.AcknowledgementBudgetMilliseconds,
                    safetyMarginMilliseconds = plan.SafetyMarginMilliseconds }) },
            Artifacts = metadata.Select(x => new ManifestArtifact { Kind = "SnapshotMetadata", Path = x.Path,
                SizeBytes = x.Bytes.Length, Sha256 = x.Sha256, RequiredForRestore = true,
                ContentType = "application/json" }).ToArray(), Validation = new ManifestValidation { PreflightPassed = true,
                WalCoveragePassed = true, ArtifactValidationPassed = true,
                OptionalExtensions = Ext(new { exactSnapshotCoveragePassed = true }) },
            Compatibility = new ManifestCompatibility { PhysicalRestoreRequiresSamePostgresMajor = true,
                RequiredPostgresMajor = pgMajors[0], RequiredCitusVersion = run.Cluster.CitusVersion,
                RequiredAgentMinimumVersion = "0.0.0" },
            Security = new ManifestSecurity { ManifestKeyId = ConfiguredManifestKeyResolver.DefaultKeyId,
                ManifestKeyVersion = ConfiguredManifestKeyResolver.DefaultKeyVersion, ContainsSecrets = false },
            Signature = new ManifestSignature { Algorithm = "HMAC-SHA256", Value = string.Empty },
            OptionalExtensions = Ext(new { state.ProviderProfileId, state.PlanInputHash,
                blockWindow = new { blockEvidence.Id, blockEvidence.RequestorPid, blockEvidence.WorkerPid,
                    blockEvidence.BlockStartTime, blockEvidence.StartedAt, blockEvidence.CompletedAt,
                    blockEvidence.TimeoutMilliseconds, blockEvidence.NodeCount } })
        };
    }

    private async Task FailAsync(Guid runId, string safeError, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var state = await db.SnapshotOrchestrationRuns.SingleOrDefaultAsync(x => x.BackupRunId == runId, ct);
        var run = await db.BackupRuns.SingleOrDefaultAsync(x => x.Id == runId, ct);
        if (state is not null && state.Phase != SnapshotOrchestrationPhase.BlockReleaseUncertain)
            state.Phase = SnapshotOrchestrationPhase.Incomplete;
        if (state is not null) { state.SafeError = safeError; state.CompletedAt = clock.GetUtcNow(); }
        if (run is not null && run.Status != BackupRunStatus.Succeeded)
        { run.Status = BackupRunStatus.Failed; run.Restorability = BackupRestorability.Invalid;
            run.RecoverySetComplete = false; run.SafeError = safeError; run.CompletedAt = clock.GetUtcNow();
            run.CurrentPhase = state?.Phase.ToString() ?? "SnapshotFailed"; }
        await db.SaveChangesAsync(ct);
    }

    private async Task<List<SnapshotCreateAttempt>> Attempts(Guid id, CancellationToken ct) =>
        await db.SnapshotCreateAttempts.Where(x => x.SnapshotOrchestrationRunId == id)
            .OrderBy(x => x.CitusGroupId).ToListAsync(ct);

    private static SnapshotPrepareRequest Request(CoordinatedSnapshotPlanV1 plan, SnapshotPlanNodeV1 node) =>
        new(plan.ProviderProfileId, plan.BackupRunId, node.RequestId, node.ConsistencyGroupId,
            new(plan.ClusterId, node.CitusGroupId, node.CitusNodeId, true, node.ProviderInstanceId,
                node.RequiredVolumes.Select(x => new SnapshotRequiredVolume(x.VolumeId, x.Roles)
                { Tablespaces = x.Tablespaces.Select(t => new SnapshotTablespaceBinding(t.Oid, t.LocationHash)).ToArray() }).ToArray()));

    private static CoordinatedSnapshotPlanV1 ParsePlan(SnapshotOrchestrationRun state)
    {
        var plan = JsonSerializer.Deserialize<CoordinatedSnapshotPlanV1>(state.PlanJson, JsonOptions)
            ?? throw new InvalidOperationException("Snapshot plan is invalid.");
        if (plan.SchemaVersion != 1 || Sha(state.PlanJson) != state.PlanInputHash ||
            plan.BackupRunId != state.BackupRunId || plan.ClusterId != state.ClusterId ||
            plan.ProviderProfileId != state.ProviderProfileId || plan.Provider != state.Provider ||
            plan.TopologyFingerprint != state.TopologyFingerprint || plan.Nodes.Count is < 1 or > MaximumGroups)
            throw new InvalidOperationException("Immutable snapshot plan binding is invalid.");
        return plan;
    }

    private static SnapshotPrepareResult ParsePrepared(SnapshotCreateAttempt attempt) =>
        JsonSerializer.Deserialize<SnapshotPrepareResult>(attempt.PreparedJson, JsonOptions)
        ?? throw new InvalidOperationException("Prepared snapshot request is invalid.");
    private static SnapshotCreateAcknowledgement ParseAcknowledgement(SnapshotCreateAttempt attempt) =>
        JsonSerializer.Deserialize<SnapshotCreateAcknowledgement>(attempt.AcknowledgementJson ?? string.Empty, JsonOptions)
        ?? throw new InvalidOperationException("Snapshot acknowledgement is invalid.");

    private static void ValidateRun(BackupRun run)
    {
        if (run.Engine != BackupEngine.CoordinatedSnapshot || run.Policy is null || run.Cluster is null ||
            run.ClusterId == Guid.Empty || run.Status is not (BackupRunStatus.Queued or BackupRunStatus.Running or BackupRunStatus.RetryScheduled))
            throw new InvalidOperationException("Backup run is not eligible for coordinated snapshot execution.");
    }

    private void ValidateBudgets(ClusterBackupPolicy policy)
    {
        if (_blockOptions.BlockTimeoutMilliseconds is < 1000 or > 120000 ||
            _blockOptions.SnapshotAcknowledgementBudgetMilliseconds <= 0 || _blockOptions.SafetyMarginMilliseconds <= 0 ||
            _blockOptions.SnapshotAcknowledgementBudgetMilliseconds + _blockOptions.SafetyMarginMilliseconds >= _blockOptions.BlockTimeoutMilliseconds ||
            policy.SnapshotBlockTimeoutMs != _blockOptions.BlockTimeoutMilliseconds ||
            policy.SnapshotCreateSafetyMarginMs < _blockOptions.SafetyMarginMilliseconds)
            throw new InvalidOperationException("Snapshot acknowledgement budget plus safety margin must fit the exact configured block timeout.");
    }

    private static void ValidateCapabilities(SnapshotProviderCapabilities cap, int nodeCount)
    {
        if (!cap.AtomicPerNodeMultiVolumeGroup || !cap.RequiresCreateAcknowledgement || !cap.SupportsTags ||
            nodeCount > cap.MaxNodesPerOperation || cap.MaxParallelRequests is < 1 or > MaximumGroups ||
            (!cap.NativeCreateIdempotency && !cap.RequiresDurableCreateAttemptFence))
            throw new InvalidOperationException("Snapshot provider lacks required atomicity, acknowledgement, tagging, or durable-fence capabilities.");
    }

    internal static void ValidateVolumeRoles(SnapshotConfiguredNodeTarget target, PhysicalTopologyNode node)
    {
        var roles = target.RequiredVolumes.SelectMany(x => x.Roles).ToHashSet();
        if (!roles.Contains(SnapshotVolumeRole.PgData) || !roles.Contains(SnapshotVolumeRole.Wal) ||
            !roles.Contains(SnapshotVolumeRole.Root))
            throw new InvalidOperationException("Typed snapshot target must cover PGDATA, WAL, and root volumes.");
        var expected = node.Tablespaces.OrderBy(x => x.Oid).Select(x =>
            new SnapshotTablespaceBinding(x.Oid, TablespaceLocationHash(x.Location))).ToArray();
        var configured = target.RequiredVolumes.SelectMany(x => x.Tablespaces).OrderBy(x => x.Oid).ToArray();
        if (configured.Length != expected.Length || configured.GroupBy(x => x.Oid).Any(x => x.Count() != 1) ||
            !configured.SequenceEqual(expected))
            throw new InvalidOperationException("Typed snapshot target tablespace OID and location-hash mappings must exactly match fresh topology.");
    }

    internal static string TablespaceLocationHash(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && value.Length == 64 && value.All(Uri.IsHexDigit))
            return value.ToLowerInvariant();
        var normalized = string.IsNullOrWhiteSpace(value) ? "<postgres-default-tablespace>" :
            value.Trim().Replace('\\', '/').TrimEnd('/');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    private static void ValidatePrepared(SnapshotCreateAttempt attempt, CoordinatedSnapshotPlanV1 plan, SnapshotPlanNodeV1 node)
    {
        if (attempt.CitusNodeId != node.CitusNodeId || attempt.RequestId != node.RequestId ||
            attempt.ConsistencyGroupId != node.ConsistencyGroupId) throw new InvalidOperationException("Prepared snapshot attempt drifted from its immutable plan.");
        ValidatePreparedResult(ParsePrepared(attempt), Request(plan, node));
    }

    private static void ValidatePreparedResult(SnapshotPrepareResult prepared, SnapshotPrepareRequest request)
    {
        var actual = prepared.Request;
        if (actual.ProfileId != request.ProfileId || actual.RunId != request.RunId || actual.RequestId != request.RequestId ||
            actual.ConsistencyGroupId != request.ConsistencyGroupId || actual.Node.ClusterId != request.Node.ClusterId ||
            actual.Node.CitusGroupId != request.Node.CitusGroupId || actual.Node.NodeId != request.Node.NodeId ||
            actual.Node.IsActivePrimary != request.Node.IsActivePrimary ||
            actual.Node.ProviderInstanceId != request.Node.ProviderInstanceId ||
            prepared.InputHash != SnapshotProviderRules.CreateInputHash(request) ||
            prepared.RequestToken != SnapshotProviderRules.CreateRequestToken(request) ||
            prepared.RequiredVolumes.Select(x => x.VolumeId).ToHashSet(StringComparer.Ordinal)
                .SetEquals(request.Node.RequiredVolumes.Select(x => x.VolumeId)) is false ||
            actual.Node.RequiredVolumes.Count != request.Node.RequiredVolumes.Count ||
            request.Node.RequiredVolumes.Any(expected => !actual.Node.RequiredVolumes.Any(actualVolume =>
                actualVolume.VolumeId == expected.VolumeId && actualVolume.Roles.Order().SequenceEqual(expected.Roles.Order()) &&
                actualVolume.Tablespaces.OrderBy(t => t.Oid).SequenceEqual(expected.Tablespaces.OrderBy(t => t.Oid)))) ||
            request.Node.RequiredVolumes.Any(expected => !prepared.RequiredVolumes.Any(actualVolume =>
                actualVolume.VolumeId == expected.VolumeId && actualVolume.Roles.Order().SequenceEqual(expected.Roles.Order()) &&
                actualVolume.Tablespaces.OrderBy(t => t.Oid).SequenceEqual(expected.Tablespaces.OrderBy(t => t.Oid)))))
            throw new InvalidOperationException("Provider preparation does not exactly match the immutable request.");
    }

    private static void ValidateAcknowledgement(SnapshotPrepareResult prepared, SnapshotCreateAcknowledgement ack)
    {
        if (ack.RequestToken != prepared.RequestToken || ack.InputHash != prepared.InputHash ||
            ack.ProfileId != prepared.Request.ProfileId || ack.ClusterId != prepared.Request.Node.ClusterId ||
            ack.RunId != prepared.Request.RunId || ack.RequestId != prepared.Request.RequestId ||
            ack.CitusGroupId != prepared.Request.Node.CitusGroupId || ack.NodeId != prepared.Request.Node.NodeId ||
            ack.ConsistencyGroupId != prepared.Request.ConsistencyGroupId ||
            ack.ProviderInstanceId != prepared.Request.Node.ProviderInstanceId ||
            ack.Snapshots.Count != prepared.RequiredVolumes.Count ||
            ack.Snapshots.Select(x => x.VolumeId).ToHashSet(StringComparer.Ordinal)
                .SetEquals(prepared.RequiredVolumes.Select(x => x.VolumeId)) is false ||
            ack.Snapshots.Any(x => string.IsNullOrWhiteSpace(x.SnapshotId) || x.Status == SnapshotSetStatus.Error))
            throw new InvalidOperationException("Provider acknowledgement does not exactly cover the mandatory node volume set.");
    }

    private static void ValidateExactAcknowledgements(IReadOnlyList<SnapshotCreateAttempt> attempts,
        CoordinatedSnapshotPlanV1 plan)
    {
        if (attempts.Count != plan.Nodes.Count || attempts.Select(x => x.CitusGroupId).Distinct().Count() != plan.Nodes.Count)
            throw new InvalidOperationException("Snapshot acknowledgement group coverage is incomplete.");
        foreach (var attempt in attempts)
            ValidateAcknowledgement(ParsePrepared(attempt), ParseAcknowledgement(attempt));
    }

    private static void ValidateStatus(SnapshotCreateAcknowledgement ack, SnapshotStatusResult status)
    {
        if (status.Snapshots.Count != ack.Snapshots.Count || status.Snapshots.Select(x => x.SnapshotId)
                .ToHashSet(StringComparer.Ordinal).SetEquals(ack.Snapshots.Select(x => x.SnapshotId)) is false ||
            status.Snapshots.Any(x => !ack.Snapshots.Any(a => a.SnapshotId == x.SnapshotId && a.VolumeId == x.VolumeId)))
            throw new InvalidOperationException("Snapshot status does not exactly match the acknowledged set.");
    }

    private static string Sha(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    internal static string SafeCode(Exception exception) => exception switch
    {
        OperationCanceledException => "SNAPSHOT_CANCELLED",
        TimeoutException => "SNAPSHOT_TIMEOUT",
        SnapshotCreateUncertainException => "SNAPSHOT_CREATE_UNCERTAIN",
        SnapshotBlockOwnershipMismatchException => "SNAPSHOT_BLOCK_OWNERSHIP_MISMATCH",
        ManifestIntegrityException => "SNAPSHOT_MANIFEST_INTEGRITY_FAILED",
        DbUpdateConcurrencyException => "SNAPSHOT_STATE_CONFLICT",
        _ => "SNAPSHOT_ORCHESTRATION_FAILED"
    };
    private static Dictionary<string, JsonElement> Ext(object value) => JsonSerializer.SerializeToElement(value, JsonOptions)
        .EnumerateObject().ToDictionary(x => "x-" + char.ToLowerInvariant(x.Name[0]) + x.Name[1..], x => x.Value.Clone(), StringComparer.Ordinal);

    private sealed class SnapshotManifestProducer(IReadOnlyList<SnapshotMetadataArtifact> metadata,
        string path, byte[] bytes) : IBackupArtifactProducer
    {
        public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in metadata)
                yield return new(BackupArtifactKind.SnapshotMetadata, item.Path, item.Bytes.Length, item.Bytes.Length,
                    item.Sha256, item.Sha256, "application/json", true, null,
                    _ => ValueTask.FromResult<Stream>(new MemoryStream(item.Bytes, writable: false)), CommitLast: false);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            yield return new(BackupArtifactKind.ClusterManifest, path, bytes.Length, bytes.Length,
                hash, hash, "application/json", true, null,
                _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)), CommitLast: true);
            await Task.CompletedTask;
        }
    }

    private sealed record CreateOutcome(long AttemptId, SnapshotCreateAcknowledgement? Acknowledgement, Exception? Error);
    private sealed record SnapshotMetadataArtifact(string Path, byte[] Bytes, string Sha256);

    private sealed class ImmutableSnapshotArtifactStorage(IBackupStorageProvider inner,
        IReadOnlyList<SnapshotMetadataArtifact> artifacts) : IBackupStorageProvider
    {
        private readonly IReadOnlyDictionary<string, SnapshotMetadataArtifact> _artifacts = artifacts.ToDictionary(x => x.Path, StringComparer.Ordinal);
        public string ProviderType => inner.ProviderType;
        public async Task WriteAsync(string key, Stream content, long contentLength, string contentType, CancellationToken ct)
        {
            if (!_artifacts.TryGetValue(key, out var expected))
                throw new InvalidOperationException("Snapshot artifact path is outside the immutable commit set.");
            if (contentLength != expected.Bytes.Length)
                throw new ManifestIntegrityException("Snapshot artifact length changed before commit.");
            if (await inner.ExistsAsync(key, ct))
            {
                await using var existing = await inner.OpenReadAsync(key, ct);
                var hash = await ArtifactHashing.HashStreamAsync(existing, expected.Bytes.Length, ct);
                if (hash.Length != expected.Bytes.Length || hash.Sha256 != expected.Sha256)
                    throw new ManifestIntegrityException("Immutable snapshot artifact path already contains different bytes.");
                return;
            }
            await inner.WriteAsync(key, content, contentLength, contentType, ct);
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => inner.OpenReadAsync(key, ct);
        public Task<bool> ExistsAsync(string key, CancellationToken ct) => inner.ExistsAsync(key, ct);
        public Task DeleteAsync(string key, CancellationToken ct) => throw new NotSupportedException("Committed snapshot artifacts are immutable.");
        public Task TestConnectionAsync(CancellationToken ct) => inner.TestConnectionAsync(ct);
    }
}
