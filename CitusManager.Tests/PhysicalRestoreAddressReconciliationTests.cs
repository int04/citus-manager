using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRestoreAddressReconciliationTests
{
    [Theory]
    [InlineData("2001:0db8:0:0:0:0:0:1", "[2001:db8::1]")]
    [InlineData("Worker.EXAMPLE.test.", "worker.example.test")]
    [InlineData("10.0.0.1", "10.0.0.1")]
    public void Endpoint_normalization_is_bounded_and_only_uses_safe_literal_or_dns_equivalence(string left, string right) =>
        Assert.Equal(PhysicalRestoreAddressReconciliationService.EndpointKey(left, 5432),
            PhysicalRestoreAddressReconciliationService.EndpointKey(right, 5432));

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(50)]
    public void Exact_group_and_node_identity_is_preserved_at_supported_bounds(int count)
    {
        var plan = Plan(count);
        PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, Snapshot(plan, false), false);
        PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, Snapshot(plan, true), true);
        Assert.Equal(count, plan.Mappings.Select(x => x.NodeId).Distinct().Count());
    }

    [Fact]
    public void Duplicate_target_alias_is_rejected()
    {
        var mappings = Plan(3).Mappings.ToArray();
        mappings[2] = mappings[2] with { TargetHost = mappings[1].TargetHost, TargetPort = mappings[1].TargetPort };
        Assert.Throws<InvalidOperationException>(() =>
            PhysicalRestoreAddressReconciliationService.ValidateMappingShape(mappings));
    }

    [Fact]
    public void Missing_unexpected_or_duplicate_groups_fail_closed()
    {
        var plan = Plan(4);
        var missing = Snapshot(plan, false) with { Nodes = Snapshot(plan, false).Nodes.Skip(1).ToArray() };
        Assert.Throws<InvalidOperationException>(() =>
            PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, missing, false));
        var unexpected = Snapshot(plan, false) with { Nodes = Snapshot(plan, false).Nodes
            .Select((x, i) => i == 3 ? x with { GroupId = 99 } : x).ToArray() };
        Assert.Throws<InvalidOperationException>(() =>
            PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, unexpected, false));
    }

    [Fact]
    public void Old_production_endpoint_remaining_or_cross_group_alias_fails_closed()
    {
        var plan = Plan(3);
        var after = Snapshot(plan, true);
        after = after with { Nodes = after.Nodes.Select((x, i) => i == 2 ? x with
            { Host = plan.Mappings[2].SourceHost, Port = plan.Mappings[2].SourcePort } : x).ToArray() };
        Assert.Throws<InvalidOperationException>(() =>
            PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, after, true));
    }

    [Fact]
    public void Explicit_non_relocation_endpoint_is_allowed()
    {
        var mappings = Plan(2).Mappings.Select(x => x with { TargetHost = x.SourceHost, TargetPort = x.SourcePort }).ToArray();
        var plan = Plan(2) with { Mappings = mappings };
        PhysicalRestoreAddressReconciliationService.ValidateMappingShape(plan.Mappings);
        PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, Snapshot(plan, true), true);
    }

    [Fact]
    public void Capability_detection_accepts_only_known_Citus_signatures()
    {
        var rows = new (string, string, string, int)[]
        {
            ("pg_catalog", "citus_update_node", "node_id integer, new_node_name text, new_node_port integer, force boolean, lock_cooldown integer", 2),
            ("pg_catalog", "citus_set_coordinator_host", "hostname text, port integer, node_role noderole, node_cluster name", 2),
            ("pg_catalog", "start_metadata_sync_to_node", "nodename text, nodeport integer", 0)
        };
        var found = CitusAddressReconciliationDatabase.ParseCapabilities(rows);
        Assert.Equal(5, found.UpdateNodeArity); Assert.True(found.SetCoordinatorHostWithRoleAndCluster);
        Assert.True(found.StartMetadataSync);
        Assert.Throws<InvalidOperationException>(() => CitusAddressReconciliationDatabase.ParseCapabilities(
            [("pg_catalog", "citus_update_node", "node_id integer, sql text", 0)]));
    }

    [Theory]
    [InlineData("node_id integer, new_node_name text, new_node_port integer", 0, 3)]
    [InlineData("node_id integer, new_node_name text, new_node_port integer, force boolean", 1, 4)]
    public void Exact_legacy_update_node_signatures_remain_supported(string args, int defaults, int arity)
    {
        var found = CitusAddressReconciliationDatabase.ParseCapabilities(
        [
            ("pg_catalog", "citus_update_node", args, defaults),
            ("pg_catalog", "citus_set_coordinator_host", "host text, port integer", 0)
        ]);
        Assert.Equal(arity, found.UpdateNodeArity);
    }

    [Fact]
    public void Ambiguous_or_mixed_schema_capabilities_fail_closed()
    {
        var current = ("pg_catalog", "citus_update_node",
            "node_id integer, new_node_name text, new_node_port integer, force boolean, lock_cooldown integer", 2);
        Assert.Throws<InvalidOperationException>(() => CitusAddressReconciliationDatabase.ParseCapabilities(
        [
            current, current,
            ("pg_catalog", "citus_set_coordinator_host", "host text, port integer", 0)
        ]));
        Assert.Throws<InvalidOperationException>(() => CitusAddressReconciliationDatabase.ParseCapabilities(
        [
            current,
            ("citus", "citus_set_coordinator_host", "host text, port integer", 0)
        ]));
    }

    [Fact]
    public void Current_five_argument_update_uses_exact_typed_safe_parameters()
    {
        using var connection = new NpgsqlConnection();
        var mapping = Plan(2).Mappings[1];
        using var command = CitusAddressReconciliationDatabase.BuildUpdateNodeCommand(connection, "\"pg_catalog\"",
            new("pg_catalog", 5, true, true), mapping, 10_000, 30);
        Assert.Equal("SELECT \"pg_catalog\".citus_update_node($1,$2,$3,$4,$5)", command.CommandText);
        Assert.Equal(5, command.Parameters.Count);
        Assert.Equal([NpgsqlDbType.Integer, NpgsqlDbType.Text, NpgsqlDbType.Integer, NpgsqlDbType.Boolean, NpgsqlDbType.Integer],
            command.Parameters.Cast<NpgsqlParameter>().Select(x => x.NpgsqlDbType));
        Assert.False(Assert.IsType<bool>(command.Parameters[3].Value));
        Assert.Equal(10_000, Assert.IsType<int>(command.Parameters[4].Value));
        Assert.Throws<InvalidOperationException>(() => CitusAddressReconciliationDatabase.BuildUpdateNodeCommand(
            connection, "\"pg_catalog\"", new("pg_catalog", 5, true, true), mapping, 999, 30));
    }

    [Fact]
    public async Task Coordinator_and_metadata_worker_views_must_match_before_success()
    {
        await using var fixture = await Fixture.CreateAsync(4);
        var result = await fixture.Service.ExecuteAsync(fixture.Run.Id, default);
        Assert.Equal("AddressesReconciled", result.Status);
        Assert.Equal(4, result.ReconciledNodeCount);
        Assert.Equal(2, result.MetadataWorkerCount);
        Assert.Equal(2, fixture.Database.InspectEndpointCalls);
        var stored = await fixture.Db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == fixture.Run.Id);
        Assert.Equal(RestoreRunStatus.Succeeded, stored.Status);
        Assert.Equal("AddressesReconciled", stored.CurrentPhase);
        Assert.False(stored.TrafficReleased);
        Assert.Equal("Succeeded", stored.Steps.Single(x => x.Name == PhysicalRestoreAddressReconciliationService.StepName).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Function_failure_or_cancellation_after_intent_requires_recovery_and_never_retries(bool cancelled)
    {
        await using var fixture = await Fixture.CreateAsync(4);
        fixture.Database.ApplyFailure = cancelled ? new OperationCanceledException() : new InvalidOperationException("mid-sequence");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ExecuteAsync(fixture.Run.Id, default));
        var stored = await fixture.Db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == fixture.Run.Id);
        Assert.Equal(RestoreRunStatus.RecoveryRequired, stored.Status);
        Assert.Equal("RecoveryRequired", stored.Steps.Single(x => x.Name == PhysicalRestoreAddressReconciliationService.StepName).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ExecuteAsync(fixture.Run.Id, default));
        Assert.Equal(1, fixture.Database.ApplyCalls);
    }

    [Fact]
    public async Task Completed_evidence_is_adopted_idempotently_but_conflict_is_rejected()
    {
        await using var fixture = await Fixture.CreateAsync(3);
        var first = await fixture.Service.ExecuteAsync(fixture.Run.Id, default);
        var second = await fixture.Service.ExecuteAsync(fixture.Run.Id, default);
        Assert.Equal(first, second); Assert.Equal(1, fixture.Database.ApplyCalls);
        var step = await fixture.Db.RestoreRunSteps.SingleAsync(x => x.RestoreRunId == fixture.Run.Id);
        step.DetailJson = JsonSerializer.Serialize(first with { InputHash = new string('f', 64) }, Web);
        await fixture.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ExecuteAsync(fixture.Run.Id, default));
    }

    [Fact]
    public void Mutation_SQL_uses_supported_functions_and_never_direct_catalog_write()
    {
        Assert.Contains("citus_update_node", CitusAddressReconciliationDatabase.CapabilitySql);
        Assert.DoesNotContain("UPDATE pg_dist_node", CitusAddressReconciliationDatabase.CapabilitySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM pg_dist_node", CitusAddressReconciliationDatabase.NodesSql, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CitusAddressReconciliationPlanV1 Plan(int count)
    {
        var mappings = Enumerable.Range(0, count).Select(i => new CitusAddressMappingV1(i, 100 + i,
            $"prod-{i}.internal", 5432, $"restore-{i}.isolated", 6432, "primary", "default")).ToArray();
        return new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), new string('b', 64), mappings);
    }

    private static CitusAddressSnapshotV1 Snapshot(CitusAddressReconciliationPlanV1 plan, bool target) =>
        new("sys-0", 16, "14.2", new("pg_catalog", 5, true, true), plan.Mappings.Select((x, i) =>
            new CitusAddressNodeV1(x.NodeId, x.GroupId, target ? x.TargetHost : x.SourceHost,
                target ? x.TargetPort : x.SourcePort, "primary", "default", true, i is 1 or 2, true)).ToArray());

    private sealed class Fixture : IAsyncDisposable
    {
        public required ControlDbContext Db { get; init; }
        public required RestoreRun Run { get; init; }
        public required FakeDatabase Database { get; init; }
        public required PhysicalRestoreAddressReconciliationService Service { get; init; }

        public static async Task<Fixture> CreateAsync(int count)
        {
            var options = new DbContextOptionsBuilder<ControlDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
            var db = new ControlDbContext(options);
            var target = new ClusterProfile { Id = Guid.NewGuid(), Name = "isolated", Host = "restore-0.isolated", Port = 6432,
                Database = "app", IsEnabled = true, PostgreSqlVersion = "16", CitusVersion = "14.2" };
            var runId = Guid.NewGuid();
            var nodes = Enumerable.Range(0, count).Select(i => new PhysicalRestorePlanNodeV1(i,
                i == 0 ? "coordinator" : "worker", Guid.NewGuid(), "PgBackRest", "repo", "stanza", $"set-{i}",
                $"sys-{i}", 1, 16, Guid.NewGuid(), $"restore-{i}.isolated", $"instance-{i}", $"service-{i}",
                new string((char)('a' + i % 20), 64), $"blank-{i}", 1, [], DateTimeOffset.UtcNow, [],
                100 + i, $"prod-{i}.internal", 5432, $"restore-{i}.isolated", 6432)).ToArray();
            var frozen = new PhysicalRestorePlanV1(1, Guid.NewGuid(), Guid.NewGuid(), target.Id, "rp", "1/1",
                new string('c', 64), "topology", 16, "14.2", true, true, DateTimeOffset.UtcNow,
                new string('d', 64), nodes);
            var canonical = PhysicalRestorePlanService.Canonical(frozen);
            var run = new RestoreRun { Id = runId, BackupRunId = Guid.NewGuid(), SourceClusterId = frozen.SourceClusterId,
                TargetClusterId = target.Id, Engine = BackupEngine.PhysicalPitr, Status = RestoreRunStatus.Succeeded,
                CurrentPhase = "RestoredIsolated", NetworkIsolationAcknowledged = true, AllNodesReachedTarget = true,
                RestorePlanJson = Encoding.UTF8.GetString(canonical),
                RestorePlanHash = Convert.ToHexStringLower(SHA256.HashData(canonical)), RequestedBy = Guid.NewGuid(),
                Nodes = nodes.Select(x => new RestoreRunNode { CitusGroupId = x.CitusGroupId, SourceBackupSetId = x.SourceBackupSetId,
                    TargetAgentId = x.TargetAgentId, TargetInstanceId = x.TargetInstanceId,
                    TargetHost = x.TargetEndpointHost!, TargetPort = x.TargetEndpointPort!.Value, Promoted = true,
                    RecoveryTargetReached = true, Status = NodeOperationStatus.Succeeded }).ToList() };
            db.Clusters.Add(target); db.RestoreRuns.Add(run); await db.SaveChangesAsync();
            var plan = PhysicalRestoreAddressReconciliationService.BuildPlan(run, frozen);
            var fake = new FakeDatabase(Snapshot(plan, false), Snapshot(plan, true));
            return new() { Db = db, Run = run, Database = fake,
                Service = new(db, fake, new FakeLeases(), TimeProvider.System) };
        }
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class FakeDatabase(CitusAddressSnapshotV1 before, CitusAddressSnapshotV1 after)
        : ICitusAddressReconciliationDatabase
    {
        private bool applied;
        public int ApplyCalls { get; private set; }
        public int InspectEndpointCalls { get; private set; }
        public Exception? ApplyFailure { get; set; }
        public bool IsConfiguredFor(ClusterProfile target) => true;
        public Task<CitusAddressSnapshotV1> InspectCoordinatorAsync(ClusterProfile target, CancellationToken cancellationToken) =>
            Task.FromResult(applied ? after : before);
        public Task ApplyAsync(ClusterProfile target, CitusAddressReconciliationPlanV1 plan,
            CitusAddressSnapshotV1 snapshot, CancellationToken cancellationToken)
        {
            ApplyCalls++; if (ApplyFailure is not null) throw ApplyFailure; applied = true; return Task.CompletedTask;
        }
        public Task<CitusAddressSnapshotV1> InspectEndpointAsync(ClusterProfile target, string host, int port,
            CancellationToken cancellationToken)
        {
            InspectEndpointCalls++;
            var node = after.Nodes.Single(x => PhysicalRestoreAddressReconciliationService.EndpointKey(x.Host, x.Port) ==
                PhysicalRestoreAddressReconciliationService.EndpointKey(host, port));
            return Task.FromResult(after with { SystemIdentifier = $"sys-{node.GroupId}" });
        }
    }

    private sealed class FakeLeases : IPhysicalBackupLeaseService
    {
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId, string ownerInstanceId,
            CancellationToken cancellationToken) => Task.FromResult<IPhysicalBackupLeaseHandle?>(new Handle());
        private sealed class Handle : IPhysicalBackupLeaseHandle
        {
            public CancellationToken LeaseLost => CancellationToken.None;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
