using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class RetentionPlannerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-08-22T00:00:00Z");

    [Fact]
    public void Shared_full_diff_incremental_and_wal_dependencies_are_kept_for_retained_point()
    {
        var f = Fixture();
        var plan = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        Assert.Contains("full", plan.KeptBackupSetIds);
        Assert.Contains("diff", plan.KeptBackupSetIds);
        Assert.Contains("incr", plan.KeptBackupSetIds);
        Assert.Contains("0002", plan.KeptWalSegments);
        var old = Assert.Single(plan.Candidates);
        Assert.DoesNotContain("full", old.BackupSetIds);
        Assert.DoesNotContain("0002", old.WalSegments);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Pin_or_legal_hold_forces_retention(bool pin, bool hold)
    {
        var f = Fixture(oldPinned: pin, oldHeld: hold);
        var plan = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        Assert.Equal(2, plan.RetainedPointIds.Count);
        Assert.Empty(plan.Candidates);
    }

    [Fact]
    public void Missing_ancestor_or_WAL_evidence_blocks_execution_and_never_claims_safe()
    {
        var f = Fixture();
        var broken = f.Inventory with { BackupSets = f.Inventory.BackupSets.Where(x => x.Id != "full").ToArray() };
        var plan = ClusterAwareRetentionPlanner.Build(f.Policy, broken, Now);
        Assert.Contains("MissingBackupSet", plan.GlobalBlockers);
        var walBroken = f.Inventory with { BackupSets = f.Inventory.BackupSets.Select(x => x with { WalSegments = [] }).ToArray() };
        var walPlan = ClusterAwareRetentionPlanner.Build(f.Policy, walBroken, Now);
        Assert.Contains("RetainedWalMissing", walPlan.GlobalBlockers);
        Assert.Equal("ExternalWalMissing", ExternalRetentionDriftDetector.Detect(walBroken)[f.Inventory.Points[0].Id]);
    }

    [Fact]
    public void Dry_run_is_deterministic_and_does_not_mutate_input()
    {
        var f = Fixture(); var before = f.Inventory.BackupSets.Count;
        var a = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        var b = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        Assert.Equal(a.PlanHash, b.PlanHash); Assert.Equal(before, f.Inventory.BackupSets.Count);
    }

    [Fact]
    public void Scope_and_inventory_drift_fail_closed()
    {
        var f = Fixture(); var dry = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        var plan = Approved(dry);
        Assert.Throws<InvalidOperationException>(() => RetentionExecutionGuard.Validate(f.Policy, plan, dry, "BAD", Now));
        Assert.Throws<InvalidOperationException>(() => ClusterAwareRetentionPlanner.Build(f.Policy,
            f.Inventory with { RepositoryId = "foreign" }, Now));
    }

    [Fact]
    public void Manager_control_and_two_distinct_approvers_are_mandatory()
    {
        var f = Fixture(); var dry = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        var plan = Approved(dry); plan.SecondApprovedBy = plan.FirstApprovedBy;
        Assert.Throws<InvalidOperationException>(() => RetentionExecutionGuard.Validate(f.Policy, plan, dry, dry.InventoryFingerprint, Now));
        plan.SecondApprovedBy = Guid.NewGuid();
        f.Policy.ManagementMode = RepositoryManagementMode.ExternalRetention;
        Assert.Throws<InvalidOperationException>(() => RetentionExecutionGuard.Validate(f.Policy, plan, dry, dry.InventoryFingerprint, Now));
    }

    [Fact]
    public void Non_full_without_authoritative_parent_is_blocked()
    {
        var f = Fixture();
        var forged = f.Inventory with { BackupSets = f.Inventory.BackupSets.Select(x =>
            x.Id == "incr" ? x with { ParentId = null } : x).ToArray() };
        var plan = ClusterAwareRetentionPlanner.Build(f.Policy, forged, Now);
        Assert.Contains("BackupAncestryMissing", plan.GlobalBlockers);
    }

    [Fact]
    public void Same_fenced_executing_plan_can_reconcile_after_restart_but_other_states_cannot()
    {
        var f = Fixture(); var dry = ClusterAwareRetentionPlanner.Build(f.Policy, f.Inventory, Now);
        var plan = Approved(dry); plan.Status = RetentionPlanStatus.Executing; plan.MutationFencedAt = Now.AddMinutes(-1);
        RetentionExecutionGuard.Validate(f.Policy, plan, dry, dry.InventoryFingerprint, Now);
        plan.Status = RetentionPlanStatus.RecoveryRequired;
        Assert.Throws<InvalidOperationException>(() => RetentionExecutionGuard.Validate(f.Policy, plan, dry, dry.InventoryFingerprint, Now));
    }

    [Fact]
    public void Wal_readback_is_exact_and_bounded_not_archive_range_inference()
    {
        var one = "18-1:1:7777777777777777777:000000010000000000000001:000000010000000000000001:1:" + new string('A', 64);
        Assert.False(RetentionWalReadbackRules.Exact([one], []));
        Assert.True(RetentionWalReadbackRules.Exact([one], [one]));
        var tooMany = Enumerable.Range(1, 101).Select(i => $"{1:X8}{0:X8}{i:X8}").ToArray();
        Assert.Throws<InvalidOperationException>(() => RetentionWalReadbackRules.Bound(tooMany));
    }

    [Fact]
    public void Fifty_group_graph_remains_one_pass_and_exact()
    {
        var cluster = Guid.NewGuid(); var repo = Guid.NewGuid();
        var sets = Enumerable.Range(0, 50).Select(i => new RetentionBackupSet($"f{i}", i, PhysicalBackupType.Full, null, 10, true, [$"w{i}"])).ToArray();
        var point = new RetentionPoint(Guid.NewGuid(), Now, BackupRestorability.RestoreDrillPassed,
            sets.Select(x => x.Id).ToArray(), sets.SelectMany(x => x.WalSegments).ToArray(), true, 2, true, false, false, false);
        var policy = Policy(cluster, repo);
        var plan = ClusterAwareRetentionPlanner.Build(policy, new(cluster, repo, "repo", "stanza", "topology", [point], sets), Now);
        Assert.Equal(50, plan.KeptBackupSetIds.Count); Assert.Equal(50, plan.KeptWalSegments.Count);
    }

    private static RecoveryRetentionPlan Approved(RetentionDryRun dry) => new()
    {
        Status = RetentionPlanStatus.Approved, PlanHash = dry.PlanHash, InventoryFingerprint = dry.InventoryFingerprint,
        ExpiresAt = Now.AddMinutes(5), FirstApprovedBy = Guid.NewGuid(), SecondApprovedBy = Guid.NewGuid(),
        AuthorizationHash = new('A', 64)
    };

    private static (RecoveryRetentionPolicy Policy, RetentionInventory Inventory) Fixture(bool oldPinned = false, bool oldHeld = false)
    {
        var cluster = Guid.NewGuid(); var repo = Guid.NewGuid();
        var sets = new[]
        {
            new RetentionBackupSet("full", 0, PhysicalBackupType.Full, null, 100, true, ["0001"]),
            new RetentionBackupSet("diff", 0, PhysicalBackupType.Differential, "full", 50, true, ["0002"]),
            new RetentionBackupSet("incr", 0, PhysicalBackupType.Incremental, "diff", 25, true, ["0003"]),
            new RetentionBackupSet("old", 0, PhysicalBackupType.Full, null, 80, true, ["0000"])
        };
        var points = new[]
        {
            new RetentionPoint(Guid.NewGuid(), Now.AddDays(-1), BackupRestorability.RestoreDrillPassed,
                ["incr"], ["0002", "0003"], true, 2, true, false, false, false),
            new RetentionPoint(Guid.NewGuid(), Now.AddDays(-90), BackupRestorability.RecoverySetValidated,
                ["old", "full"], ["0000", "0002"], true, 1, false, false, oldPinned, oldHeld)
        };
        return (Policy(cluster, repo), new(cluster, repo, "repo", "stanza", "topology", points, sets));
    }

    private static RecoveryRetentionPolicy Policy(Guid cluster, Guid repo) => new()
    {
        ClusterId = cluster, RepositoryProfileId = repo, RepositoryId = "repo", Stanza = "stanza",
        MinimumPoints = 1, MaximumAgeDays = 30, ManagementMode = RepositoryManagementMode.ManagerControlled,
        ManagerExpirationEnabled = true
    };
}
