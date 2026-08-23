using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryFeatureGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 23, 3, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Fresh_safe_defaults_allow_logical_and_fail_closed_for_beta_engines_and_agents()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster); await db.SaveChangesAsync();
        var gate = Gate(db, new(), new());

        Assert.True((await gate.GetAsync(RecoveryFeatures.LogicalPortable, cluster.Id, default)).Effective);
        var physical = await gate.GetAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, default);
        var snapshot = await gate.GetAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, default);
        var agents = await gate.GetAsync(RecoveryFeatures.Agents, null, default);
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", physical.ReasonCode);
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", snapshot.ReasonCode);
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", agents.ReasonCode);
    }

    [Fact]
    public async Task Config_true_requires_exact_current_preflight_and_admin_activation_then_persists()
    {
        var database = Guid.NewGuid().ToString(); Guid clusterId;
        await using (var db = Db(database))
        {
            var cluster = Cluster(); clusterId = cluster.Id; db.Clusters.Add(cluster); await db.SaveChangesAsync();
            var gate = Gate(db, new() { PhysicalPitr = true }, new());
            Assert.Equal("FEATURE_NOT_PREFLIGHTED", (await gate.GetAsync(RecoveryFeatures.PhysicalPitr, clusterId, default)).ReasonCode);
            var proof = await gate.PreflightAsync(RecoveryFeatures.PhysicalPitr, clusterId, Guid.NewGuid(), default);
            Assert.False(proof.Effective);
            await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() => gate.ActivateAsync(
                RecoveryFeatures.PhysicalPitr, clusterId, new string('0', 64), proof.ProofVersion!.Value, Guid.NewGuid(), default));
            var active = await gate.ActivateAsync(RecoveryFeatures.PhysicalPitr, clusterId,
                proof.ProofHash!, proof.ProofVersion!.Value, Guid.NewGuid(), default);
            Assert.True(active.Effective);
            Assert.Contains(db.AuditEvents, x => x.Action == "recovery-feature.activate");
        }
        await using (var restarted = Db(database))
        {
            Assert.True((await Gate(restarted, new() { PhysicalPitr = true }, new())
                .GetAsync(RecoveryFeatures.PhysicalPitr, clusterId, default)).Effective);
        }
    }

    [Fact]
    public async Task Deployment_override_and_capability_drift_invalidate_durable_activation()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster); await db.SaveChangesAsync();
        var enabled = Gate(db, new() { CoordinatedSnapshot = true }, new());
        var proof = await enabled.PreflightAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, Guid.NewGuid(), default);
        await enabled.ActivateAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, proof.ProofHash!, 1, Guid.NewGuid(), default);
        cluster.CapabilityJson = "{\"capability\":{\"supportsCoordinatedSnapshot\":false},\"topologyFingerprint\":\"drift\"}";
        cluster.Version++; await db.SaveChangesAsync();
        Assert.Equal("FEATURE_PREFLIGHT_STALE", (await enabled.GetAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, default)).ReasonCode);

        var disabled = Gate(db, new() { CoordinatedSnapshot = false }, new());
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", (await disabled.GetAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, default)).ReasonCode);
    }

    [Fact]
    public async Task Agent_activation_is_global_idempotent_and_deactivation_blocks_new_trust()
    {
        await using var db = Db(); var gate = Gate(db, new(), new() { Enabled = true, TrustBootstrapFingerprint = new string('a', 64) }); var actor = Guid.NewGuid();
        var proof = await gate.PreflightAsync(RecoveryFeatures.Agents, null, actor, default);
        await gate.ActivateAsync(RecoveryFeatures.Agents, null, proof.ProofHash!, 1, actor, default);
        var auditCount = await db.AuditEvents.CountAsync(x => x.Action == "recovery-feature.activate");
        await gate.ActivateAsync(RecoveryFeatures.Agents, null, proof.ProofHash!, 1, actor, default);
        Assert.Equal(auditCount, await db.AuditEvents.CountAsync(x => x.Action == "recovery-feature.activate"));
        await gate.DeactivateAsync(RecoveryFeatures.Agents, null, actor, default);
        var error = await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() => gate.EnsureAgentsNewWorkAllowedAsync(default));
        Assert.Equal("FEATURE_NOT_ACTIVATED", error.Code);
    }

    [Fact]
    public async Task Agent_config_true_alone_cannot_bypass_trust_bootstrap()
    {
        await using var db = Db(); var gate = Gate(db, new(), new() { Enabled = true });
        var error = await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() =>
            gate.PreflightAsync(RecoveryFeatures.Agents, null, Guid.NewGuid(), default));
        Assert.Equal("FEATURE_TRUST_BOOTSTRAP_MISSING", error.Code);
    }

    [Fact]
    public async Task Empty_actor_is_rejected_for_activate_and_deactivate()
    {
        await using var db = Db(); var cluster = Cluster(); db.Add(cluster); await db.SaveChangesAsync();
        var gate = Gate(db, new() { PhysicalPitr = true }, new());
        var proof = await gate.PreflightAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, Guid.NewGuid(), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.ActivateAsync(RecoveryFeatures.PhysicalPitr,
            cluster.Id, proof.ProofHash!, proof.ProofVersion!.Value, Guid.Empty, default));
        await gate.ActivateAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, proof.ProofHash!, proof.ProofVersion!.Value, Guid.NewGuid(), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gate.DeactivateAsync(RecoveryFeatures.PhysicalPitr,
            cluster.Id, Guid.Empty, default));
    }

    [Fact]
    public async Task Repreflight_increments_proof_version_and_rejects_old_tuple()
    {
        await using var db = Db(); var cluster = Cluster(); db.Add(cluster); await db.SaveChangesAsync();
        var gate = Gate(db, new() { PhysicalPitr = true }, new());
        var first = await gate.PreflightAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, Guid.NewGuid(), default);
        var second = await gate.PreflightAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, Guid.NewGuid(), default);
        Assert.Equal(first.ProofVersion + 1, second.ProofVersion);
        var error = await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() => gate.ActivateAsync(
            RecoveryFeatures.PhysicalPitr, cluster.Id, first.ProofHash!, first.ProofVersion!.Value, Guid.NewGuid(), default));
        Assert.Equal("FEATURE_PREFLIGHT_STALE", error.Code);
    }

    [Fact]
    public async Task Physical_repository_and_policy_drift_invalidate_activation()
    {
        await using var db = Db(); var cluster = Cluster(); var repo = Repository();
        var policy = new ClusterBackupPolicy { ClusterId = cluster.Id, IsEnabled = true, Engine = BackupEngine.PhysicalPitr,
            PhysicalRepositoryProfileId = repo.Id, Version = 1 };
        db.AddRange(cluster, repo, policy); await db.SaveChangesAsync();
        var gate = Gate(db, new() { PhysicalPitr = true }, new());
        await Activate(gate, RecoveryFeatures.PhysicalPitr, cluster.Id);
        repo.Version++; await db.SaveChangesAsync();
        Assert.Equal("FEATURE_PREFLIGHT_STALE", (await gate.GetAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, default)).ReasonCode);
        await Activate(gate, RecoveryFeatures.PhysicalPitr, cluster.Id);
        policy.PhysicalRepositoryProfileId = Guid.NewGuid(); policy.Version++; await db.SaveChangesAsync();
        Assert.Equal("FEATURE_PREFLIGHT_STALE", (await gate.GetAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, default)).ReasonCode);
        await Activate(gate, RecoveryFeatures.PhysicalPitr, cluster.Id);
        repo.IsEnabled = false; repo.Version++; await db.SaveChangesAsync();
        Assert.Equal("FEATURE_PREFLIGHT_STALE", (await gate.GetAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, default)).ReasonCode);
    }

    [Fact]
    public async Task Staged_disabled_physical_policy_is_covered_by_activation_proof()
    {
        await using var db = Db(); var cluster = Cluster(); var repo = Repository();
        var policy = new ClusterBackupPolicy
        {
            ClusterId = cluster.Id,
            IsEnabled = false,
            Engine = BackupEngine.PhysicalPitr,
            PhysicalRepositoryProfileId = repo.Id,
            Version = 1
        };
        db.AddRange(cluster, repo, policy); await db.SaveChangesAsync();
        var gate = Gate(db, new() { PhysicalPitr = true }, new());
        await Activate(gate, RecoveryFeatures.PhysicalPitr, cluster.Id);

        policy.PhysicalRepositoryProfileId = Guid.NewGuid();
        policy.Version++;
        await db.SaveChangesAsync();

        Assert.Equal("FEATURE_PREFLIGHT_STALE",
            (await gate.GetAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, default)).ReasonCode);
    }

    [Fact]
    public async Task Enabling_a_staged_policy_does_not_stale_its_activation_proof()
    {
        await using var db = Db(); var cluster = Cluster(); var repo = Repository();
        var policy = new ClusterBackupPolicy
        {
            ClusterId = cluster.Id,
            IsEnabled = false,
            Engine = BackupEngine.PhysicalPitr,
            PhysicalRepositoryProfileId = repo.Id,
            Version = 1
        };
        db.AddRange(cluster, repo, policy); await db.SaveChangesAsync();
        var gate = Gate(db, new() { PhysicalPitr = true }, new());
        await Activate(gate, RecoveryFeatures.PhysicalPitr, cluster.Id);

        policy.IsEnabled = true;
        policy.Version++;
        await db.SaveChangesAsync();

        var state = await gate.GetAsync(RecoveryFeatures.PhysicalPitr, cluster.Id, default);
        Assert.True(state.Effective);
        Assert.Null(state.ReasonCode);
    }

    [Fact]
    public async Task Snapshot_provider_and_policy_drift_invalidate_activation()
    {
        await using var db = Db(); var cluster = Cluster();
        var provider = new SnapshotProviderProfile { Name = "aws", Provider = "AwsEbs", ConfigurationProfileId = "p1", IsEnabled = true, Version = 1 };
        var policy = new ClusterBackupPolicy { ClusterId = cluster.Id, IsEnabled = true, Engine = BackupEngine.CoordinatedSnapshot,
            SnapshotProviderProfileId = provider.Id, Version = 1 };
        db.AddRange(cluster, provider, policy); await db.SaveChangesAsync();
        var gate = Gate(db, new() { CoordinatedSnapshot = true }, new());
        await Activate(gate, RecoveryFeatures.CoordinatedSnapshot, cluster.Id);
        provider.ConfigurationProfileId = "p2"; provider.Version++; await db.SaveChangesAsync();
        Assert.Equal("FEATURE_PREFLIGHT_STALE", (await gate.GetAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, default)).ReasonCode);
        await Activate(gate, RecoveryFeatures.CoordinatedSnapshot, cluster.Id);
        policy.SnapshotProviderProfileId = Guid.NewGuid(); policy.Version++; await db.SaveChangesAsync();
        Assert.Equal("FEATURE_PREFLIGHT_STALE", (await gate.GetAsync(RecoveryFeatures.CoordinatedSnapshot, cluster.Id, default)).ReasonCode);
    }

    private static async Task Activate(RecoveryFeatureGate gate, string feature, Guid clusterId)
    {
        var proof = await gate.PreflightAsync(feature, clusterId, Guid.NewGuid(), default);
        await gate.ActivateAsync(feature, clusterId, proof.ProofHash!, proof.ProofVersion!.Value, Guid.NewGuid(), default);
    }

    private static RecoveryFeatureGate Gate(ControlDbContext db, BackupEngineFeatureOptions engines, AgentFeatureOptions agents) =>
        new(db, Options.Create(engines), Options.Create(agents), new FixedTime(Now));

    private static ClusterProfile Cluster() => new()
    {
        Name = "c", Host = "coordinator", Database = "postgres", PostgreSqlVersion = "18.1", CitusVersion = "14.2",
        LastCheckedAt = Now.AddMinutes(-1), CapabilityJson =
            "{\"capability\":{\"supportsCoordinatedSnapshot\":true,\"exactFunctions\":[{\"signature\":\"citus_create_restore_point(text)\",\"available\":true}],\"safetyBlockers\":[],\"nodeReachability\":[{\"reachable\":true}]},\"topologyFingerprint\":\"abc\"}"
    };
    private static PhysicalRepositoryProfile Repository() => new()
    {
        Name = "repo", Provider = "PgBackRest", RepositoryId = "repo1",
        StanzaNamingRule = "cm-{clusterId}-{role}-{groupId}", IsEnabled = true, Version = 1
    };
    private static ControlDbContext Db(string? name = null) => new(new DbContextOptionsBuilder<ControlDbContext>()
        .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString()).Options);
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
