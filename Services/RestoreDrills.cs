using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using CitusManager.Services.Snapshots;
using QueueBackupAgentJobRequest = CitusManager.Contracts.QueueBackupAgentJobRequest;
using RestoreDrillCleanupAgentPayloadV1 = CitusManager.Contracts.RestoreDrillCleanupAgentPayloadV1;
using RestoreDrillCleanupAgentResultV1 = CitusManager.Contracts.RestoreDrillCleanupAgentResultV1;
using RestoreDrillCleanupAuthorizationV1 = CitusManager.Contracts.RestoreDrillCleanupAuthorizationV1;

namespace CitusManager.Services;

public sealed class RestoreDrillOptions
{
    public const string SectionName = "Backup:RestoreDrills";
    public bool Enabled { get; set; }
    public int PollSeconds { get; set; } = 60;
    public int LeaseMinutes { get; set; } = 30;
    public int MaximumCatchUpRuns { get; set; } = 1;
    public int MaximumProfilesPerSweep { get; set; } = 100;
}

public sealed record RestoreDrillEngineResult(Guid RestoreRunId, long? SourceDataSizeBytes,
    long? WalReplayBytes, int RestoreConcurrency, IReadOnlyDictionary<int, long?> PerNodeDurationMilliseconds,
    long? AllNodeBarrierMilliseconds, long? ValidationMilliseconds, string ValidationEvidenceSha256,
    IReadOnlyDictionary<string, string> MetricEvidenceCodes);

public interface IRestoreDrillEngine
{
    BackupEngine Engine { get; }
    Task<RestoreDrillEngineResult> RestoreAndValidateAsync(RestoreDrillRun run,
        RestoreDrillEnvironmentProfile profile, Func<CancellationToken, Task> markMutation,
        CancellationToken cancellationToken);
}

public interface IRestoreDrillCleanup
{
    Task<RestoreDrillCleanupResult> CleanupAsync(RestoreDrillRun run,
        IReadOnlyList<RestoreDrillResource> resources, CancellationToken cancellationToken);
}

public sealed record RestoreDrillCleanupResult(bool Complete, bool Uncertain, string? SafeErrorCode);

public sealed record RestoreDrillCleanupRequestV1(int SchemaVersion, Guid DrillRunId, Guid RestoreRunId,
    Guid BackupRunId, Guid SourceClusterId, Guid TargetClusterId, BackupEngine Engine, string EnginePlanSha256,
    string EnginePlanJson, string CleanupConfigurationProfileId,
    IReadOnlyList<RestoreDrillCleanupResourceV1> Resources, string InputSha256);
public sealed record RestoreDrillCleanupResourceV1(string ResourceType, string ProviderResourceId,
    string OwnershipToken, string IdempotencyToken);
public sealed record RestoreDrillCleanupReceiptV1(int SchemaVersion, string Adapter, string RequestId,
    string InputSha256, DateTimeOffset FencedAt);
public sealed record RestoreDrillCleanupReadbackV1(int SchemaVersion, string Adapter, string RequestId,
    string InputSha256, bool TargetsStopped, bool OwnedResourcesAbsent, bool Complete, bool Uncertain,
    string EvidenceCode, DateTimeOffset ObservedAt);
public sealed record RestoreDrillCleanupJournalV1(RestoreDrillCleanupRequestV1 Request,
    RestoreDrillCleanupReceiptV1 Receipt);

public interface IRestoreDrillEnvironmentCleanupAdapter
{
    /// <summary>Must fence exact target mappings and provider account/region encoded in EnginePlanJson.</summary>
    string Name { get; }
    Task ValidateConfigurationAsync(string configurationProfileId, BackupEngine engine,
        string enginePlanJson, CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException("Cleanup adapter configuration cannot be enabled."));
    Task<RestoreDrillCleanupReceiptV1> PrepareAsync(RestoreDrillCleanupRequestV1 request, CancellationToken cancellationToken);
    Task<RestoreDrillCleanupReadbackV1> ReadBackAsync(RestoreDrillCleanupReceiptV1 receipt, CancellationToken cancellationToken);
}

public sealed class AgentProviderV1RestoreDrillCleanupOptions
{
    public const string SectionName = "Backup:RestoreDrills:AgentProviderV1";
    public bool Enabled { get; set; }
    public int JobTimeoutMinutes { get; set; } = 30;
    public IReadOnlyList<string> AllowedConfigurationProfileIds { get; set; } = [];
}

