using System.Text.RegularExpressions;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed record PhysicalRepositoryProfileSnapshot(
    Guid ProfileId,
    int ProfileVersion,
    string Provider,
    string RepositoryId,
    string StanzaNamingRule,
    RepositoryManagementMode ManagementMode,
    string? MinimumProviderVersion,
    bool RequiredEncryption)
{
    public string ResolveStanza(Guid clusterId, string role, int groupId) =>
        PhysicalRepositoryProfileRules.ResolveStanza(StanzaNamingRule, clusterId, role, groupId);
}

public interface IPhysicalRepositoryProfileService
{
    Task<IReadOnlyList<PhysicalRepositoryProfileResponse>> ListAsync(bool includeDisabled, CancellationToken cancellationToken);
    Task<PhysicalRepositoryProfileResponse> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<PhysicalRepositoryProfileResponse> CreateAsync(SavePhysicalRepositoryProfileRequest request, Guid actorId, CancellationToken cancellationToken);
    Task<PhysicalRepositoryProfileResponse> UpdateAsync(Guid id, SavePhysicalRepositoryProfileRequest request, Guid actorId, CancellationToken cancellationToken);
    Task DeleteAsync(Guid id, Guid actorId, CancellationToken cancellationToken);
}

public sealed class PhysicalRepositoryProfileService(ControlDbContext db, IRecoveryFeatureGate featureGate) : IPhysicalRepositoryProfileService
{
    public async Task<IReadOnlyList<PhysicalRepositoryProfileResponse>> ListAsync(
        bool includeDisabled, CancellationToken cancellationToken)
    {
        var query = db.PhysicalRepositoryProfiles.AsNoTracking();
        if (!includeDisabled) query = query.Where(profile => profile.IsEnabled);
        return (await query.OrderBy(profile => profile.Name).ToListAsync(cancellationToken))
            .Select(Map).ToList();
    }

    public async Task<PhysicalRepositoryProfileResponse> GetAsync(Guid id, CancellationToken cancellationToken) =>
        Map(await db.PhysicalRepositoryProfiles.AsNoTracking()
            .SingleOrDefaultAsync(profile => profile.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Physical repository profile not found."));

    public async Task<PhysicalRepositoryProfileResponse> CreateAsync(
        SavePhysicalRepositoryProfileRequest request, Guid actorId, CancellationToken cancellationToken)
    {
        featureGate.EnsureDeploymentEnabled(RecoveryFeatures.PhysicalPitr);
        var normalized = PhysicalRepositoryProfileRules.ValidateAndNormalize(request, isCreate: true);
        var now = DateTimeOffset.UtcNow;
        var profile = new PhysicalRepositoryProfile
        {
            Name = normalized.Name,
            Provider = normalized.Provider,
            RepositoryId = normalized.RepositoryId,
            StanzaNamingRule = normalized.StanzaNamingRule,
            ManagementMode = normalized.ManagementMode,
            MinimumProviderVersion = normalized.MinimumProviderVersion,
            RequiredEncryption = normalized.RequiredEncryption,
            IsEnabled = normalized.IsEnabled,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.PhysicalRepositoryProfiles.Add(profile);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.physical-repository.create",
            "physical-repository-profile", profile.Id,
            new { profile.Name, profile.Provider, profile.RepositoryId, profile.ManagementMode, profile.IsEnabled, profile.Version }));
        await db.SaveChangesAsync(cancellationToken);
        return Map(profile);
    }

    public async Task<PhysicalRepositoryProfileResponse> UpdateAsync(
        Guid id, SavePhysicalRepositoryProfileRequest request, Guid actorId, CancellationToken cancellationToken)
    {
        featureGate.EnsureDeploymentEnabled(RecoveryFeatures.PhysicalPitr);
        var normalized = PhysicalRepositoryProfileRules.ValidateAndNormalize(request, isCreate: false);
        var profile = await db.PhysicalRepositoryProfiles.SingleOrDefaultAsync(value => value.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Physical repository profile not found.");
        PhysicalRepositoryProfileRules.ValidateExpectedVersion(profile.Version, request.Version);
        if (profile.Version == int.MaxValue)
            throw new InvalidOperationException("Physical repository profile version is exhausted.");
        if (profile.IsEnabled && !normalized.IsEnabled)
            await EnsureNoReferencesAsync(id, requireNoPolicyReferences: false, cancellationToken);

        // Setting the original value is explicit: EF emits UPDATE ... WHERE Version = expected.
        db.Entry(profile).Property(value => value.Version).OriginalValue = request.Version;
        profile.Name = normalized.Name;
        profile.Provider = normalized.Provider;
        profile.RepositoryId = normalized.RepositoryId;
        profile.StanzaNamingRule = normalized.StanzaNamingRule;
        profile.ManagementMode = normalized.ManagementMode;
        profile.MinimumProviderVersion = normalized.MinimumProviderVersion;
        profile.RequiredEncryption = normalized.RequiredEncryption;
        profile.IsEnabled = normalized.IsEnabled;
        profile.UpdatedAt = DateTimeOffset.UtcNow;
        profile.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.physical-repository.update",
            "physical-repository-profile", profile.Id,
            new { profile.Name, profile.Provider, profile.RepositoryId, profile.ManagementMode, profile.IsEnabled, profile.Version }));
        await db.SaveChangesAsync(cancellationToken);
        return Map(profile);
    }

