using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;

namespace CitusManager.Services;

public static class RecoveryMaturityCatalog
{
    public const string LogicalPortable = "Stable";
    public const string PhysicalPitr = "Beta";
    public const string CoordinatedSnapshot = "Beta";

    public static string ForFeature(string feature) => feature switch
    {
        RecoveryFeatures.LogicalPortable => LogicalPortable,
        RecoveryFeatures.PhysicalPitr => PhysicalPitr,
        RecoveryFeatures.CoordinatedSnapshot => CoordinatedSnapshot,
        RecoveryFeatures.Agents => "Beta",
        _ => throw new ArgumentException("Unknown recovery feature.", nameof(feature))
    };
}

public sealed record GraduationRegistry(
    int SchemaVersion,
    string RegistryId,
    IReadOnlyDictionary<string, string> CurrentMaturity,
    IReadOnlyList<GraduationGate> Gates);

public sealed record GraduationGate(
    string Id,
    string Section,
    string Feature,
    string RequiredFor,
    string Criterion,
    string EvidenceLevel,
    string Status,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<GraduationEvidence> Evidence,
    string Owner,
    string Action);

public sealed record GraduationEvidence(string Path, string? Sha256, bool Reviewed, bool Immutable, string Provenance);
public sealed record GraduationCheckResult(bool Satisfied, string Feature, string Maturity,
    IReadOnlyList<string> BlockingGateIds, IReadOnlyList<string> Errors);

public static class RecoveryGraduationEvaluator
{
    private static readonly string[] RequiredHardInvariants =
        ["INV-01", "INV-02", "INV-03", "INV-04", "INV-05", "INV-06", "INV-07", "INV-08", "INV-09", "INV-10"];
    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
        { "met", "unmet", "manual-review", "not-applicable" };
    private static readonly HashSet<string> Levels = new(StringComparer.Ordinal)
        { "source-reviewed", "unit-tested", "simulated", "live-production-like", "operator-attested", "none" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static GraduationRegistry Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return JsonSerializer.Deserialize<GraduationRegistry>(bytes, Json)
            ?? throw new InvalidDataException("Graduation registry is empty.");
    }

    public static GraduationCheckResult Evaluate(GraduationRegistry registry, string feature, string maturity,
        string repositoryRoot)
    {
        var errors = Validate(registry, repositoryRoot).ToList();
        if (!registry.CurrentMaturity.TryGetValue(feature, out var current))
            errors.Add($"Unknown feature '{feature}'.");
        var required = registry.Gates.Where(x => x.Feature == feature && x.RequiredFor == maturity).ToArray();
        if (required.Length == 0) errors.Add($"No gates define {feature}:{maturity}.");
        var byId = registry.Gates.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var closure = new Dictionary<string, GraduationGate>(StringComparer.Ordinal);
        var pending = new Stack<GraduationGate>(required);
        while (pending.TryPop(out var gate))
        {
            if (!closure.TryAdd(gate.Id, gate)) continue;
            foreach (var dependency in gate.Dependencies)
                if (byId.TryGetValue(dependency, out var dependedOn)) pending.Push(dependedOn);
        }
        var blockers = closure.Values.Where(x => x.Status != "met" || !EvidenceIsGraduationGrade(x))
            .Select(x => x.Id).Order(StringComparer.Ordinal).ToArray();
        // Current labels are designations, not proof. Requiring a maturity always evaluates exact evidence.
        _ = current;
        return new(errors.Count == 0 && blockers.Length == 0, feature, maturity, blockers, errors);
    }

    public static IReadOnlyList<string> Validate(GraduationRegistry registry, string repositoryRoot)
    {
        var errors = new List<string>();
        if (registry.SchemaVersion != 1) errors.Add("schemaVersion must be 1.");
        if (string.IsNullOrWhiteSpace(registry.RegistryId)) errors.Add("registryId is required.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gate in registry.Gates)
        {
            if (!ids.Add(gate.Id)) errors.Add($"Duplicate gate id: {gate.Id}");
            if (gate.Id.Contains('*') || gate.Criterion.Contains('*')) errors.Add($"Wildcard claim forbidden: {gate.Id}");
            if (!Statuses.Contains(gate.Status)) errors.Add($"Invalid status: {gate.Id}");
            if (!Levels.Contains(gate.EvidenceLevel)) errors.Add($"Invalid evidence level: {gate.Id}");
            if (string.IsNullOrWhiteSpace(gate.Owner) || string.IsNullOrWhiteSpace(gate.Action)) errors.Add($"Owner/action missing: {gate.Id}");
            foreach (var evidence in gate.Evidence)
            {
                if (Path.IsPathRooted(evidence.Path) || evidence.Path.Contains('*')) { errors.Add($"Unsafe evidence path: {gate.Id}"); continue; }
                var full = Path.GetFullPath(Path.Combine(repositoryRoot, evidence.Path.Replace('/', Path.DirectorySeparatorChar)));
                var root = Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                {
                    errors.Add($"Missing evidence path: {gate.Id}:{evidence.Path}");
                    continue;
                }
                if (evidence.Sha256 is not null)
                {
                    if (evidence.Sha256.Length != 64 || evidence.Sha256.Any(x => !Uri.IsHexDigit(x)))
                        errors.Add($"Invalid evidence hash: {gate.Id}");
                    else
                    {
                        using var stream = File.OpenRead(full);
                        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
                        if (!actual.Equals(evidence.Sha256, StringComparison.OrdinalIgnoreCase))
                            errors.Add($"Evidence hash mismatch: {gate.Id}:{evidence.Path}");
                    }
                }
            }
        }
        foreach (var gate in registry.Gates)
            foreach (var dependency in gate.Dependencies)
                if (!ids.Contains(dependency)) errors.Add($"Unknown dependency: {gate.Id}->{dependency}");
        foreach (var invariant in RequiredHardInvariants)
            if (!ids.Contains(invariant)) errors.Add($"Required hard invariant missing: {invariant}");
        if (registry.Gates.Count(x => x.Section == "29.1") != 8 || registry.Gates.Count(x => x.Section == "29.2") != 5 ||
            registry.Gates.Count(x => x.Section == "29.3") != 7 || registry.Gates.Count(x => x.Section == "29.4") != 6 ||
            registry.Gates.Count(x => x.Section == "29.5") != 5 || registry.Gates.Count(x => x.Section == "29.6") != 10)
            errors.Add("Registry must contain every exact section 29.1-29.6 criterion.");
        if (registry.CurrentMaturity.GetValueOrDefault(RecoveryFeatures.PhysicalPitr) != RecoveryMaturityCatalog.PhysicalPitr)
            errors.Add("PhysicalPitr maturity must remain Beta in this release.");
        if (registry.CurrentMaturity.GetValueOrDefault(RecoveryFeatures.CoordinatedSnapshot) != RecoveryMaturityCatalog.CoordinatedSnapshot)
            errors.Add("CoordinatedSnapshot maturity must remain Beta in this release.");
        if (registry.CurrentMaturity.GetValueOrDefault(RecoveryFeatures.LogicalPortable) != RecoveryMaturityCatalog.LogicalPortable)
            errors.Add("LogicalPortable maturity differs from the compiled release label.");
        return errors;
    }

    private static bool EvidenceIsGraduationGrade(GraduationGate gate) =>
        gate.Evidence.Any(x => x.Reviewed && x.Immutable && x.Sha256 is not null);
}