/// <summary>Production cleanup boundary. Every mutation is an immutable, instance-bound agent job.</summary>
public sealed class AgentProviderV1RestoreDrillEnvironmentCleanupAdapter(
    ControlDbContext db, IBackupAgentProtocolService protocol, BackupAgentJobCompletionWaiter completion,
    ISnapshotRestoreStateStore snapshotStates, ISnapshotRestoreProviderFactory snapshotProviders,
    IRestoreAuthorizationKeyProvider authorizationKeys,
    IOptions<AgentProviderV1RestoreDrillCleanupOptions> configured, TimeProvider time)
    : IRestoreDrillEnvironmentCleanupAdapter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly AgentProviderV1RestoreDrillCleanupOptions options = configured.Value;
    public string Name => "AgentProviderV1";

    public async Task ValidateConfigurationAsync(string profileId, BackupEngine engine, string planJson, CancellationToken ct)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(profileId) ||
            !options.AllowedConfigurationProfileIds.Contains(profileId, StringComparer.Ordinal))
            throw new InvalidOperationException("AgentProviderV1 cleanup profile is disabled or not allowlisted.");
        foreach (var target in ParseTargets(engine, planJson))
        {
            var instance = await db.BackupAgentInstances.AsNoTracking().Include(x => x.Agent)
                .SingleOrDefaultAsync(x => x.AgentId == target.AgentId && x.InstanceId == target.InstanceId, ct);
            if (instance?.Agent?.IsRevoked != false || instance.DataDirectoryHash != target.DataDirectoryHash ||
                !BackupAgentProtocolRules.CanExecute(instance.CapabilitiesJson, BackupAgentOperation.RestoreDrillCleanup) ||
                !BackupAgentProtocolRules.CanExecute(instance.Agent.CapabilitiesJson, BackupAgentOperation.RestoreDrillCleanup))
                throw new InvalidOperationException("Exact cleanup target/capability preflight failed.");
        }
    }

    public async Task<RestoreDrillCleanupReceiptV1> PrepareAsync(RestoreDrillCleanupRequestV1 request, CancellationToken ct)
    {
        if (request.SchemaVersion != 1 || !RestoreDrillService.FixedHash(request.EnginePlanJson, request.EnginePlanSha256))
            throw new InvalidOperationException("Cleanup request binding is invalid.");
        await ValidateConfigurationAsync(request.CleanupConfigurationProfileId, request.Engine, request.EnginePlanJson, ct);
        return new(1, Name, $"agent-provider-v1:{request.DrillRunId:N}", request.InputSha256, time.GetUtcNow());
    }

    public async Task<RestoreDrillCleanupReadbackV1> ReadBackAsync(RestoreDrillCleanupReceiptV1 receipt, CancellationToken ct)
    {
        if (!receipt.RequestId.StartsWith("agent-provider-v1:", StringComparison.Ordinal) ||
            !Guid.TryParseExact(receipt.RequestId[18..], "N", out var drillId))
            throw new InvalidOperationException("Cleanup receipt is invalid.");
        var run = await db.RestoreDrillRuns.Include(x => x.Profile).SingleAsync(x => x.Id == drillId, ct);
        if (!RestoreDrillService.FixedHash(run.CleanupRequestJson!, run.CleanupRequestSha256))
            throw new InvalidOperationException("Cleanup journal binding is invalid.");
        var journal = JsonSerializer.Deserialize<RestoreDrillCleanupJournalV1>(run.CleanupRequestJson!, Json)!;
        if (journal.Request.InputSha256 != receipt.InputSha256 || journal.Request.RestoreRunId != run.RestoreRunId)
            throw new InvalidOperationException("Cleanup journal does not match receipt.");
        if (run.Profile?.IsEnabled != true || run.Profile.AcknowledgedAt is null || run.Profile.AcknowledgedBy is null ||
            run.Profile.ProfileVersion != run.ProfileVersion)
            throw new InvalidOperationException("Cleanup authorization requires the acknowledged enabled frozen profile.");
        await ValidateConfigurationAsync(journal.Request.CleanupConfigurationProfileId, journal.Request.Engine,
            journal.Request.EnginePlanJson, ct);
        var stopped = true;
        foreach (var target in ParseTargets(journal.Request.Engine, journal.Request.EnginePlanJson))
            stopped &= await CleanupTargetAsync(journal.Request, target, ct);
        // Provider resources are never declared absent by the agent. Snapshot clones require a provider cleanup adapter.
        var resourcesAbsent = journal.Request.Engine == BackupEngine.PhysicalPitr
            ? journal.Request.Resources.Count == 0
            : await CleanupSnapshotResourcesAsync(journal.Request, ct);
        var complete = stopped && resourcesAbsent;
        return new(1, Name, receipt.RequestId, receipt.InputSha256, stopped, resourcesAbsent, complete, !complete,
            complete ? "AGENT_PROVIDER_V1_TARGETS_STOPPED_AND_RESET" : "AGENT_PROVIDER_V1_PROVIDER_CLEANUP_REQUIRED", time.GetUtcNow());
    }

    private async Task<bool> CleanupSnapshotResourcesAsync(RestoreDrillCleanupRequestV1 request, CancellationToken ct)
    {
        var state = await snapshotStates.ReadAsync(request.RestoreRunId, ct);
        var frozen = JsonSerializer.Deserialize<SnapshotRestoreDrillPlanV1>(request.EnginePlanJson, Json)
            ?? throw new InvalidOperationException("Frozen snapshot cleanup plan is invalid.");
        if (state.Plan.RequestId != request.DrillRunId || state.Plan.RestoreRunId != request.RestoreRunId ||
            state.Plan.BackupRunId != request.BackupRunId || state.Plan.SourceClusterId != request.SourceClusterId ||
            state.Plan.TargetClusterId != request.TargetClusterId ||
            state.Plan.ProviderProfileId != frozen.ProviderProfileId || state.Plan.Targets.Count != frozen.Targets.Count ||
            state.Plan.Targets.Zip(frozen.Targets).Any(pair => pair.First.CitusGroupId != pair.Second.CitusGroupId ||
                pair.First.TargetAgentId != pair.Second.TargetAgentId ||
                pair.First.TargetAgentInstanceId != pair.Second.TargetAgentInstanceId ||
                pair.First.TargetInstanceId != pair.Second.TargetInstanceId ||
                pair.First.Volumes.Count != pair.Second.Volumes.Count || pair.First.Volumes.Zip(pair.Second.Volumes).Any(volume =>
                    volume.First.SnapshotId != volume.Second.SnapshotId || volume.First.SourceVolumeId != volume.Second.SourceVolumeId ||
                    volume.First.TargetDeviceName != volume.Second.TargetDeviceName)))
            throw new InvalidOperationException("Snapshot cleanup restore plan binding is invalid.");
        var provider = snapshotProviders.GetRequired(state.Plan.Provider);
        foreach (var target in state.Plan.Targets)
            foreach (var volume in target.Volumes)
            {
                var cloneRequest = SnapshotRestoreRules.CloneRequest(state.Plan, target, volume);
                var resource = request.Resources.SingleOrDefault(x => x.OwnershipToken == cloneRequest.InputHash);
                if (resource is not null && resource.IdempotencyToken != cloneRequest.ClientToken)
                    throw new InvalidOperationException("Snapshot cleanup resource ownership binding is invalid.");
                var volumeId = resource?.ProviderResourceId.StartsWith("input:", StringComparison.Ordinal) == true
                    ? null : resource?.ProviderResourceId;
                if (!await provider.CleanupCloneAsync(cloneRequest, volumeId, ct)) return false;
            }
        return true;
    }

    private async Task<bool> CleanupTargetAsync(RestoreDrillCleanupRequestV1 request, CleanupTarget target, CancellationToken ct)
    {
        var instance = await db.BackupAgentInstances.AsNoTracking()
            .SingleAsync(x => x.AgentId == target.AgentId && x.InstanceId == target.InstanceId, ct);
        var unsigned = new RestoreDrillCleanupAgentPayloadV1(1, request.DrillRunId, request.RestoreRunId,
            request.EnginePlanSha256, target.AgentId, target.InstanceId, target.ServiceId,
            target.DataDirectoryHash, true, request.Engine == BackupEngine.CoordinatedSnapshot, null!);
        var payload = unsigned with { Authorization = Sign(unsigned) };
        var element = JsonSerializer.SerializeToElement(payload, Json);
        var key = $"drill-cleanup:{request.DrillRunId:N}:{target.AgentId:N}:{instance.Id}";
        var existing = await db.BackupAgentJobs.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct);
        var jobId = existing?.Id ?? await protocol.QueueAsync(new(target.AgentId, instance.Id,
            BackupAgentOperation.RestoreDrillCleanup, 1, element, key,
            Math.Clamp(options.JobTimeoutMinutes, 5, 120)), ct);
        var job = await completion.WaitAsync(jobId, token => db.BackupAgentJobs.AsNoTracking()
            .SingleAsync(x => x.Id == jobId, token), TimeSpan.FromMinutes(Math.Clamp(options.JobTimeoutMinutes, 5, 120)), ct);
        if (job.Status != NodeOperationStatus.Succeeded || job.ResultJson is null) return false;
        var result = JsonSerializer.Deserialize<RestoreDrillCleanupAgentResultV1>(job.ResultJson, Json);
        return result is not null && result.DrillRunId == request.DrillRunId && result.RestoreRunId == request.RestoreRunId &&
            result.PlanHash == request.EnginePlanSha256 && result.TargetAgentId == target.AgentId &&
            result.AgentInstanceId == target.InstanceId && result.ServiceId == target.ServiceId &&
            result.DataDirectoryHash == target.DataDirectoryHash && result.ServiceStopped && result.DataReset &&
            (request.Engine != BackupEngine.CoordinatedSnapshot || result.StorageUnmounted);
    }

    private RestoreDrillCleanupAuthorizationV1 Sign(RestoreDrillCleanupAgentPayloadV1 payload)
    {
        var signing = authorizationKeys.Open(); using var signingKey = signing.PrivateKey;
        var now = time.GetUtcNow(); var expires = now.AddMinutes(Math.Clamp(options.JobTimeoutMinutes, 5, 15));
        var tokenId = $"{signing.KeyId}.v{signing.Version}.{Guid.NewGuid():N}";
        var digest = CleanupBindingDigest(payload); const string purpose = "restore-drill-cleanup";
        var canonical = string.Join('|', 1, tokenId, purpose, BackupAgentOperation.RestoreDrillCleanup,
            digest, now.ToUniversalTime().ToString("O"), expires.ToUniversalTime().ToString("O"));
        return new(1, tokenId, purpose, BackupAgentOperation.RestoreDrillCleanup.ToString(), digest, now, expires,
            Convert.ToBase64String(signingKey.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)));
    }

    internal static string CleanupBindingDigest(RestoreDrillCleanupAgentPayloadV1 p) => RestoreDrillService.Hash(string.Join('|',
        1, "restore-drill-cleanup", p.DrillRunId.ToString("D"), p.RestoreRunId.ToString("D"), p.PlanHash,
        p.TargetAgentId.ToString("D"), p.AgentInstanceId, p.ServiceId, p.ExpectedDataDirectoryHash,
        p.ResetDataDirectory, p.UnmountSnapshotStorage));

    private static IReadOnlyList<CleanupTarget> ParseTargets(BackupEngine engine, string json)
    {
        if (engine == BackupEngine.PhysicalPitr)
            return (JsonSerializer.Deserialize<PhysicalRestoreDrillPlanV1>(json, Json)?.Mappings ?? [])
                .Select(x => new CleanupTarget(x.TargetAgentId, x.TargetInstanceId, x.TargetServiceId, x.ExpectedDataDirectoryHash)).ToArray();
        return (JsonSerializer.Deserialize<SnapshotRestoreDrillPlanV1>(json, Json)?.Targets ?? [])
            .Select(x => new CleanupTarget(x.TargetAgentId, x.TargetAgentInstanceId, x.TargetInstanceId, x.ExpectedTargetIdentityHash)).ToArray();
    }
    private sealed record CleanupTarget(Guid AgentId, string InstanceId, string ServiceId, string DataDirectoryHash);
}