    public async Task DeleteAsync(Guid id, Guid actorId, CancellationToken cancellationToken)
    {
        var profile = await db.PhysicalRepositoryProfiles.SingleOrDefaultAsync(value => value.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException("Physical repository profile not found.");
        await EnsureNoReferencesAsync(id, requireNoPolicyReferences: true, cancellationToken);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.physical-repository.delete",
            "physical-repository-profile", profile.Id,
            new { profile.Name, profile.Provider, profile.RepositoryId, profile.Version }));
        db.PhysicalRepositoryProfiles.Remove(profile);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureNoReferencesAsync(
        Guid id, bool requireNoPolicyReferences, CancellationToken cancellationToken)
    {
        var policyIds = await db.ClusterBackupPolicies
            .Where(policy => policy.PhysicalRepositoryProfileId == id)
            .Select(policy => policy.Id)
            .ToListAsync(cancellationToken);
        var activePolicy = await db.ClusterBackupPolicies.AnyAsync(policy =>
            policy.PhysicalRepositoryProfileId == id && policy.Engine == Domain.BackupEngine.PhysicalPitr && policy.IsEnabled,
            cancellationToken);
        var activeRuns = await db.BackupRuns.AsNoTracking().Where(run =>
            run.Engine == Domain.BackupEngine.PhysicalPitr &&
            (run.Status == BackupRunStatus.Queued || run.Status == BackupRunStatus.Running ||
             run.Status == BackupRunStatus.RetryScheduled || run.Status == BackupRunStatus.Cancelling))
            .Select(run => new { run.PolicyId, run.PolicySnapshotJson })
            .ToListAsync(cancellationToken);
        var activeRun = activeRuns.Any(run =>
            (run.PolicyId.HasValue && policyIds.Contains(run.PolicyId.Value)) ||
            PhysicalRepositoryProfileRules.SnapshotReferencesProfile(run.PolicySnapshotJson, id));
        var anyPolicy = requireNoPolicyReferences && policyIds.Count > 0;
        PhysicalRepositoryProfileRules.EnsureReferenceMutationAllowed(activePolicy, activeRun, anyPolicy);
    }

    internal static PhysicalRepositoryProfileResponse Map(PhysicalRepositoryProfile profile) => new(
        profile.Id, profile.Name, profile.Provider, profile.RepositoryId,
        profile.StanzaNamingRule ?? string.Empty, profile.ManagementMode,
        profile.MinimumProviderVersion, profile.RequiredEncryption,
        profile.IsEnabled, profile.Version, profile.CreatedAt, profile.UpdatedAt);
}

