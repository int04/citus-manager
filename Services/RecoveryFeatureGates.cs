using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services;

public sealed class BackupEngineFeatureOptions
{
    public const string SectionName = "BackupEngines";
    public bool LogicalPortable { get; set; } = true;
    public bool PhysicalPitr { get; set; }
    public bool CoordinatedSnapshot { get; set; }
}

public sealed class AgentFeatureOptions
{
    public const string SectionName = "Agents";
    public bool Enabled { get; set; }
    public string TrustBootstrapFingerprint { get; set; } = string.Empty;
}

public static class RecoveryFeatures
{
    public const string LogicalPortable = nameof(LogicalPortable);
    public const string PhysicalPitr = nameof(PhysicalPitr);
    public const string CoordinatedSnapshot = nameof(CoordinatedSnapshot);
    public const string Agents = nameof(Agents);
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { LogicalPortable, PhysicalPitr, CoordinatedSnapshot, Agents };
}

public sealed class RecoveryFeatureRejectedException(string code, string feature, string message)
    : InvalidOperationException(message)
{
    public string Code { get; } = code;
    public string Feature { get; } = feature;
}

public sealed record RecoveryFeatureState(
    string Feature, Guid? ClusterId, bool DeploymentEnabled, bool Activated, bool Effective,
    string? ReasonCode, string? ProofHash, int? ProofVersion, DateTimeOffset? PreflightedAt,
    DateTimeOffset? ActivatedAt, bool ProofCurrent)
{
    public string Maturity => RecoveryMaturityCatalog.ForFeature(Feature);
}

public interface IRecoveryFeatureGate
{
    Task<RecoveryFeatureState> GetAsync(string feature, Guid? clusterId, CancellationToken ct);
    Task<IReadOnlyList<RecoveryFeatureState>> ListAsync(Guid? clusterId, CancellationToken ct);
    Task<RecoveryFeatureState> PreflightAsync(string feature, Guid? clusterId, Guid actorId, CancellationToken ct);
    Task<RecoveryFeatureState> ActivateAsync(string feature, Guid? clusterId, string proofHash, int proofVersion, Guid actorId, CancellationToken ct);
    Task<RecoveryFeatureState> DeactivateAsync(string feature, Guid? clusterId, Guid actorId, CancellationToken ct);
    Task EnsureNewWorkAllowedAsync(BackupEngine engine, Guid clusterId, CancellationToken ct);
    Task EnsureAgentsNewWorkAllowedAsync(CancellationToken ct);
    void EnsureDeploymentEnabled(string feature);
}