public interface IRestoreDrillEnvironmentCleanupAdapterFactory
{
    IRestoreDrillEnvironmentCleanupAdapter GetRequired(string name);
}

public sealed class RestoreDrillEnvironmentCleanupAdapterFactory(IEnumerable<IRestoreDrillEnvironmentCleanupAdapter> adapters)
    : IRestoreDrillEnvironmentCleanupAdapterFactory
{
    private readonly IReadOnlyDictionary<string, IRestoreDrillEnvironmentCleanupAdapter> values =
        adapters.ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
    public IRestoreDrillEnvironmentCleanupAdapter GetRequired(string name) =>
        values.TryGetValue(name, out var adapter) ? adapter : throw new InvalidOperationException("Cleanup adapter is unavailable.");
}

public sealed record RestoreDrillReportV1(int SchemaVersion, Guid DrillRunId, Guid ProfileId,
    int ProfileVersion, Guid BackupRunId, Guid? RecoveryPointId, string ManifestSha256,
    string TopologyFingerprint, string BackupType, long? SourceDataSizeBytes, int NodeCount,
    long BaseBackupAgeSeconds, long? WalReplayBytes, int RestoreConcurrency,
    IReadOnlyDictionary<int, long?> PerNodeRestoreDurationMilliseconds,
    long? AllNodeBarrierMilliseconds, long? ValidationMilliseconds, long EndToEndRtoMilliseconds,
    string ValidationEvidenceSha256, IReadOnlyDictionary<string, string> MetricEvidenceCodes,
    DateTimeOffset StartedAt, DateTimeOffset CompletedAt, string Result);

public interface IRestoreDrillService
{
    Task<int> ScheduleDueAsync(CancellationToken cancellationToken);
    Task ExecuteAsync(Guid runId, CancellationToken cancellationToken);
    Task ReconcileStalenessAsync(CancellationToken cancellationToken);
}