internal sealed record NormalizedPhysicalRepositoryProfile(
    string Name,
    string Provider,
    string RepositoryId,
    string StanzaNamingRule,
    RepositoryManagementMode ManagementMode,
    string? MinimumProviderVersion,
    bool RequiredEncryption,
    bool IsEnabled);

internal static partial class PhysicalRepositoryProfileRules
{
    internal const string Provider = "PgBackRest";
    private const int MaximumStanzaLength = 64;
    private static readonly string[] RequiredTokens = ["{clusterId}", "{role}", "{groupId}"];

    internal static NormalizedPhysicalRepositoryProfile ValidateAndNormalize(
        SavePhysicalRepositoryProfileRequest request, bool isCreate)
    {
        if (request.UnsupportedFields is { Count: > 0 })
            throw new ArgumentException("Physical repository profiles accept metadata fields only; unsupported configuration or secret fields were supplied.");
        if (!isCreate && request.Version < 1)
            throw new ArgumentException("A positive profile version is required for an update.", nameof(request.Version));
        if (isCreate && request.Version != 0)
            throw new ArgumentException("A new profile must use version zero.", nameof(request.Version));
        if (!string.Equals(request.Provider, Provider, StringComparison.Ordinal))
            throw new ArgumentException("Only the allowlisted PgBackRest provider is supported.", nameof(request.Provider));
        if (!Enum.IsDefined(request.ManagementMode))
            throw new ArgumentException("Unknown repository management mode.", nameof(request.ManagementMode));

        var name = NormalizeName(request.Name);
        var repositoryId = NormalizeRepositoryId(request.RepositoryId);
        var stanzaRule = NormalizeStanzaRule(request.StanzaNamingRule);
        var minimumVersion = NormalizeMinimumVersion(request.MinimumProviderVersion);
        return new(name, Provider, repositoryId, stanzaRule, request.ManagementMode,
            minimumVersion, request.RequiredEncryption, request.IsEnabled);
    }

    internal static PhysicalRepositoryProfileSnapshot CreateSnapshot(PhysicalRepositoryProfile profile)
    {
        if (profile.Id == Guid.Empty || profile.Version < 1 || !profile.IsEnabled)
            throw new InvalidOperationException("An enabled, persisted physical repository profile is required.");
        var normalized = ValidateAndNormalize(new SavePhysicalRepositoryProfileRequest
        {
            Name = profile.Name,
            Provider = profile.Provider,
            RepositoryId = profile.RepositoryId,
            StanzaNamingRule = profile.StanzaNamingRule ?? string.Empty,
            ManagementMode = profile.ManagementMode,
            MinimumProviderVersion = profile.MinimumProviderVersion,
            RequiredEncryption = profile.RequiredEncryption,
            IsEnabled = profile.IsEnabled,
            Version = profile.Version
        }, isCreate: false);
        return new(profile.Id, profile.Version, normalized.Provider, normalized.RepositoryId,
            normalized.StanzaNamingRule, normalized.ManagementMode, normalized.MinimumProviderVersion,
            normalized.RequiredEncryption);
    }

