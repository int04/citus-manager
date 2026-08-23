using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services;

public sealed class TrafficReleaseOptions
{
    public const string SectionName = "Backup:TrafficRelease";
    public bool Enabled { get; set; }
    public bool ManualEvidenceEnabled { get; set; }
    public int ChallengeLifetimeMinutes { get; set; } = 5;
    public int ValidationFreshnessMinutes { get; set; } = 15;
    public bool AllowSameClusterOverwrite { get; set; }
    public string[] AllowedEndpointHosts { get; set; } = [];
}

public enum TrafficReleaseMode { Adapter, ManualEvidence }
public sealed record PrepareTrafficReleaseRequestV1(TrafficReleaseMode Mode);
public sealed record ConfirmTrafficReleaseRequestV1(string Challenge, TrafficReleaseMode Mode,
    string? ManualConfirmation = null, string? ManualEvidenceReference = null, string? ManualEvidenceSha256 = null);
public sealed record VerifyTrafficReleaseRequestV1(Guid ReleaseId);
public sealed record TrafficReleaseEndpointV1(int GroupId, string Host, int Port);
public sealed record TrafficReleaseChallengeV1(Guid RestoreRunId, Guid TargetClusterId, Guid ReleaseId,
    DateTimeOffset ExpiresAt, string Challenge, string ConfirmationPhrase, IReadOnlyList<TrafficReleaseEndpointV1> Endpoints);
public sealed record TrafficReleaseStatusV1(Guid RestoreRunId, Guid TargetClusterId, bool TrafficReleased,
    string Phase, Guid? ReleaseId, DateTimeOffset? ReleasedAt, bool RecoveryRequired,
    int Version, IReadOnlyList<TrafficReleaseEndpointV1> Endpoints, string? SafeError);
public sealed record TrafficReleaseIntentV1(int SchemaVersion, Guid RestoreRunId, Guid TargetClusterId,
    Guid ReleaseId, TrafficReleaseMode Mode, string RestorePlanHash, string AddressInputHash,
    string ValidationInputHash, string EndpointSetHash, Guid ActorId, DateTimeOffset RecordedAt,
    IReadOnlyList<TrafficReleaseEndpointV1> Endpoints, string? ManualEvidenceReference,
    string? ManualEvidenceSha256, bool SameClusterOverwrite, bool DestructiveActionAcknowledged);
public sealed record TrafficReleaseAdapterResultV1(Guid ReleaseId, bool Applied, bool Verified,
    string EvidenceSha256, string ProviderReference);

/// <summary>Typed boundary only. Implementations use allowlisted configuration; never request URLs/commands.</summary>
public interface ITrafficReleaseAdapter
{
    bool IsConfigured { get; }
    Task<TrafficReleaseAdapterResultV1> ApplyAsync(TrafficReleaseIntentV1 intent, CancellationToken cancellationToken);
    Task<TrafficReleaseAdapterResultV1> ReadBackAsync(TrafficReleaseIntentV1 intent, CancellationToken cancellationToken);
}