public sealed class RestoreDrillService(ControlDbContext db, IEnumerable<IRestoreDrillEngine> engines,
    IRestoreDrillCleanup cleanup, IOptions<RestoreDrillOptions> configured, TimeProvider time,
    IRecoveryFeatureGate featureGate, IServiceScopeFactory? scopeFactory = null) : IRestoreDrillService
{
    internal const string CodeDisabled = "BR0801_DISABLED";
    internal const string CodePreflight = "BR0801_PREFLIGHT";
    internal const string CodeEngine = "BR0801_ENGINE_FAILED";
    internal const string CodeCancelledAfterMutation = "BR0801_CANCELLED_AFTER_MUTATION";
    internal const string CodeCleanup = "BR0801_CLEANUP_FAILED";
    internal const string CodeCleanupUncertain = "BR0801_CLEANUP_UNCERTAIN";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly RestoreDrillOptions options = configured.Value;
    private readonly IReadOnlyDictionary<BackupEngine, IRestoreDrillEngine> drivers = engines.ToDictionary(x => x.Engine);

    public async Task<int> ScheduleDueAsync(CancellationToken ct)
    {
        if (!options.Enabled) return 0;
        var now = time.GetUtcNow();
        var limit = Math.Clamp(options.MaximumProfilesPerSweep, 1, 1_000);
        var due = await db.RestoreDrillEnvironmentProfiles
            .Where(x => x.IsEnabled && x.NetworkIsolated && x.AcknowledgedAt != null && x.AcknowledgedBy != null &&
                        x.SourceClusterId != x.TargetClusterId && x.NextRunAt != null && x.NextRunAt <= now)
            .OrderBy(x => x.NextRunAt).ThenBy(x => x.Id).Take(limit).ToListAsync(ct);
        var scheduled = 0;
        foreach (var profile in due)
        {
            var slot = profile.NextRunAt!.Value;
            var overlap = await db.RestoreDrillRuns.AnyAsync(x => x.ProfileId == profile.Id &&
                (x.Status == RestoreDrillStatus.Queued || x.Status == RestoreDrillStatus.Running ||
                 x.Status == RestoreDrillStatus.CleaningUp), ct);
            if (!overlap)
            {
                await featureGate.EnsureNewWorkAllowedAsync(profile.Engine, profile.SourceClusterId, ct);
                await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
                EnsureProfile(profile);
                db.RestoreDrillRuns.Add(new RestoreDrillRun
                {
                    ProfileId = profile.Id,
                    ProfileVersion = profile.ProfileVersion,
                    SourceClusterId = profile.SourceClusterId,
                    TargetClusterId = profile.TargetClusterId,
                    Engine = profile.Engine,
                    BackupRunId = profile.BackupRunId,
                    RecoveryPointId = profile.RecoveryPointId,
                    ManifestSha256 = profile.ManifestSha256.ToLowerInvariant(),
                    TopologyFingerprint = profile.TopologyFingerprint.ToLowerInvariant(),
                    EnginePlanJson = profile.EnginePlanJson,
                    EnginePlanSha256 = Hash(profile.EnginePlanJson),
                    CleanupAdapter = profile.CleanupAdapter,
                    CleanupConfigurationProfileId = profile.CleanupConfigurationProfileId,
                    ScheduledFor = slot,
                    CreatedAt = now
                });
                scheduled++;
            }
            profile.LastScheduledAt = slot;
            profile.NextRunAt = BackupScheduleCalculator.CalculateNext(Schedule(profile), now, slot);
            profile.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return scheduled;
    }

    public async Task ExecuteAsync(Guid id, CancellationToken ct)
    {
        var pending = await db.RestoreDrillRuns.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new { x.Status, x.Engine, x.SourceClusterId }).SingleOrDefaultAsync(ct);
        if (pending?.Status == RestoreDrillStatus.Queued)
        {
            await featureGate.EnsureNewWorkAllowedAsync(pending.Engine, pending.SourceClusterId, ct);
            await featureGate.EnsureAgentsNewWorkAllowedAsync(ct);
        }
        var owner = $"drill-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var now = time.GetUtcNow();
        var leaseUntil = now.AddMinutes(Math.Clamp(options.LeaseMinutes, 5, 240));
        if (!await ClaimAsync(id, owner, now, leaseUntil, ct)) return;
        using var leaseLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var leaseLost = 0;
        var heartbeat = scopeFactory is null ? Task.CompletedTask : RenewLeaseAsync(id, owner, () =>
        { Interlocked.Exchange(ref leaseLost, 1); leaseLifetime.Cancel(); }, leaseLifetime.Token);
        var workCt = leaseLifetime.Token;
        try
        {
            var run = await db.RestoreDrillRuns.Include(x => x.Profile).SingleAsync(x => x.Id == id, workCt);
            var profile = run.Profile ?? throw new InvalidOperationException();
            var cleanupOnly = run.CurrentPhase is "RestoreSucceeded" or "RestoreTerminalPendingCleanup" or "Cleanup";
            if (!cleanupOnly)
            {
                try
                {
                    EnsureFrozen(run, profile, true);
                    await EnsureEvidenceAsync(run, workCt);
                    if (!drivers.TryGetValue(run.Engine, out var engine)) throw new InvalidOperationException();
                    var result = await engine.RestoreAndValidateAsync(run, profile, async token =>
                    {
                        if (run.MutationStarted) return;
                        run.MutationStarted = true; run.HeartbeatAt = time.GetUtcNow(); run.Version++;
                        await db.SaveChangesAsync(token);
                    }, workCt);
                    if (!IsHash(result.ValidationEvidenceSha256)) throw new InvalidOperationException();
                    run.RestoreRunId = result.RestoreRunId; run.ValidationPassed = true;
                    run.EngineResultJson = JsonSerializer.Serialize(result, Json);
                    run.EngineResultSha256 = Hash(run.EngineResultJson);
                    run.CurrentPhase = "RestoreSucceeded"; run.HeartbeatAt = time.GetUtcNow(); run.Version++;
                    await db.SaveChangesAsync(workCt);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref leaseLost) == 1) { throw; }
                catch (OperationCanceledException)
                {
                    run.PendingCancellation = true;
                    run.PendingFailureCode = run.MutationStarted ? CodeCancelledAfterMutation : "BR0801_CANCELLED";
                    run.CurrentPhase = "RestoreTerminalPendingCleanup"; run.Version++;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                catch
                {
                    run.PendingFailureCode = CodeEngine; run.CurrentPhase = "RestoreTerminalPendingCleanup"; run.Version++;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }

            var cleanupResult = await CleanupAsync(id, owner);
            await FinalizeAsync(id, cleanupResult);
        }
        finally
        {
            leaseLifetime.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }
    }

    private async Task<bool> ClaimAsync(Guid id, string owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        if (db.Database.ProviderName?.Contains("InMemory", StringComparison.Ordinal) == true)
        {
            var row = await db.RestoreDrillRuns.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (row is null || row.Status is not (RestoreDrillStatus.Queued or RestoreDrillStatus.Running or RestoreDrillStatus.CleaningUp) ||
                row.LeaseExpiresAt >= now) return false;
            row.Status = row.Status == RestoreDrillStatus.CleaningUp ? RestoreDrillStatus.CleaningUp : RestoreDrillStatus.Running;
            row.CurrentPhase = row.CurrentPhase == "Queued" ? "RestoreAndValidate" : row.CurrentPhase;
            row.LeaseOwner = owner; row.LeaseExpiresAt = leaseUntil; row.StartedAt ??= now; row.HeartbeatAt = now; row.Version++;
            await db.SaveChangesAsync(ct); return true;
        }
        var changed = await db.RestoreDrillRuns.Where(x => x.Id == id &&
                (x.Status == RestoreDrillStatus.Queued || x.Status == RestoreDrillStatus.Running || x.Status == RestoreDrillStatus.CleaningUp) &&
                (x.LeaseExpiresAt == null || x.LeaseExpiresAt < now))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, x => x.Status == RestoreDrillStatus.CleaningUp ?
                    RestoreDrillStatus.CleaningUp : RestoreDrillStatus.Running)
                .SetProperty(x => x.CurrentPhase, x => x.CurrentPhase == "Queued" ? "RestoreAndValidate" : x.CurrentPhase)
                .SetProperty(x => x.LeaseOwner, owner).SetProperty(x => x.LeaseExpiresAt, leaseUntil)
                .SetProperty(x => x.StartedAt, x => x.StartedAt ?? now).SetProperty(x => x.HeartbeatAt, now)
                .SetProperty(x => x.Version, x => x.Version + 1), ct);
        if (changed != 1) return false;
        db.ChangeTracker.Clear(); return true;
    }

    private async Task RenewLeaseAsync(Guid id, string owner, Action leaseLost, CancellationToken ct)
    {
        var period = TimeSpan.FromMinutes(Math.Max(1, Math.Clamp(options.LeaseMinutes, 5, 240) / 3d));
        using var timer = new PeriodicTimer(period, time);
        while (await timer.WaitForNextTickAsync(ct))
        {
            await using var scope = scopeFactory!.CreateAsyncScope();
            var scoped = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var changed = await scoped.RestoreDrillRuns.Where(x => x.Id == id && x.LeaseOwner == owner &&
                    (x.Status == RestoreDrillStatus.Running || x.Status == RestoreDrillStatus.CleaningUp))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.HeartbeatAt, time.GetUtcNow())
                    .SetProperty(x => x.LeaseExpiresAt, time.GetUtcNow().AddMinutes(Math.Clamp(options.LeaseMinutes, 5, 240))), ct);
            if (changed != 1) { leaseLost(); throw new OperationCanceledException("Restore drill lease ownership was lost.", ct); }
        }
    }

    public async Task ReconcileStalenessAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var profiles = await db.RestoreDrillEnvironmentProfiles.AsNoTracking().Where(x => x.IsEnabled).ToListAsync(ct);
        foreach (var profile in profiles)
        {
            var cutoff = now.AddDays(-Math.Clamp(profile.MaxEvidenceAgeDays, 1, 3650));
            var points = await db.ClusterRecoveryPoints.Where(x => x.ClusterId == profile.SourceClusterId &&
                x.Restorability == BackupRestorability.RestoreDrillPassed && x.LastRestoreDrillAt < cutoff).ToListAsync(ct);
            foreach (var point in points) point.Restorability = BackupRestorability.RecoverySetValidated;
            foreach (var backupId in points.Select(x => x.BackupRunId).Distinct())
            {
                var hasFresh = await db.ClusterRecoveryPoints.AnyAsync(x => x.BackupRunId == backupId &&
                    x.Restorability == BackupRestorability.RestoreDrillPassed && x.LastRestoreDrillAt >= cutoff, ct);
                if (!hasFresh)
                {
                    var backup = await db.BackupRuns.SingleAsync(x => x.Id == backupId, ct);
                    if (backup.Restorability == BackupRestorability.RestoreDrillPassed)
                        backup.Restorability = BackupRestorability.RecoverySetValidated;
                }
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<RestoreDrillCleanupResult> CleanupAsync(Guid id, string owner)
    {
        var run = await db.RestoreDrillRuns.Include(x => x.Resources).SingleAsync(x => x.Id == id, CancellationToken.None);
        run.Status = RestoreDrillStatus.CleaningUp; run.CleanupStatus = RestoreDrillCleanupStatus.Running;
        run.CurrentPhase = "Cleanup"; run.LeaseOwner = owner; run.Version++; await db.SaveChangesAsync(CancellationToken.None);
        RestoreDrillCleanupResult outcome;
        try { outcome = await cleanup.CleanupAsync(run, run.Resources, CancellationToken.None); }
        catch { outcome = new(false, true, CodeCleanupUncertain); }
        run.CleanupStatus = outcome.Complete ? RestoreDrillCleanupStatus.Succeeded : RestoreDrillCleanupStatus.RecoveryRequired;
        run.Version++;
        await db.SaveChangesAsync(CancellationToken.None); return outcome;
    }

    private async Task FinalizeAsync(Guid id, RestoreDrillCleanupResult cleanupResult)
    {
        var final = await db.RestoreDrillRuns.SingleAsync(x => x.Id == id, CancellationToken.None);
        var completed = time.GetUtcNow();
        if (!cleanupResult.Complete)
        {
            final.Status = RestoreDrillStatus.RecoveryRequired;
            final.SafeErrorCode = cleanupResult.Uncertain ? CodeCleanupUncertain : CodeCleanup;
        }
        else if (final.PendingFailureCode is not null)
        {
            final.Status = final.PendingCancellation && !final.MutationStarted ? RestoreDrillStatus.Cancelled :
                final.MutationStarted ? RestoreDrillStatus.RecoveryRequired : RestoreDrillStatus.Failed;
            final.SafeErrorCode = final.PendingFailureCode;
        }
        else if (final.ValidationPassed && final.EngineResultJson is not null &&
                 Fixed(Hash(final.EngineResultJson), final.EngineResultSha256 ?? string.Empty) &&
                 final.CleanupEvidenceJson is not null && FixedHash(final.CleanupEvidenceJson, final.CleanupEvidenceSha256))
        {
            try
            {
                var result = JsonSerializer.Deserialize<RestoreDrillEngineResult>(final.EngineResultJson, Json)
                    ?? throw new InvalidOperationException();
                if (result.RestoreRunId != final.RestoreRunId || !IsHash(result.ValidationEvidenceSha256))
                    throw new InvalidOperationException();
                final.Status = RestoreDrillStatus.Succeeded; final.CurrentPhase = "Completed";
                var started = final.StartedAt!.Value;
                var pointCreated = await db.ClusterRecoveryPoints.Where(x => x.Id == final.RecoveryPointId)
                    .Select(x => (DateTimeOffset?)x.CreatedAt).SingleOrDefaultAsync(CancellationToken.None);
                var report = new RestoreDrillReportV1(1, final.Id, final.ProfileId, final.ProfileVersion,
                    final.BackupRunId, final.RecoveryPointId, final.ManifestSha256, final.TopologyFingerprint,
                    final.Engine.ToString(), result.SourceDataSizeBytes, result.PerNodeDurationMilliseconds.Count,
                    Math.Max(0, (long)(started - (pointCreated ?? started)).TotalSeconds), result.WalReplayBytes,
                    result.RestoreConcurrency, result.PerNodeDurationMilliseconds, result.AllNodeBarrierMilliseconds,
                    result.ValidationMilliseconds, Math.Max(0, (long)(completed - started).TotalMilliseconds),
                    result.ValidationEvidenceSha256, result.MetricEvidenceCodes, started, completed, "Succeeded");
                final.ReportJson = JsonSerializer.Serialize(report, Json); final.ReportSha256 = Hash(final.ReportJson);
                await PromoteAsync(final, completed);
            }
            catch
            {
                final.Status = RestoreDrillStatus.RecoveryRequired; final.CurrentPhase = "EvidenceDrift";
                final.SafeErrorCode = CodePreflight; final.ReportJson = null; final.ReportSha256 = null;
            }
        }
        else
        {
            final.Status = RestoreDrillStatus.RecoveryRequired; final.SafeErrorCode = CodePreflight;
        }
        final.CompletedAt = completed; final.HeartbeatAt = completed; final.LeaseOwner = null; final.LeaseExpiresAt = null;
        final.Version++; await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task PromoteAsync(RestoreDrillRun run, DateTimeOffset completed)
    {
        var point = run.RecoveryPointId is null ? null : await db.ClusterRecoveryPoints.SingleOrDefaultAsync(
            x => x.Id == run.RecoveryPointId && x.ClusterId == run.SourceClusterId &&
                 x.BackupRunId == run.BackupRunId && x.TopologyFingerprint == run.TopologyFingerprint,
            CancellationToken.None);
        if (point is null || !Hash(point.ManifestJson).Equals(run.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Drill evidence no longer matches the exact recovery point.");
        point.Restorability = BackupRestorability.RestoreDrillPassed; point.LastRestoreDrillAt = completed;
        point.LastRestoreDrillRunId = run.Id; point.LastRestoreDrillReportSha256 = run.ReportSha256;
        var backup = await db.BackupRuns.SingleAsync(x => x.Id == run.BackupRunId, CancellationToken.None);
        backup.Restorability = BackupRestorability.RestoreDrillPassed;
        backup.LastRestoreDrillAt = completed; backup.LastRestoreDrillRunId = run.Id;
        backup.LastRestoreDrillReportSha256 = run.ReportSha256;
    }

    private async Task EnsureEvidenceAsync(RestoreDrillRun run, CancellationToken ct)
    {
        var point = await db.ClusterRecoveryPoints.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == run.RecoveryPointId && x.ClusterId == run.SourceClusterId && x.BackupRunId == run.BackupRunId &&
            x.Engine == run.Engine && x.TopologyFingerprint == run.TopologyFingerprint, ct);
        var backup = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == run.BackupRunId &&
            x.ClusterId == run.SourceClusterId && x.Engine == run.Engine && x.Status == BackupRunStatus.Succeeded, ct);
        if (point is null || backup is null || !Fixed(Hash(point.ManifestJson), run.ManifestSha256) ||
            point.Restorability is not (BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed))
            throw new InvalidOperationException();
    }

    private static void EnsureFrozen(RestoreDrillRun run, RestoreDrillEnvironmentProfile profile, bool requireActiveProfile)
    {
        if (requireActiveProfile) EnsureProfile(profile);
        if (run.ProfileId != profile.Id || run.ProfileVersion != profile.ProfileVersion || run.SourceClusterId != profile.SourceClusterId ||
            run.TargetClusterId != profile.TargetClusterId || run.Engine != profile.Engine ||
            run.BackupRunId != profile.BackupRunId || run.RecoveryPointId != profile.RecoveryPointId ||
            !Fixed(run.ManifestSha256, profile.ManifestSha256) || !Fixed(run.TopologyFingerprint, profile.TopologyFingerprint) ||
            !Fixed(run.EnginePlanSha256, Hash(run.EnginePlanJson)) || string.IsNullOrWhiteSpace(run.CleanupAdapter) ||
            string.IsNullOrWhiteSpace(run.CleanupConfigurationProfileId))
            throw new InvalidOperationException();
    }
    private static void EnsureProfile(RestoreDrillEnvironmentProfile p)
    {
        if (!p.IsEnabled || !p.NetworkIsolated || p.AcknowledgedAt is null || p.AcknowledgedBy is null ||
            p.SourceClusterId == Guid.Empty || p.TargetClusterId == Guid.Empty || p.SourceClusterId == p.TargetClusterId ||
            p.BackupRunId == Guid.Empty || p.RecoveryPointId is null || !IsHash(p.ManifestSha256) ||
            !IsHash(p.TopologyFingerprint) || p.Engine == BackupEngine.LogicalPortable ||
            string.IsNullOrWhiteSpace(p.CleanupAdapter) || string.IsNullOrWhiteSpace(p.CleanupConfigurationProfileId))
            throw new InvalidOperationException();
        ValidatePlan(p.EnginePlanJson);
    }
    internal static void ValidatePlan(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1_048_576) throw new InvalidOperationException();
        using var document = JsonDocument.Parse(value);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException();
        var stack = new Stack<JsonElement>(); stack.Push(document.RootElement);
        while (stack.TryPop(out var element))
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
                    if (new[] { "password", "secret", "privatekey", "accesskey", "connectionstring" }
                        .Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException();
                    stack.Push(property.Value);
                }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var child in element.EnumerateArray()) stack.Push(child);
        }
    }
    private static BackupSchedule Schedule(RestoreDrillEnvironmentProfile p) => new(p.ScheduleUnit, p.ScheduleInterval,
        p.MinuteOfHour, p.RunAtLocalTime, p.RunOnDayOfWeek, p.RunOnDayOfMonth, p.TimeZoneId);
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static bool FixedHash(string value, string? expected) => expected is not null && Fixed(Hash(value), expected);
    private static bool IsHash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Fixed(string a, string b) => IsHash(a) && IsHash(b) && CryptographicOperations.FixedTimeEquals(
        Encoding.ASCII.GetBytes(a.ToUpperInvariant()), Encoding.ASCII.GetBytes(b.ToUpperInvariant()));
}