    internal static string ResolveStanza(string rule, Guid clusterId, string role, int groupId)
    {
        var normalizedRule = NormalizeStanzaRule(rule);
        if (clusterId == Guid.Empty) throw new ArgumentException("Cluster ID is required.", nameof(clusterId));
        if (groupId < 0) throw new ArgumentOutOfRangeException(nameof(groupId));
        var normalizedRole = role switch
        {
            "coordinator" => "coordinator",
            "worker" => "worker",
            _ => throw new ArgumentException("Role must be coordinator or worker.", nameof(role))
        };
        var stanza = normalizedRule
            .Replace("{clusterId}", clusterId.ToString("N"), StringComparison.Ordinal)
            .Replace("{role}", normalizedRole, StringComparison.Ordinal)
            .Replace("{groupId}", groupId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (stanza.Length > MaximumStanzaLength || !StanzaRegex().IsMatch(stanza))
            throw new ArgumentException("The stanza naming rule resolves outside the pgBackRest stanza allowlist.", nameof(rule));
        return stanza;
    }

    internal static void ValidateExpectedVersion(int actual, int expected)
    {
        if (expected != actual)
            throw new DbUpdateConcurrencyException("Physical repository profile was changed by another administrator.");
    }

    internal static void EnsureReferenceMutationAllowed(bool activePolicy, bool activeRun, bool anyPolicy)
    {
        if (activePolicy)
            throw new InvalidOperationException("Physical repository profile is referenced by an enabled physical backup policy.");
        if (activeRun)
            throw new InvalidOperationException("Physical repository profile is referenced by an active physical backup run.");
        if (anyPolicy)
            throw new InvalidOperationException("Physical repository profile is still referenced by a backup policy.");
    }

    internal static bool SnapshotReferencesProfile(string json, Guid profileId)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<BackupPolicySnapshot>(json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return snapshot?.PhysicalRepository?.ProfileId == profileId;
        }
        catch (JsonException)
        {
            // An unreadable active physical snapshot cannot prove that the profile is unused.
            return true;
        }
    }

    private static string NormalizeName(string value)
    {
        var result = value?.Trim() ?? string.Empty;
        if (result.Length is < 1 or > 120 || result.Any(character => char.IsControl(character) || character is '/' or '\\'))
            throw new ArgumentException("Profile name is invalid.", nameof(value));
        return result;
    }

    private static string NormalizeRepositoryId(string value)
    {
        var result = value?.Trim() ?? string.Empty;
        if (!RepositoryIdRegex().IsMatch(result) || result.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Repository ID must be a non-path identifier using letters, numbers, dot, underscore, or hyphen.", nameof(value));
        return result;
    }

    private static string NormalizeStanzaRule(string value)
    {
        var result = value?.Trim() ?? string.Empty;
        if (result.Length is < 1 or > 128 || result.Any(char.IsControl) || result.IndexOfAny(['/', '\\', ':', ';', '"', '\'']) >= 0)
            throw new ArgumentException("Stanza naming rule contains unsafe characters.", nameof(value));
        foreach (var token in RequiredTokens)
            if (result.Split(token, StringSplitOptions.None).Length != 2)
                throw new ArgumentException($"Stanza naming rule must contain {token} exactly once.", nameof(value));
        var literalsOnly = RequiredTokens.Aggregate(result,
            (current, token) => current.Replace(token, string.Empty, StringComparison.Ordinal));
        if (!StanzaLiteralRegex().IsMatch(literalsOnly))
            throw new ArgumentException("Stanza naming rule contains an unknown token or unsafe literal.", nameof(value));
        // Verify the maximum supported values cannot overflow or produce an unsafe stanza.
        _ = ResolveExpanded(result, new string('f', 32), "coordinator", int.MaxValue);
        return result;
    }

    private static string ResolveExpanded(string rule, string clusterId, string role, int groupId)
    {
        var stanza = rule.Replace("{clusterId}", clusterId, StringComparison.Ordinal)
            .Replace("{role}", role, StringComparison.Ordinal)
            .Replace("{groupId}", groupId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (stanza.Length > MaximumStanzaLength || !StanzaRegex().IsMatch(stanza))
            throw new ArgumentException("Stanza naming rule can resolve outside the pgBackRest stanza allowlist.", nameof(rule));
        return stanza;
    }

    private static string? NormalizeMinimumVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = value.Trim();
        if (!ProviderVersionRegex().IsMatch(result) || !System.Version.TryParse(result, out var parsed) || parsed.Major < 1)
            throw new ArgumentException("Minimum provider version must be a numeric pgBackRest version such as 2.50 or 2.50.1.", nameof(value));
        return result;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryIdRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex StanzaRegex();

    [GeneratedRegex("^[a-z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex StanzaLiteralRegex();

    [GeneratedRegex("^[0-9]+\\.[0-9]+(?:\\.[0-9]+){0,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderVersionRegex();
}