public sealed class DisabledTrafficReleaseAdapter : ITrafficReleaseAdapter
{
    public bool IsConfigured => false;
    public Task<TrafficReleaseAdapterResultV1> ApplyAsync(TrafficReleaseIntentV1 intent, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Traffic release adapter is disabled.");
    public Task<TrafficReleaseAdapterResultV1> ReadBackAsync(TrafficReleaseIntentV1 intent, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Traffic release adapter is disabled.");
}

public interface ITrafficReleaseService
{
    Task<TrafficReleaseChallengeV1> PrepareAsync(Guid restoreRunId, Guid targetClusterId,
        PrepareTrafficReleaseRequestV1 request, Guid actorId, CancellationToken cancellationToken);
    Task<TrafficReleaseStatusV1> ConfirmAsync(Guid restoreRunId, Guid targetClusterId,
        ConfirmTrafficReleaseRequestV1 request, Guid actorId, CancellationToken cancellationToken);
    Task<TrafficReleaseStatusV1> VerifyExistingAsync(Guid restoreRunId, Guid targetClusterId,
        VerifyTrafficReleaseRequestV1 request, Guid actorId, CancellationToken cancellationToken);
    Task<TrafficReleaseStatusV1?> GetAsync(Guid restoreRunId, Guid targetClusterId, CancellationToken cancellationToken);
}

/// <summary>Explicit IMPACT gate. No hosted service invokes this type and no rollback mutation is attempted.</summary>
public sealed class TrafficReleaseService(ControlDbContext db, ITrafficReleaseAdapter adapter,
    IPhysicalBackupLeaseService leases, IOptions<TrafficReleaseOptions> configured, TimeProvider clock)
    : ITrafficReleaseService
{
    internal const string ChallengeStep = "TrafficReleaseChallenge";
    internal const string IntentStep = "TrafficReleaseIntent";
    private const int MaximumNodes = RecoveryScaleGuards.MaximumApiNodes;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex SafeReference = new("^[A-Za-z0-9][A-Za-z0-9._:/-]{0,199}$", RegexOptions.CultureInvariant);
    private readonly TrafficReleaseOptions options = configured.Value;

    public async Task<TrafficReleaseChallengeV1> PrepareAsync(Guid id, Guid targetId,
        PrepareTrafficReleaseRequestV1 request, Guid actor, CancellationToken ct)
    {
        if (!options.Enabled) throw new InvalidOperationException("Traffic release is disabled.");
        if (actor == Guid.Empty) throw new ArgumentException("Actor is required.");
        ValidateMode(request.Mode);
        var owner = $"traffic-prepare-{Guid.NewGuid():N}";
        await using var lease = await leases.TryAcquireAsync($"restore-cluster:{targetId:N}", id, owner, ct)
            ?? throw new InvalidOperationException("Another restore operation owns the target cluster lease.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, linked.Token) : null;
        var now = clock.GetUtcNow();
        var seed = await LoadEligibleAsync(id, targetId, now, linked.Token);
        if (seed.Run.TrafficReleaseIntentJson is not null || seed.Run.TrafficReleased)
            throw new InvalidOperationException("Traffic release is already claimed.");
        if (seed.Run.TrafficReleaseChallengeExpiresAt > now && seed.Run.TrafficReleaseChallengeUsedAt is null)
            throw new InvalidOperationException("An active challenge already exists and cannot be shown again.");
        var releaseId = Guid.NewGuid();
        var expires = now.AddMinutes(Math.Clamp(options.ChallengeLifetimeMinutes, 1, 15));
        var binding = Binding(seed, releaseId, request.Mode, actor, expires);
        var bindingHash = Hash(JsonSerializer.SerializeToUtf8Bytes(binding, Json));
        var challenge = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challengeHash = ChallengeDigest(challenge, bindingHash);
        seed.Run.TrafficReleaseId = releaseId;
        seed.Run.TrafficReleaseChallengeHash = challengeHash;
        seed.Run.TrafficReleaseBindingHash = bindingHash;
        seed.Run.TrafficReleaseChallengeActorId = actor;
        seed.Run.TrafficReleaseChallengeExpiresAt = expires;
        seed.Run.TrafficReleaseChallengeUsedAt = null;
        seed.Run.TrafficReleaseRecoveryRequired = false;
        seed.Run.TrafficReleaseVersion++;
        seed.Run.Version++;
        var old = seed.Run.Steps.SingleOrDefault(x => x.Name == ChallengeStep);
        if (old is not null) seed.Run.Steps.Remove(old);
        seed.Run.Steps.Add(new RestoreRunStep { Name = ChallengeStep,
            Sequence = seed.Run.Steps.Select(x => x.Sequence).DefaultIfEmpty().Max() + 1,
            Status = "Prepared", StartedAt = now, HeartbeatAt = now,
            DetailJson = JsonSerializer.Serialize(binding, Json) });
        db.AuditEvents.Add(ClusterService.Audit(actor, "physical-restore.traffic-release.prepared",
            "restore-run", id, new { releaseId, targetClusterId = targetId, bindingHash, expiresAt = expires,
                mode = request.Mode.ToString(), endpointCount = seed.Endpoints.Count }));
        await db.SaveChangesAsync(linked.Token);
        if (tx is not null) await tx.CommitAsync(linked.Token);
        return new(id, targetId, releaseId, expires, challenge,
            request.Mode == TrafficReleaseMode.ManualEvidence
                ? $"I VERIFIED EXTERNAL TRAFFIC RELEASE {releaseId:D}" : $"RELEASE TRAFFIC {releaseId:D}", seed.Endpoints);
    }

    public async Task<TrafficReleaseStatusV1> ConfirmAsync(Guid id, Guid targetId,
        ConfirmTrafficReleaseRequestV1 request, Guid actor, CancellationToken ct)
    {
        if (!options.Enabled) throw new InvalidOperationException("Traffic release is disabled.");
        ValidateMode(request.Mode);
        var owner = $"traffic-release-{Guid.NewGuid():N}";
        await using var lease = await leases.TryAcquireAsync($"restore-cluster:{targetId:N}", id, owner, ct)
            ?? throw new InvalidOperationException("Another restore operation owns the target cluster lease.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        TrafficReleaseIntentV1 intent;
        await using (var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, linked.Token) : null)
        {
            var now = clock.GetUtcNow();
            var seed = await LoadEligibleAsync(id, targetId, now, linked.Token);
            if (seed.Run.TrafficReleaseChallengeUsedAt is not null || seed.Run.TrafficReleaseIntentJson is not null)
                throw new InvalidOperationException("Traffic release challenge was already consumed.");
            if (seed.Run.TrafficReleaseId is null || seed.Run.TrafficReleaseChallengeActorId != actor ||
                seed.Run.TrafficReleaseChallengeExpiresAt is null || seed.Run.TrafficReleaseChallengeExpiresAt <= now ||
                string.IsNullOrWhiteSpace(seed.Run.TrafficReleaseBindingHash) || string.IsNullOrWhiteSpace(seed.Run.TrafficReleaseChallengeHash))
                throw new InvalidOperationException("Traffic release challenge is invalid or expired.");
            var binding = Binding(seed, seed.Run.TrafficReleaseId.Value, request.Mode, actor,
                seed.Run.TrafficReleaseChallengeExpiresAt.Value);
            var bindingHash = Hash(JsonSerializer.SerializeToUtf8Bytes(binding, Json));
            if (!Fixed(bindingHash, seed.Run.TrafficReleaseBindingHash) ||
                !Fixed(ChallengeDigest(request.Challenge, bindingHash), seed.Run.TrafficReleaseChallengeHash))
                throw new InvalidOperationException("Traffic release challenge binding failed.");
            string? manualRef = null, manualHash = null;
            if (request.Mode == TrafficReleaseMode.Adapter &&
                request.ManualConfirmation != $"RELEASE TRAFFIC {seed.Run.TrafficReleaseId:D}")
                throw new InvalidOperationException("Traffic release requires the exact typed confirmation.");
            if (request.Mode == TrafficReleaseMode.ManualEvidence)
            {
                var phrase = $"I VERIFIED EXTERNAL TRAFFIC RELEASE {seed.Run.TrafficReleaseId:D}";
                if (request.ManualConfirmation != phrase || request.ManualEvidenceReference is null ||
                    !SafeReference.IsMatch(request.ManualEvidenceReference) || !ValidHash(request.ManualEvidenceSha256))
                    throw new InvalidOperationException("Manual release requires exact confirmation and immutable external evidence.");
                manualRef = request.ManualEvidenceReference; manualHash = request.ManualEvidenceSha256!.ToLowerInvariant();
            }
            intent = new(1, id, targetId, seed.Run.TrafficReleaseId.Value, request.Mode,
                seed.RestorePlanHash, seed.AddressInputHash, seed.Validation.InputHash, seed.EndpointHash,
                actor, now, seed.Endpoints, manualRef, manualHash,
                seed.Run.SourceClusterId == seed.Run.TargetClusterId, seed.Run.DestructiveActionAcknowledged);
            seed.Run.TrafficReleaseChallengeUsedAt = now;
            seed.Run.TrafficReleaseIntentJson = JsonSerializer.Serialize(intent, Json);
            seed.Run.CurrentPhase = "TrafficReleaseIntentRecorded";
            seed.Run.TrafficReleaseVersion++; seed.Run.Version++;
            seed.Run.Steps.Single(x => x.Name == ChallengeStep).Status = "Consumed";
            seed.Run.Steps.Add(new RestoreRunStep { Name = IntentStep,
                Sequence = seed.Run.Steps.Select(x => x.Sequence).DefaultIfEmpty().Max() + 1,
                Status = "IntentRecorded", StartedAt = now, HeartbeatAt = now,
                DetailJson = JsonSerializer.Serialize(intent, Json) });
            db.AuditEvents.Add(ClusterService.Audit(actor, "physical-restore.traffic-release.intent-recorded",
                "restore-run", id, new { intent.ReleaseId, intent.TargetClusterId, intent.RestorePlanHash,
                    intent.AddressInputHash, intent.ValidationInputHash, intent.EndpointSetHash,
                    mode = intent.Mode.ToString(), endpointCount = intent.Endpoints.Count }));
            await db.SaveChangesAsync(linked.Token);
            if (tx is not null) await tx.CommitAsync(linked.Token);
        }
        return await ApplyAndVerifyAsync(intent, actor, linked.Token);
    }

    public async Task<TrafficReleaseStatusV1> VerifyExistingAsync(Guid id, Guid targetId,
        VerifyTrafficReleaseRequestV1 request, Guid actor, CancellationToken ct)
    {
        if (!options.Enabled) throw new InvalidOperationException("Traffic release is disabled.");
        var owner = $"traffic-verify-{Guid.NewGuid():N}";
        await using var lease = await leases.TryAcquireAsync($"restore-cluster:{targetId:N}", id, owner, ct)
            ?? throw new InvalidOperationException("Another restore operation owns the target cluster lease.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        var run = await db.RestoreRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.TargetClusterId == targetId, linked.Token)
            ?? throw new KeyNotFoundException("Restore run not found.");
        if (run.TrafficReleaseId != request.ReleaseId || string.IsNullOrWhiteSpace(run.TrafficReleaseIntentJson))
            throw new InvalidOperationException("Immutable traffic release intent is absent or mismatched.");
        if (run.TrafficReleased) return (await GetAsync(id, targetId, linked.Token))!;
        var intent = ParseIntent(run.TrafficReleaseIntentJson);
        if (intent.Mode == TrafficReleaseMode.ManualEvidence)
            throw new InvalidOperationException("Manual evidence release has no automatic readback retry.");
        var fresh = await LoadEligibleAsync(id, targetId, clock.GetUtcNow(), linked.Token, recoveryReadback: true);
        ValidateIntent(fresh, intent);
        if (!adapter.IsConfigured) throw new InvalidOperationException("Traffic release adapter is disabled.");
        try
        {
            var result = await adapter.ReadBackAsync(intent, linked.Token);
            return await CompleteVerifiedAsync(intent, result, actor, linked.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            await MarkRecoveryAsync(id, actor, Safe(ex), CancellationToken.None);
            throw new InvalidOperationException("Traffic release readback failed; target remains isolated.");
        }
    }

    public async Task<TrafficReleaseStatusV1?> GetAsync(Guid id, Guid targetId, CancellationToken ct)
    {
        var run = await db.RestoreRuns.AsNoTracking().Include(x => x.Nodes)
            .SingleOrDefaultAsync(x => x.Id == id && x.TargetClusterId == targetId, ct);
        if (run is null) return null;
        var endpoints = run.Nodes.OrderBy(x => x.CitusGroupId)
            .Select(x => new TrafficReleaseEndpointV1(x.CitusGroupId, x.TargetHost, x.TargetPort)).ToArray();
        return new(id, targetId, run.TrafficReleased, run.CurrentPhase ?? string.Empty, run.TrafficReleaseId,
            run.TrafficReleasedAt, run.TrafficReleaseRecoveryRequired, run.TrafficReleaseVersion,
            endpoints, SafeStatusError(run.SafeError, run.TrafficReleaseRecoveryRequired));
    }

    private async Task<TrafficReleaseStatusV1> ApplyAndVerifyAsync(TrafficReleaseIntentV1 intent, Guid actor, CancellationToken ct)
    {
        try
        {
            TrafficReleaseAdapterResultV1 result;
            if (intent.Mode == TrafficReleaseMode.ManualEvidence)
                result = new(intent.ReleaseId, true, true, intent.ManualEvidenceSha256!, intent.ManualEvidenceReference!);
            else
            {
                if (!adapter.IsConfigured) throw new InvalidOperationException("Traffic release adapter is disabled.");
                var applied = await adapter.ApplyAsync(intent, ct);
                ValidateAdapter(intent, applied, requireVerified: false);
                result = await adapter.ReadBackAsync(intent, ct);
            }
            return await CompleteVerifiedAsync(intent, result, actor, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            await MarkRecoveryAsync(intent.RestoreRunId, actor, Safe(ex), CancellationToken.None);
            throw new InvalidOperationException("Traffic release was not verified; target remains isolated.");
        }
    }

    private async Task<TrafficReleaseStatusV1> CompleteVerifiedAsync(TrafficReleaseIntentV1 intent,
        TrafficReleaseAdapterResultV1 result, Guid actor, CancellationToken ct)
    {
        ValidateAdapter(intent, result, requireVerified: true);
        var fresh = await LoadEligibleAsync(intent.RestoreRunId, intent.TargetClusterId, clock.GetUtcNow(), ct, recoveryReadback: true);
        ValidateIntent(fresh, intent);
        var run = fresh.Run; var now = clock.GetUtcNow();
        var step = run.Steps.Single(x => x.Name == IntentStep);
        step.Status = "Succeeded"; step.CompletedAt = now; step.HeartbeatAt = now;
        step.DetailJson = JsonSerializer.Serialize(new { intent, result.ReleaseId, result.Verified,
            result.EvidenceSha256, result.ProviderReference, verifiedAt = now }, Json);
        run.TrafficReleased = true; run.TrafficReleasedAt = now; run.TrafficReleaseRecoveryRequired = false;
        run.CurrentPhase = "TrafficReleased"; run.SafeError = null; run.PlanScopeKey = null;
        run.TrafficReleaseVersion++; run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actor, "physical-restore.traffic-released", "restore-run", run.Id,
            new { intent.ReleaseId, intent.TargetClusterId, intent.EndpointSetHash, result.EvidenceSha256,
                result.ProviderReference, endpointCount = intent.Endpoints.Count }));
        await db.SaveChangesAsync(ct);
        return (await GetAsync(run.Id, intent.TargetClusterId, ct))!;
    }

    private async Task<Eligibility> LoadEligibleAsync(Guid id, Guid targetId, DateTimeOffset now,
        CancellationToken ct, bool recoveryReadback = false)
    {
        var run = await db.RestoreRuns.Include(x => x.Nodes).Include(x => x.Steps)
            .SingleOrDefaultAsync(x => x.Id == id && x.TargetClusterId == targetId, ct)
            ?? throw new KeyNotFoundException("Restore run not found.");
        var target = await db.Clusters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == targetId, ct);
        if (target is null || !target.IsEnabled || run.Engine != BackupEngine.PhysicalPitr ||
            run.Status != RestoreRunStatus.Succeeded || run.CurrentPhase != "ValidationPassed" &&
            !(recoveryReadback && run.CurrentPhase is "TrafficReleaseRecoveryRequired" or "TrafficReleaseIntentRecorded") ||
            run.TrafficReleased || !run.NetworkIsolationAcknowledged || !run.AllNodesReachedTarget ||
            run.Nodes.Count is < 1 or > MaximumNodes || run.Nodes.Any(x => !x.Promoted || !x.RecoveryTargetReached || x.Status != NodeOperationStatus.Succeeded) ||
            string.IsNullOrWhiteSpace(run.RestorePlanHash))
            throw new InvalidOperationException("Restore run is not eligible for explicit traffic release.");
        PhysicalRestorePlanV1 frozen;
        try { frozen = JsonSerializer.Deserialize<PhysicalRestorePlanV1>(run.RestorePlanJson!, Json)!; }
        catch { throw new InvalidOperationException("Immutable restore plan is invalid."); }
        if (frozen.TargetClusterId != targetId || !Fixed(Hash(PhysicalRestorePlanService.Canonical(frozen)), run.RestorePlanHash))
            throw new InvalidOperationException("Immutable restore plan binding failed.");
        var addressStep = run.Steps.SingleOrDefault(x => x.Name == PhysicalRestoreAddressReconciliationService.StepName && x.Status == "Succeeded")
            ?? throw new InvalidOperationException("Successful address reconciliation evidence is absent.");
        CitusAddressReconciliationResultV1 address;
        try { address = JsonSerializer.Deserialize<CitusAddressReconciliationResultV1>(addressStep.DetailJson!, Json)!; }
        catch { throw new InvalidOperationException("Address reconciliation evidence is invalid."); }
        var validationStep = run.Steps.SingleOrDefault(x => x.Name == PostRestoreValidationService.StepName && x.Status == "Succeeded")
            ?? throw new InvalidOperationException("Successful validation evidence is absent.");
        PostRestoreValidationReportV1 validation;
        try { validation = JsonSerializer.Deserialize<PostRestoreValidationReportV1>(validationStep.DetailJson!, Json)!; }
        catch { throw new InvalidOperationException("Validation evidence is invalid."); }
        var maxAge = TimeSpan.FromMinutes(Math.Clamp(options.ValidationFreshnessMinutes, 1, 120));
        if (validation.Status != "ValidationPassed" || validation.RestoreRunId != id ||
            !Fixed(validation.RestorePlanHash, run.RestorePlanHash) ||
            !Fixed(validation.AddressEvidenceInputHash, address.InputHash) || !recoveryReadback && now - validation.CompletedAt > maxAge ||
            validation.CompletedAt > now.AddMinutes(1))
            throw new InvalidOperationException("Validation evidence is stale or mismatched.");
        if (recoveryReadback)
        {
            var recoverySteps = run.Steps.Where(x => x.Name == IntentStep && x.Status is "IntentRecorded" or "RecoveryRequired").ToArray();
            if (run.TrafficReleaseId is null || run.TrafficReleaseChallengeUsedAt is null ||
                string.IsNullOrWhiteSpace(run.TrafficReleaseIntentJson) || recoverySteps.Length != 1 ||
                string.IsNullOrWhiteSpace(recoverySteps[0].DetailJson))
                throw new InvalidOperationException("Immutable traffic release recovery state is absent or conflicting.");
            var entityIntent = ParseIntent(run.TrafficReleaseIntentJson!);
            var stepIntent = ParseIntent(recoverySteps[0].DetailJson!);
            if (entityIntent.ReleaseId != run.TrafficReleaseId ||
                !Fixed(Hash(JsonSerializer.SerializeToUtf8Bytes(entityIntent, Json)),
                    Hash(JsonSerializer.SerializeToUtf8Bytes(stepIntent, Json))))
                throw new InvalidOperationException("Immutable traffic release recovery state is absent or conflicting.");
        }
        var endpoints = frozen.Nodes.OrderBy(x => x.CitusGroupId).Select(node =>
        {
            var durable = run.Nodes.SingleOrDefault(x => x.CitusGroupId == node.CitusGroupId)
                ?? throw new InvalidOperationException("Target endpoint evidence is incomplete.");
            if (node.TargetEndpointHost != durable.TargetHost || node.TargetEndpointPort != durable.TargetPort ||
                string.IsNullOrWhiteSpace(durable.TargetHost) || durable.TargetPort is < 1 or > 65535)
                throw new InvalidOperationException("Target endpoint set drifted after validation.");
            if (!HostAllowed(durable.TargetHost)) throw new InvalidOperationException("Target endpoint is outside the release allowlist.");
            return new TrafficReleaseEndpointV1(node.CitusGroupId, durable.TargetHost, durable.TargetPort);
        }).ToArray();
        if (endpoints.Select(x => x.GroupId).Distinct().Count() != endpoints.Length ||
            endpoints.Select(x => PhysicalRestoreAddressReconciliationService.EndpointKey(x.Host, x.Port)).Distinct(StringComparer.Ordinal).Count() != endpoints.Length)
            throw new InvalidOperationException("Target endpoint set is invalid or duplicated.");
        ValidateSourceBoundary(run, frozen, endpoints, enforceCurrentConfiguration: !recoveryReadback);
        var endpointHash = Hash(JsonSerializer.SerializeToUtf8Bytes(endpoints, Json));
        return new(run, run.RestorePlanHash, address.InputHash, validation, endpoints, endpointHash);
    }

    private object Binding(Eligibility seed, Guid releaseId, TrafficReleaseMode mode, Guid actor, DateTimeOffset expiry) => new
    { schemaVersion = 1, restoreRunId = seed.Run.Id, targetClusterId = seed.Run.TargetClusterId, releaseId,
      mode, seed.RestorePlanHash, seed.AddressInputHash, validationInputHash = seed.Validation.InputHash,
      seed.EndpointHash, actor, expiry, sameClusterOverwrite = seed.Run.SourceClusterId == seed.Run.TargetClusterId,
      seed.Run.DestructiveActionAcknowledged, options.AllowSameClusterOverwrite };
    private void ValidateMode(TrafficReleaseMode mode)
    {
        if (mode == TrafficReleaseMode.Adapter && !adapter.IsConfigured)
            throw new InvalidOperationException("Traffic release adapter is disabled.");
        if (mode == TrafficReleaseMode.ManualEvidence && !options.ManualEvidenceEnabled)
            throw new InvalidOperationException("Manual traffic release evidence is disabled.");
        if (!Enum.IsDefined(mode)) throw new ArgumentException("Traffic release mode is invalid.");
    }
    private bool HostAllowed(string host) => options.AllowedEndpointHosts.Length > 0 &&
        options.AllowedEndpointHosts.Any(x => string.Equals(x.Trim().TrimEnd('.'), host.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
    private void ValidateSourceBoundary(RestoreRun run, PhysicalRestorePlanV1 frozen,
        IReadOnlyList<TrafficReleaseEndpointV1> endpoints, bool enforceCurrentConfiguration)
    {
        var sources = frozen.Nodes.OrderBy(x => x.CitusGroupId).Select(x => new TrafficReleaseEndpointV1(x.CitusGroupId,
            x.SourceHost ?? throw new InvalidOperationException("Source endpoint evidence is absent."),
            x.SourcePort ?? throw new InvalidOperationException("Source endpoint evidence is absent."))).ToArray();
        var sourceKeys = sources.ToDictionary(x => x.GroupId,
            x => PhysicalRestoreAddressReconciliationService.EndpointKey(x.Host, x.Port));
        if (sourceKeys.Values.Distinct(StringComparer.Ordinal).Count() != sourceKeys.Count)
            throw new InvalidOperationException("Source endpoint evidence is duplicated.");
        var targetKeys = endpoints.ToDictionary(x => x.GroupId,
            x => PhysicalRestoreAddressReconciliationService.EndpointKey(x.Host, x.Port));
        var sameCluster = frozen.SourceClusterId == frozen.TargetClusterId;
        if (sameCluster)
        {
            if (enforceCurrentConfiguration && !options.AllowSameClusterOverwrite || !run.IsSameTarget || !run.DestructiveActionAcknowledged ||
                sourceKeys.Count != targetKeys.Count || sourceKeys.Any(x => !targetKeys.TryGetValue(x.Key, out var target) || target != x.Value))
                throw new InvalidOperationException("Same-cluster traffic release is not bound to the exact acknowledged overwrite endpoint set.");
            return;
        }
        if (run.IsSameTarget || targetKeys.Values.Any(x => sourceKeys.Values.Contains(x, StringComparer.Ordinal)))
            throw new InvalidOperationException("Target endpoint set leaks a source-production endpoint.");
    }
    private static void ValidateIntent(Eligibility current, TrafficReleaseIntentV1 intent)
    {
        if (intent.SchemaVersion != 1 || intent.RestoreRunId != current.Run.Id ||
            intent.TargetClusterId != current.Run.TargetClusterId || current.Run.TrafficReleaseId != intent.ReleaseId ||
            !Fixed(intent.RestorePlanHash, current.RestorePlanHash) || !Fixed(intent.AddressInputHash, current.AddressInputHash) ||
            !Fixed(intent.ValidationInputHash, current.Validation.InputHash) || !Fixed(intent.EndpointSetHash, current.EndpointHash) ||
            intent.SameClusterOverwrite != (current.Run.SourceClusterId == current.Run.TargetClusterId) ||
            intent.DestructiveActionAcknowledged != current.Run.DestructiveActionAcknowledged ||
            intent.SameClusterOverwrite && !intent.DestructiveActionAcknowledged)
            throw new InvalidOperationException("Traffic release intent no longer matches current eligibility evidence.");
    }
    private static void ValidateAdapter(TrafficReleaseIntentV1 intent, TrafficReleaseAdapterResultV1 result, bool requireVerified)
    {
        if (result.ReleaseId != intent.ReleaseId || !result.Applied || requireVerified && !result.Verified ||
            !ValidHash(result.EvidenceSha256) || !SafeReference.IsMatch(result.ProviderReference))
            throw new InvalidOperationException("Traffic release adapter evidence is invalid or incomplete.");
    }
    private async Task MarkRecoveryAsync(Guid id, Guid actor, string error, CancellationToken ct)
    {
        var run = await db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == id, ct);
        if (run.TrafficReleased) return;
        var step = run.Steps.SingleOrDefault(x => x.Name == IntentStep);
        if (step is not null) { step.Status = "RecoveryRequired"; step.SafeError = error; step.HeartbeatAt = clock.GetUtcNow(); }
        run.TrafficReleaseRecoveryRequired = true; run.CurrentPhase = "TrafficReleaseRecoveryRequired";
        run.SafeError = error; run.TrafficReleaseVersion++; run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actor, "physical-restore.traffic-release.recovery-required",
            "restore-run", id, new { releaseId = run.TrafficReleaseId, safeError = error }));
        await db.SaveChangesAsync(ct);
    }
    private static TrafficReleaseIntentV1 ParseIntent(string json)
    { try { return JsonSerializer.Deserialize<TrafficReleaseIntentV1>(json, Json)!; } catch { throw new InvalidOperationException("Traffic release intent is invalid."); } }
    private static string ChallengeDigest(string challenge, string bindingHash) => Hash(Encoding.UTF8.GetBytes(challenge + "\n" + bindingHash));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left.ToLowerInvariant()), Encoding.ASCII.GetBytes(right.ToLowerInvariant()));
    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static string Safe(Exception ex) => ex switch
    { OperationCanceledException => "TRAFFIC_RELEASE_CANCELLED: Release lease was lost or request was cancelled.",
      TimeoutException => "TRAFFIC_RELEASE_TIMEOUT: Adapter outcome could not be verified.",
      _ => "TRAFFIC_RELEASE_UNVERIFIED: Release outcome could not be verified." };
    private static string? SafeStatusError(string? value, bool recoveryRequired)
    {
        if (value?.StartsWith("TRAFFIC_RELEASE_CANCELLED:", StringComparison.Ordinal) == true)
            return "TRAFFIC_RELEASE_CANCELLED: Release lease was lost or request was cancelled.";
        if (value?.StartsWith("TRAFFIC_RELEASE_TIMEOUT:", StringComparison.Ordinal) == true)
            return "TRAFFIC_RELEASE_TIMEOUT: Adapter outcome could not be verified.";
        if (value?.StartsWith("TRAFFIC_RELEASE_UNVERIFIED:", StringComparison.Ordinal) == true)
            return "TRAFFIC_RELEASE_UNVERIFIED: Release outcome could not be verified.";
        return recoveryRequired ? "TRAFFIC_RELEASE_UNVERIFIED: Release outcome requires explicit verification." : null;
    }
    private sealed record Eligibility(RestoreRun Run, string RestorePlanHash, string AddressInputHash,
        PostRestoreValidationReportV1 Validation, IReadOnlyList<TrafficReleaseEndpointV1> Endpoints, string EndpointHash);
}