public sealed class RestoreDrillSchedulerWorker(IServiceScopeFactory scopes, IOptions<RestoreDrillOptions> configured,
    TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Clamp(configured.Value.PollSeconds, 10, 3600));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope(); var service = scope.ServiceProvider.GetRequiredService<IRestoreDrillService>();
                await service.ScheduleDueAsync(stoppingToken); await service.ReconcileStalenessAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { }
            await Task.Delay(delay, time, stoppingToken);
        }
    }
}

public sealed class RestoreDrillRunWorker(IServiceScopeFactory scopes, IOptions<RestoreDrillOptions> configured,
    TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Clamp(configured.Value.PollSeconds, 10, 3600));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                var now = time.GetUtcNow();
                var id = await db.RestoreDrillRuns.Where(x =>
                        (x.Status == RestoreDrillStatus.Queued || x.Status == RestoreDrillStatus.Running ||
                         x.Status == RestoreDrillStatus.CleaningUp) &&
                        (x.LeaseExpiresAt == null || x.LeaseExpiresAt < now))
                    .OrderBy(x => x.ScheduledFor).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(stoppingToken);
                if (id is not null) await scope.ServiceProvider.GetRequiredService<IRestoreDrillService>()
                    .ExecuteAsync(id.Value, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { }
            await Task.Delay(delay, time, stoppingToken);
        }
    }
}

