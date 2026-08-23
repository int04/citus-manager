using CitusManager.Cli;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryGraduationTests
{
    private static readonly string Root = FindRoot();
    private static readonly string RegistryPath = Path.Combine(Root, "docs", "backup-restore", "graduation-criteria.json");

    [Fact]
    public void Registry_is_valid_complete_and_labels_are_compiled_fail_closed_truth()
    {
        var registry = RecoveryGraduationEvaluator.Load(RegistryPath);
        Assert.Empty(RecoveryGraduationEvaluator.Validate(registry, Root));
        Assert.Equal(41, registry.Gates.Count);
        Assert.Equal("Stable", registry.CurrentMaturity[RecoveryFeatures.LogicalPortable]);
        Assert.Equal("Beta", registry.CurrentMaturity[RecoveryFeatures.PhysicalPitr]);
        Assert.Equal("Beta", registry.CurrentMaturity[RecoveryFeatures.CoordinatedSnapshot]);
        Assert.Equal(10, registry.Gates.Count(x => x.Section == "29.6"));
        Assert.Equal(10, registry.Gates.Where(x => x.Section == "29.6").Select(x => x.Id).Distinct().Count());
        Assert.DoesNotContain(registry.Gates, x => x.Criterion.Contains('*') || x.Evidence.Any(e => e.Path.Contains('*')));
    }

    [Fact]
    public void Physical_production_and_snapshot_graduation_fail_closed_today()
    {
        var registry = RecoveryGraduationEvaluator.Load(RegistryPath);
        var physical = RecoveryGraduationEvaluator.Evaluate(registry, RecoveryFeatures.PhysicalPitr, "ProductionReady", Root);
        var snapshot = RecoveryGraduationEvaluator.Evaluate(registry, RecoveryFeatures.CoordinatedSnapshot, "BetaGraduated", Root);
        Assert.False(physical.Satisfied);
        Assert.Contains("GR-PHYS-PROD-001", physical.BlockingGateIds);
        Assert.Contains("GR-PHYS-PROD-002", physical.BlockingGateIds);
        Assert.Contains("GR-PHYS-PROD-003", physical.BlockingGateIds);
        Assert.Contains("GR-PHYS-PROD-004", physical.BlockingGateIds);
        Assert.Contains("GR-PHYS-PROD-005", physical.BlockingGateIds);
        Assert.Contains("GR-PHYS-PROD-006", physical.BlockingGateIds);
        Assert.Contains("INV-10", physical.BlockingGateIds);
        Assert.False(snapshot.Satisfied);
        Assert.Contains("GR-SNAP-BETA-005", snapshot.BlockingGateIds);
    }

    [Fact]
    public void Simulated_scale_and_owner_report_cannot_satisfy_live_recovery_gates()
    {
        var registry = RecoveryGraduationEvaluator.Load(RegistryPath);
        var scale = Assert.Single(registry.Gates, x => x.Id == "GR-PHYS-PROD-002");
        Assert.Equal("simulated", scale.EvidenceLevel);
        Assert.Equal("unmet", scale.Status);
        Assert.Contains("1+50 simulation", Assert.Single(scale.Evidence).Provenance);
        Assert.DoesNotContain(registry.Gates.SelectMany(x => x.Evidence), x =>
            x.Provenance.Contains("Owner-reported", StringComparison.OrdinalIgnoreCase) && x.Reviewed);
    }

    [Fact]
    public void Removing_a_hard_invariant_or_beta_label_invalidates_registry()
    {
        var registry = RecoveryGraduationEvaluator.Load(RegistryPath);
        var missing = registry with { Gates = registry.Gates.Where(x => x.Id != "INV-07").ToArray() };
        Assert.Contains(RecoveryGraduationEvaluator.Validate(missing, Root), x => x.Contains("INV-07"));
        var graduated = registry with { CurrentMaturity = new Dictionary<string, string>(registry.CurrentMaturity) { [RecoveryFeatures.PhysicalPitr] = "ProductionReady" } };
        Assert.Contains(RecoveryGraduationEvaluator.Validate(graduated, Root), x => x.Contains("remain Beta"));
    }

    [Fact]
    public void Evidence_hash_is_verified_against_exact_file_bytes()
    {
        var registry = RecoveryGraduationEvaluator.Load(RegistryPath);
        var original = registry.Gates[0];
        var forged = original with
        {
            Status = "met",
            Evidence = [original.Evidence[0] with { Reviewed = true, Immutable = true, Sha256 = new string('0', 64) }]
        };
        var changed = registry with { Gates = [forged, .. registry.Gates.Skip(1)] };
        Assert.Contains(RecoveryGraduationEvaluator.Validate(changed, Root), x => x.Contains("hash mismatch"));
        Assert.False(RecoveryGraduationEvaluator.Evaluate(changed, RecoveryFeatures.PhysicalPitr, "ProductionReady", Root).Satisfied);
    }

    [Fact]
    public void Feature_activation_state_cannot_change_compiled_maturity()
    {
        var inactive = new RecoveryFeatureState(RecoveryFeatures.PhysicalPitr, Guid.NewGuid(), true, false, false,
            "FEATURE_NOT_ACTIVATED", null, null, null, null, false);
        var active = inactive with { Activated = true, Effective = true, ReasonCode = null };
        Assert.Equal("Beta", inactive.Maturity);
        Assert.Equal(inactive.Maturity, active.Maturity);
    }

    [Fact]
    public async Task Cli_help_is_safe_and_production_requirement_returns_documented_exit_code()
    {
        var output = new StringWriter();
        Assert.Equal(0, await GraduationCli.RunAsync(["graduation", "--help"], output, new StringWriter()));
        Assert.Contains("Exits 0 only", output.ToString());
        output.GetStringBuilder().Clear();
        var exit = await GraduationCli.RunAsync(["graduation", "check", "--require", "PhysicalPitr:ProductionReady",
            "--registry", RegistryPath, "--repository-root", Root], output, new StringWriter());
        Assert.Equal(GraduationCli.NotSatisfied, exit);
        Assert.Contains("not-satisfied", output.ToString());
    }

    private static string FindRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "CitusManager.sln"))) current = current.Parent;
        return current?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