public sealed class RecoveryFeatureGate(
    ControlDbContext db,
    IOptions<BackupEngineFeatureOptions> engines,
    IOptions<AgentFeatureOptions> agents,
    TimeProvider clock) : IRecoveryFeatureGate
{
    private static readonly TimeSpan ProofLifetime = TimeSpan.FromHours(24);

    public Task EnsureNewWorkAllowedAsync(BackupEngine engine, Guid clusterId, CancellationToken ct) =>
        EnsureAsync(engine.ToString(), clusterId, ct);

    public Task EnsureAgentsNewWorkAllowedAsync(CancellationToken ct) => EnsureAsync(RecoveryFeatures.Agents, null, ct);
    public void EnsureDeploymentEnabled(string feature)
    {
        if (!RecoveryFeatures.All.Contains(feature)) throw new ArgumentException("Unknown recovery feature.");
        if (!DeploymentEnabled(feature)) throw new RecoveryFeatureRejectedException("FEATURE_DISABLED_BY_DEPLOYMENT",
            feature, $"Recovery feature '{feature}' is disabled by deployment configuration.");
    }

    private async Task EnsureAsync(string feature, Guid? clusterId, CancellationToken ct)
    {
        var state = await GetAsync(feature, clusterId, ct);
        if (!state.Effective)
            throw new RecoveryFeatureRejectedException(state.ReasonCode ?? "FEATURE_DISABLED", feature,
                $"Recovery feature '{feature}' is unavailable ({state.ReasonCode ?? "FEATURE_DISABLED"}).");
    }

    public async Task<IReadOnlyList<RecoveryFeatureState>> ListAsync(Guid? clusterId, CancellationToken ct)
    {
        var result = new List<RecoveryFeatureState>(4);
        foreach (var feature in RecoveryFeatures.All)
            result.Add(await GetAsync(feature, feature == RecoveryFeatures.Agents ? null : clusterId, ct));
        return result;
    }

    public async Task<RecoveryFeatureState> GetAsync(string feature, Guid? clusterId, CancellationToken ct)
    {
        ValidateScope(feature, clusterId);
        var enabled = DeploymentEnabled(feature);
        if (feature == RecoveryFeatures.LogicalPortable)
            return new(feature, clusterId, enabled, enabled, enabled,
                enabled ? null : "FEATURE_DISABLED_BY_DEPLOYMENT", null, null, null, null, true);

        var scope = Scope(feature, clusterId);
        var row = await db.RecoveryFeatureActivations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Feature == feature && x.ScopeKey == scope, ct);
        var current = false;
        if (row is not null && row.PreflightedAt >= clock.GetUtcNow().Subtract(ProofLifetime))
        {
            try { current = await CurrentFingerprintAsync(feature, clusterId, ct) == row.SubjectFingerprint; }
            catch (RecoveryFeatureRejectedException) { current = false; }
            catch (KeyNotFoundException) { current = false; }
        }
        var active = row?.IsActivated == true;
        var reason = !enabled ? "FEATURE_DISABLED_BY_DEPLOYMENT" : row is null ? "FEATURE_NOT_PREFLIGHTED" :
            !current ? "FEATURE_PREFLIGHT_STALE" : !active ? "FEATURE_NOT_ACTIVATED" : null;
        return new(feature, clusterId, enabled, active, enabled && active && current, reason,
            row?.ProofHash, row?.ProofVersion, row?.PreflightedAt, row?.ActivatedAt, current);
    }

    public async Task<RecoveryFeatureState> PreflightAsync(string feature, Guid? clusterId, Guid actorId, CancellationToken ct)
    {
        ValidateScope(feature, clusterId);
        if (actorId == Guid.Empty) throw new UnauthorizedAccessException("Admin actor is required.");
        if (!DeploymentEnabled(feature))
            throw new RecoveryFeatureRejectedException("FEATURE_DISABLED_BY_DEPLOYMENT", feature,
                "Deployment configuration must be enabled before preflight.");
        if (feature == RecoveryFeatures.LogicalPortable) return await GetAsync(feature, clusterId, ct);

        var fingerprint = await CurrentFingerprintAsync(feature, clusterId, ct);
        var now = clock.GetUtcNow();
        var proofHash = Sha256($"recovery-feature-proof:v1\n{feature}\n{Scope(feature, clusterId)}\n{fingerprint}\n{now:O}");
        var row = await db.RecoveryFeatureActivations.SingleOrDefaultAsync(x =>
            x.Feature == feature && x.ScopeKey == Scope(feature, clusterId), ct);
        var existing = row is not null;
        row ??= new RecoveryFeatureActivation { Feature = feature, ScopeKey = Scope(feature, clusterId), ClusterId = clusterId,
            ProofHash = proofHash, SubjectFingerprint = fingerprint };
        if (row.Id != Guid.Empty && db.Entry(row).State == EntityState.Detached) db.RecoveryFeatureActivations.Add(row);
        row.ProofVersion = existing ? checked(row.ProofVersion + 1) : 1;
        row.ProofHash = proofHash; row.SubjectFingerprint = fingerprint; row.PreflightedAt = now;
        row.IsActivated = false; row.ActivatedAt = null; row.ActivatedBy = null; row.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actorId, "recovery-feature.preflight", "recovery-feature", row.Id,
            new { feature, clusterId, proofHash, proofVersion = row.ProofVersion, fingerprint, occurredAt = now }));
        await db.SaveChangesAsync(ct);
        return await GetAsync(feature, clusterId, ct);
    }

    public async Task<RecoveryFeatureState> ActivateAsync(string feature, Guid? clusterId, string proofHash, int proofVersion, Guid actorId, CancellationToken ct)
    {
        ValidateScope(feature, clusterId);
        if (actorId == Guid.Empty) throw new UnauthorizedAccessException("Admin actor is required.");
        if (!DeploymentEnabled(feature)) throw new RecoveryFeatureRejectedException("FEATURE_DISABLED_BY_DEPLOYMENT", feature, "Deployment configuration is disabled.");
        var row = await db.RecoveryFeatureActivations.SingleOrDefaultAsync(x => x.Feature == feature && x.ScopeKey == Scope(feature, clusterId), ct)
            ?? throw new RecoveryFeatureRejectedException("FEATURE_NOT_PREFLIGHTED", feature, "A successful current preflight is required.");
        var currentFingerprint = await CurrentFingerprintAsync(feature, clusterId, ct);
        if (row.ProofVersion != proofVersion || !Fixed(row.ProofHash, proofHash) || row.SubjectFingerprint != currentFingerprint ||
            row.PreflightedAt < clock.GetUtcNow().Subtract(ProofLifetime))
            throw new RecoveryFeatureRejectedException("FEATURE_PREFLIGHT_STALE", feature, "The preflight proof is stale or mismatched.");
        if (!row.IsActivated)
        {
            row.IsActivated = true; row.ActivatedAt = clock.GetUtcNow(); row.ActivatedBy = actorId; row.Version++;
            db.AuditEvents.Add(ClusterService.Audit(actorId, "recovery-feature.activate", "recovery-feature", row.Id,
                new { feature, clusterId, row.ProofHash, row.ProofVersion, row.SubjectFingerprint, row.ActivatedAt }));
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                var concurrent = await GetAsync(feature, clusterId, ct);
                if (concurrent.Effective && concurrent.ProofVersion == proofVersion &&
                    concurrent.ProofHash is not null && Fixed(concurrent.ProofHash, proofHash)) return concurrent;
                throw;
            }
        }
        return await GetAsync(feature, clusterId, ct);
    }

    public async Task<RecoveryFeatureState> DeactivateAsync(string feature, Guid? clusterId, Guid actorId, CancellationToken ct)
    {
        ValidateScope(feature, clusterId);
        if (actorId == Guid.Empty) throw new UnauthorizedAccessException("Admin actor is required.");
        if (feature == RecoveryFeatures.LogicalPortable)
            throw new RecoveryFeatureRejectedException("FEATURE_DEPLOYMENT_MANAGED", feature, "LogicalPortable is managed by deployment configuration.");
        var row = await db.RecoveryFeatureActivations.SingleOrDefaultAsync(x => x.Feature == feature && x.ScopeKey == Scope(feature, clusterId), ct)
            ?? throw new KeyNotFoundException("Feature preflight was not found.");
        if (row.IsActivated)
        {
            row.IsActivated = false; row.DeactivatedAt = clock.GetUtcNow(); row.DeactivatedBy = actorId; row.Version++;
            db.AuditEvents.Add(ClusterService.Audit(actorId, "recovery-feature.deactivate", "recovery-feature", row.Id,
                new { feature, clusterId, row.ProofHash, row.ProofVersion, row.SubjectFingerprint, row.DeactivatedAt }));
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                var concurrent = await GetAsync(feature, clusterId, ct);
                if (!concurrent.Activated) return concurrent;
                throw;
            }
        }
        return await GetAsync(feature, clusterId, ct);
    }

    private bool DeploymentEnabled(string feature) => feature switch
    {
        RecoveryFeatures.LogicalPortable => engines.Value.LogicalPortable,
        RecoveryFeatures.PhysicalPitr => engines.Value.PhysicalPitr,
        RecoveryFeatures.CoordinatedSnapshot => engines.Value.CoordinatedSnapshot,
        RecoveryFeatures.Agents => agents.Value.Enabled,
        _ => false
    };

    private async Task<string> CurrentFingerprintAsync(string feature, Guid? clusterId, CancellationToken ct)
    {
        if (feature == RecoveryFeatures.Agents)
        {
            var trust = agents.Value.TrustBootstrapFingerprint?.Trim().ToLowerInvariant() ?? string.Empty;
            if (trust.Length != 64 || trust.Any(x => !Uri.IsHexDigit(x)))
                throw new RecoveryFeatureRejectedException("FEATURE_TRUST_BOOTSTRAP_MISSING", feature,
                    "A SHA-256 trust bootstrap fingerprint is required before agent activation.");
            return Sha256("agents:v1:" + trust);
        }
        var cluster = await db.Clusters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clusterId && x.IsEnabled, ct)
            ?? throw new KeyNotFoundException("Cluster not found.");
        if (cluster.LastCheckedAt is null || cluster.LastError is not null || string.IsNullOrWhiteSpace(cluster.CapabilityJson))
            throw new RecoveryFeatureRejectedException("FEATURE_PREFLIGHT_FAILED", feature, "A successful current cluster capability scan is required.");
        if (cluster.LastCheckedAt < clock.GetUtcNow().Subtract(ProofLifetime))
            throw new RecoveryFeatureRejectedException("FEATURE_PREFLIGHT_STALE", feature, "Cluster capability evidence is stale.");
        if (feature == RecoveryFeatures.PhysicalPitr && !PhysicalCapabilityReady(cluster.CapabilityJson))
            throw new RecoveryFeatureRejectedException("FEATURE_CAPABILITY_MISSING", feature,
                "Exact restore-point capability and healthy topology evidence are required.");
        if (feature == RecoveryFeatures.CoordinatedSnapshot && !JsonBoolean(cluster.CapabilityJson, "supportsCoordinatedSnapshot"))
            throw new RecoveryFeatureRejectedException("FEATURE_CAPABILITY_MISSING", feature, "Exact coordinated-snapshot capability proof is missing.");
        var configuration = await EngineConfigurationFingerprintAsync(feature, cluster.Id, ct);
        return Sha256(JsonSerializer.Serialize(new { feature, cluster.Id, cluster.Version, cluster.Host, cluster.Port,
            cluster.Database, cluster.PostgreSqlVersion, cluster.CitusVersion, cluster.CapabilityJson, configuration }));
    }

    private async Task<string> EngineConfigurationFingerprintAsync(string feature, Guid clusterId, CancellationToken ct)
    {
        // Disabled policies are staged configuration. Include them in the activation proof so
        // enabling an already-proven policy does not either bypass or immediately stale the gate.
        var policies = await db.ClusterBackupPolicies.AsNoTracking().Where(x => x.ClusterId == clusterId)
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.Version, x.Engine, x.PhysicalRepositoryProfileId,
                x.SnapshotProviderProfileId, x.SourcePreference, x.MaxConcurrentNodeBackups,
                x.MaxConcurrentNodeBackupsPerHost, x.PerNodeProcessMax, x.PerNodeBandwidthLimitBytesPerSecond,
                x.WalArchiveWaitSeconds, x.RecoveryPointIntervalMinutes, x.SnapshotBlockTimeoutMs,
                x.SnapshotCreateSafetyMarginMs }).ToArrayAsync(ct);
        if (feature == RecoveryFeatures.PhysicalPitr)
        {
            var profiles = await db.PhysicalRepositoryProfiles.AsNoTracking().Where(x => x.IsEnabled)
                .OrderBy(x => x.Id).Select(x => new { x.Id, x.Version, x.Provider, x.RepositoryId,
                    x.StanzaNamingRule, x.ManagementMode, x.MinimumProviderVersion, x.RequiredEncryption }).ToArrayAsync(ct);
            return Sha256(JsonSerializer.Serialize(new { policies = policies.Where(x => x.Engine == BackupEngine.PhysicalPitr), profiles }));
        }
        var snapshots = await db.SnapshotProviderProfiles.AsNoTracking().Where(x => x.IsEnabled)
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.Version, x.Provider, x.ConfigurationProfileId }).ToArrayAsync(ct);
        return Sha256(JsonSerializer.Serialize(new { policies = policies.Where(x => x.Engine == BackupEngine.CoordinatedSnapshot), profiles = snapshots }));
    }

    private static bool JsonBoolean(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        return FindBoolean(document.RootElement, name);
    }
    private static bool FindBoolean(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value.ValueKind == JsonValueKind.True;
            if (FindBoolean(property.Value, name)) return true;
        }
        return false;
    }
    private static bool PhysicalCapabilityReady(string json)
    {
        using var document = JsonDocument.Parse(json);
        var exact = Descendants(document.RootElement, "exactFunctions").FirstOrDefault();
        if (exact.ValueKind != JsonValueKind.Array || !exact.EnumerateArray().Any(x =>
                PropertyString(x, "signature") == "citus_create_restore_point(text)" && PropertyBoolean(x, "available")))
            return false;
        var blockers = Descendants(document.RootElement, "safetyBlockers").FirstOrDefault();
        if (blockers.ValueKind != JsonValueKind.Array || blockers.GetArrayLength() != 0) return false;
        var reachability = Descendants(document.RootElement, "nodeReachability").FirstOrDefault();
        return reachability.ValueKind == JsonValueKind.Array && reachability.EnumerateArray().All(x => PropertyBoolean(x, "reachable"));
    }
    private static IEnumerable<JsonElement> Descendants(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) yield break;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) yield return property.Value;
            foreach (var child in Descendants(property.Value, name)) yield return child;
        }
    }
    private static string? PropertyString(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.EnumerateObject().FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is var value &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool PropertyBoolean(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.EnumerateObject().Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && x.Value.ValueKind == JsonValueKind.True);
    private static void ValidateScope(string feature, Guid? clusterId)
    {
        if (!RecoveryFeatures.All.Contains(feature)) throw new ArgumentException("Unknown recovery feature.");
        if (feature == RecoveryFeatures.Agents ? clusterId is not null : clusterId is null)
            throw new ArgumentException(feature == RecoveryFeatures.Agents ? "Agents activation is global." : "A cluster scope is required.");
    }
    private static string Scope(string feature, Guid? clusterId) => feature == RecoveryFeatures.Agents ? "global" : clusterId!.Value.ToString("N");
    private static string Sha256(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