public sealed class TypedRestoreDrillCleanup(ControlDbContext db,
    IRestoreDrillEnvironmentCleanupAdapterFactory adapters) : IRestoreDrillCleanup
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<RestoreDrillCleanupResult> CleanupAsync(RestoreDrillRun run,
        IReadOnlyList<RestoreDrillResource> resources, CancellationToken ct)
    {
        if (run.RestoreRunId is null || !RestoreDrillService.FixedHash(run.EnginePlanJson, run.EnginePlanSha256) ||
            resources.Any(x => string.IsNullOrWhiteSpace(x.OwnershipToken) ||
            string.IsNullOrWhiteSpace(x.IdempotencyToken))) return new(false, true, RestoreDrillService.CodeCleanupUncertain);
        var adapter = adapters.GetRequired(run.CleanupAdapter);
        RestoreDrillCleanupJournalV1 journal;
        if (run.CleanupRequestJson is null)
        {
            var values = resources.OrderBy(x => x.ResourceType).ThenBy(x => x.ProviderResourceId)
                .Select(x => new RestoreDrillCleanupResourceV1(x.ResourceType, x.ProviderResourceId,
                    x.OwnershipToken, x.IdempotencyToken)).ToArray();
            var preimage = JsonSerializer.Serialize(new
            {
                run.Id,
                restoreRunId = run.RestoreRunId.Value,
                run.SourceClusterId,
                run.TargetClusterId,
                run.Engine,
                run.EnginePlanSha256,
                run.EnginePlanJson,
                run.CleanupConfigurationProfileId,
                Resources = values
            }, Json);
            var request = new RestoreDrillCleanupRequestV1(1, run.Id, run.RestoreRunId.Value, run.BackupRunId,
                run.SourceClusterId, run.TargetClusterId, run.Engine, run.EnginePlanSha256,
                run.EnginePlanJson, run.CleanupConfigurationProfileId, values, RestoreDrillService.Hash(preimage));
            var receipt = await adapter.PrepareAsync(request, ct);
            Validate(receipt, adapter.Name, request.InputSha256);
            journal = new(request, receipt);
            run.CleanupRequestJson = JsonSerializer.Serialize(journal, Json);
            run.CleanupRequestSha256 = RestoreDrillService.Hash(run.CleanupRequestJson);
            run.Version++; await db.SaveChangesAsync(ct);
        }
        else
        {
            if (!RestoreDrillService.FixedHash(run.CleanupRequestJson, run.CleanupRequestSha256))
                return new(false, true, RestoreDrillService.CodeCleanupUncertain);
            journal = JsonSerializer.Deserialize<RestoreDrillCleanupJournalV1>(run.CleanupRequestJson, Json)!;
            Validate(journal.Receipt, adapter.Name, journal.Request.InputSha256);
        }
        var evidence = await adapter.ReadBackAsync(journal.Receipt, ct);
        if (evidence.Adapter != adapter.Name || evidence.RequestId != journal.Receipt.RequestId ||
            evidence.InputSha256 != journal.Request.InputSha256 || evidence.SchemaVersion != 1)
            return new(false, true, RestoreDrillService.CodeCleanupUncertain);
        run.CleanupEvidenceJson = JsonSerializer.Serialize(evidence, Json);
        run.CleanupEvidenceSha256 = RestoreDrillService.Hash(run.CleanupEvidenceJson);
        foreach (var resource in resources) resource.DeleteConfirmed = evidence.OwnedResourcesAbsent;
        run.Version++; await db.SaveChangesAsync(ct);
        return evidence.Complete && evidence.TargetsStopped && evidence.OwnedResourcesAbsent && !evidence.Uncertain
            ? new(true, false, null) : new(false, evidence.Uncertain, RestoreDrillService.CodeCleanupUncertain);
    }
    private static void Validate(RestoreDrillCleanupReceiptV1 value, string adapter, string input)
    {
        if (value.SchemaVersion != 1 || value.Adapter != adapter || value.InputSha256 != input ||
            string.IsNullOrWhiteSpace(value.RequestId)) throw new InvalidOperationException("Cleanup receipt binding is invalid.");
    }
}

public sealed class DisabledRestoreDrillEnvironmentCleanupAdapter(TimeProvider time) : IRestoreDrillEnvironmentCleanupAdapter
{
    public string Name => "Disabled";
    public Task<RestoreDrillCleanupReceiptV1> PrepareAsync(RestoreDrillCleanupRequestV1 request, CancellationToken ct) =>
        Task.FromResult(new RestoreDrillCleanupReceiptV1(1, Name, $"disabled:{request.DrillRunId:N}",
            request.InputSha256, time.GetUtcNow()));
    public Task<RestoreDrillCleanupReadbackV1> ReadBackAsync(RestoreDrillCleanupReceiptV1 receipt, CancellationToken ct) =>
        Task.FromResult(new RestoreDrillCleanupReadbackV1(1, Name, receipt.RequestId, receipt.InputSha256,
            false, false, false, true, "BR0801_CLEANUP_ADAPTER_DISABLED", time.GetUtcNow()));
}

public sealed record PhysicalRestoreDrillPlanV1(IReadOnlyList<PhysicalRestoreTargetMappingV1> Mappings);
public sealed record SnapshotRestoreDrillPlanV1(Guid ProviderProfileId, IReadOnlyList<SnapshotRestoreTarget> Targets);

/// <summary>Typed adapter over BR-0603/04/05. It never invokes traffic release.</summary>
public sealed class PhysicalRestoreDrillEngine(ControlDbContext db, IPhysicalRestorePlanService plans,
    IPhysicalRestoreOrchestrator restore, IPhysicalRestoreAddressReconciliationService addresses,
    IPostRestoreValidationService validation, IOptions<PhysicalRestoreOrchestratorOptions> configured,
    TimeProvider time) : IRestoreDrillEngine
{
    public BackupEngine Engine => BackupEngine.PhysicalPitr;
    public async Task<RestoreDrillEngineResult> RestoreAndValidateAsync(RestoreDrillRun drill,
        RestoreDrillEnvironmentProfile profile, Func<CancellationToken, Task> markMutation, CancellationToken ct)
    {
        var typed = JsonSerializer.Deserialize<PhysicalRestoreDrillPlanV1>(drill.EnginePlanJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException();
        if (drill.RecoveryPointId is null || typed.Mappings.Count is < 1 or > RecoveryScaleGuards.MaximumMandatoryGroups) throw new InvalidOperationException();
        var request = new CreatePhysicalRestorePlanRequestV1(1, drill.Id, drill.RecoveryPointId.Value,
            drill.TargetClusterId, typed.Mappings, true, true, true, false);
        var planned = await plans.CreateAsync(request, profile.AcknowledgedBy!.Value, ct);
        drill.RestoreRunId = planned.RestoreRunId; drill.HeartbeatAt = time.GetUtcNow(); await db.SaveChangesAsync(ct);
        if (planned.Status == RestoreRunStatus.Planned.ToString())
        {
            if (string.IsNullOrWhiteSpace(planned.ConfirmationPhrase)) throw new InvalidOperationException();
            await restore.QueueConfirmedAsync(planned.RestoreRunId, drill.TargetClusterId, planned.ConfirmationPhrase,
                profile.AcknowledgedBy.Value, ct);
        }
        try { await restore.ExecuteAsync(planned.RestoreRunId, ct); }
        finally
        {
            var prefix = $"restore:{planned.RestoreRunId:N}:";
            var mutationIntent = await db.BackupAgentJobs.AsNoTracking().AnyAsync(x =>
                x.IdempotencyKey.StartsWith(prefix) && x.Operation != BackupAgentOperation.DiscoverPostgresIdentity &&
                x.Operation != BackupAgentOperation.ObserveRecoveryTarget, CancellationToken.None);
            if (mutationIntent) await markMutation(CancellationToken.None);
        }
        await addresses.ExecuteAsync(planned.RestoreRunId, ct);
        var report = await validation.ExecuteAsync(planned.RestoreRunId, ct);
        if (report.Status != "ValidationPassed") throw new InvalidOperationException();
        var entity = await db.RestoreRuns.AsNoTracking().Include(x => x.Nodes).Include(x => x.Steps)
            .SingleAsync(x => x.Id == planned.RestoreRunId && !x.TrafficReleased, ct);
        var perNode = entity.Nodes.ToDictionary(x => x.CitusGroupId, _ => (long?)null);
        var sizeRows = await db.BackupRunNodes.Where(x => x.BackupRunId == drill.BackupRunId)
            .Select(x => x.TotalBytes).ToArrayAsync(ct);
        long? sourceBytes = sizeRows.Length > 0 && sizeRows.All(x => x.HasValue) ? sizeRows.Sum(x => x!.Value) : null;
        var validationStep = entity.Steps.Single(x => x.Name == PostRestoreValidationService.StepName && x.Status == "Succeeded");
        long? validationMs = validationStep.CompletedAt is not null && validationStep.StartedAt is not null
            ? Math.Max(0L, (long)(validationStep.CompletedAt.Value - validationStep.StartedAt.Value).TotalMilliseconds) : null;
        var validationJson = validationStep.DetailJson ?? JsonSerializer.Serialize(report,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new(planned.RestoreRunId, sourceBytes, null,
            Math.Min(typed.Mappings.Count, Math.Clamp(configured.Value.MaximumConcurrency, 1, 8)),
            perNode, null, validationMs, RestoreDrillService.Hash(validationJson),
            new Dictionary<string, string>
            {
                ["sourceDataSize"] = sourceBytes is null ? "Unavailable:NodeSizeEvidenceIncomplete" : "BackupRunNode.TotalBytes",
                ["walReplayVolume"] = "Unavailable:ProviderDidNotReportReplayBytes",
                ["perNodeDurations"] = "Unavailable:RestoreRunNodeHasNoTimestamps",
                ["allNodeBarrierDuration"] = "Unavailable:BarrierHasNoDurableTimestamps",
                ["validationDuration"] = validationMs is null ? "Unavailable:ValidationStepTimestampsMissing" : "RestoreRunStep.PostRestoreValidation"
            });
    }
}

/// <summary>Typed adapter over BR-0704; address reconciliation and BR-0605 validation are inside that orchestrator.</summary>
public sealed class SnapshotRestoreDrillEngine(ControlDbContext db, ISnapshotRestorePlanService plans,
    ISnapshotRestoreOrchestrator restore, ISnapshotRestoreStateStore store,
    ISnapshotRestoreProviderFactory providers, TimeProvider time) : IRestoreDrillEngine
{
    public BackupEngine Engine => BackupEngine.CoordinatedSnapshot;
    public async Task<RestoreDrillEngineResult> RestoreAndValidateAsync(RestoreDrillRun drill,
        RestoreDrillEnvironmentProfile profile, Func<CancellationToken, Task> markMutation, CancellationToken ct)
    {
        var typed = JsonSerializer.Deserialize<SnapshotRestoreDrillPlanV1>(drill.EnginePlanJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException();
        if (typed.ProviderProfileId == Guid.Empty || typed.Targets.Count is < 1 or > RecoveryScaleGuards.MaximumMandatoryGroups) throw new InvalidOperationException();
        var planned = await plans.CreateAsync(new(drill.Id, drill.BackupRunId, drill.TargetClusterId,
            typed.ProviderProfileId, true, true, typed.Targets), profile.AcknowledgedBy!.Value, ct);
        drill.RestoreRunId = planned.RestoreRunId; drill.HeartbeatAt = time.GetUtcNow(); await db.SaveChangesAsync(ct);
        await SyncInventoryAsync(drill, planned.RestoreRunId, markMutation, ct);
        try { await restore.ExecuteAsync(planned.RestoreRunId, ct); }
        finally { await SyncInventoryAsync(drill, planned.RestoreRunId, markMutation, CancellationToken.None); }
        var state = await store.ReadAsync(planned.RestoreRunId, ct);
        if (state.Phase != SnapshotRestorePhase.Succeeded || state.TrafficReleased) throw new InvalidOperationException();
        var restoreRun = await db.RestoreRuns.AsNoTracking().Include(x => x.Steps).SingleAsync(x => x.Id == planned.RestoreRunId, ct);
        var validationStep = restoreRun.Steps.Single(x => x.Name == SnapshotRestorePostAttachWorkflow.ValidationStep && x.Status == "Succeeded");
        long? validationMs = validationStep.CompletedAt is not null && validationStep.StartedAt is not null
            ? Math.Max(0L, (long)(validationStep.CompletedAt.Value - validationStep.StartedAt.Value).TotalMilliseconds) : null;
        var sizeRows = await db.BackupRunNodes.Where(x => x.BackupRunId == drill.BackupRunId).Select(x => x.TotalBytes).ToArrayAsync(ct);
        long? sourceBytes = sizeRows.Length > 0 && sizeRows.All(x => x.HasValue) ? sizeRows.Sum(x => x!.Value) : null;
        return new(planned.RestoreRunId, sourceBytes, null, Math.Min(typed.Targets.Count, 50),
            typed.Targets.ToDictionary(x => x.CitusGroupId, _ => (long?)null), null, validationMs,
            RestoreDrillService.Hash(validationStep.DetailJson ?? string.Empty),
            new Dictionary<string, string>
            {
                ["sourceDataSize"] = sourceBytes is null ? "Unavailable:NodeSizeEvidenceIncomplete" : "BackupRunNode.TotalBytes",
                ["walReplayVolume"] = "NotApplicable:CoordinatedSnapshot",
                ["perNodeDurations"] = "Unavailable:SnapshotNodeHasNoTimestamps",
                ["allNodeBarrierDuration"] = "Unavailable:SnapshotBarrierHasNoDurableTimestamps",
                ["validationDuration"] = validationMs is null ? "Unavailable:ValidationStepTimestampsMissing" : "RestoreRunStep.SnapshotClusterValidationV1"
            });
    }

    private async Task SyncInventoryAsync(RestoreDrillRun drill, Guid restoreRunId,
        Func<CancellationToken, Task> markMutation, CancellationToken ct)
    {
        var state = await store.ReadAsync(restoreRunId, ct);
        if (state.MutationStarted) await markMutation(ct);
        var provider = providers.GetRequired(state.Plan.Provider);
        foreach (var target in state.Plan.Targets)
            foreach (var volume in target.Volumes)
            {
                var current = state.Volumes.Single(x => x.CitusGroupId == target.CitusGroupId && x.SnapshotId == volume.SnapshotId);
                var request = SnapshotRestoreRules.CloneRequest(state.Plan, target, volume);
                var cloneId = current.CloneVolumeId;
                if (cloneId is null && current.Phase >= SnapshotRestoreVolumePhase.CloneFenced)
                {
                    var found = await provider.FindCloneAsync(request, ct);
                    if (found is not null)
                    {
                        cloneId = found.VolumeId;
                        if (current.Phase == SnapshotRestoreVolumePhase.CloneFenced)
                            await store.RecordCloneAsync(restoreRunId, state.PlanHash, target.CitusGroupId, volume.SnapshotId, cloneId, ct);
                    }
                }
                var pendingId = $"input:{request.InputHash}";
                var pending = await db.RestoreDrillResources.SingleOrDefaultAsync(x => x.RestoreDrillRunId == drill.Id &&
                    x.ResourceType == $"snapshot-clone-intent:{state.Plan.Provider}" && x.ProviderResourceId == pendingId, ct);
                if (cloneId is null)
                {
                    if (pending is null) db.RestoreDrillResources.Add(new RestoreDrillResource
                    {
                        RestoreDrillRunId = drill.Id,
                        ResourceType = $"snapshot-clone-intent:{state.Plan.Provider}",
                        ProviderResourceId = pendingId,
                        OwnershipToken = request.InputHash,
                        IdempotencyToken = request.ClientToken
                    });
                    continue;
                }
                if (pending is not null) db.RestoreDrillResources.Remove(pending);
                if (!await db.RestoreDrillResources.AnyAsync(x => x.RestoreDrillRunId == drill.Id &&
                    x.ProviderResourceId == cloneId, ct)) db.RestoreDrillResources.Add(new RestoreDrillResource
                    {
                        RestoreDrillRunId = drill.Id,
                        ResourceType = $"snapshot-volume:{state.Plan.Provider}",
                        ProviderResourceId = cloneId,
                        OwnershipToken = request.InputHash,
                        IdempotencyToken = request.ClientToken
                    });
            }
        await db.SaveChangesAsync(ct);
    }
}
