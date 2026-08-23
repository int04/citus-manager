using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class CitusPhysicalTopologyTests
{
    [Fact]
    public async Task Primary_and_standby_are_grouped_and_bound_to_physical_identity()
    {
        var nodes = new[]
        {
            Node(10, 1, "worker-a", "primary"),
            Node(11, 1, "worker-a-replica", "secondary")
        };

        var snapshot = await Build(nodes, node => Identity(
            node, "7312345678901234567", node.NodeId == 10 ? 4 : 3,
            isInRecovery: node.NodeId == 11,
            tablespaces: [new(1663, "pg_default", ""), new(20000, "archive", "/pg/archive")]));

        Assert.Equal(2, snapshot.FormatVersion);
        var group = Assert.Single(snapshot.Groups);
        Assert.Equal(10, group.ActivePrimary.CitusNodeId);
        var standby = Assert.Single(group.StandbyCandidates);
        Assert.Equal(11, standby.CitusNodeId);
        Assert.Equal("7312345678901234567", standby.SystemIdentifier);
        Assert.Equal(3, standby.TimelineId);
        Assert.Equal("archive", standby.Tablespaces.Single(x => x.Oid == 20000).Name);
        Assert.StartsWith("sha256:", snapshot.Fingerprint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Duplicate_active_primary_fails_closed_before_identity_discovery()
    {
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CitusPhysicalTopologyCollector.BuildAsync(
                [Node(10, 1, "worker-a", "primary"), Node(11, 1, "worker-b", "primary")],
                (node, _) =>
                {
                    calls++;
                    return Task.FromResult(Identity(node, "7312345678901234567", 1));
                }, CancellationToken.None));

        Assert.Contains("exactly one active primary", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Missing_active_primary_fails_closed()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(
            [Node(11, 1, "worker-a-replica", "secondary")],
            node => Identity(node, "7312345678901234567", 1, isInRecovery: true)));

        Assert.Contains("exactly one active primary", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Duplicate_registered_endpoint_fails_closed()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(
            [Node(10, 1, "worker-a", "primary"), Node(11, 1, "WORKER-A", "secondary")],
            node => Identity(node, "7312345678901234567", 1, isInRecovery: node.NodeId == 11)));

        Assert.Contains("ambiguously registered", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Endpoint_or_group_binding_mismatch_fails_closed()
    {
        var node = Node(10, 1, "worker-a", "primary");
        var wrong = Identity(node, "7312345678901234567", 1) with
        {
            BoundCitusGroupId = 9,
            BoundHost = "worker-other"
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Build([node], _ => wrong));

        Assert.Contains("endpoint and group binding", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_system_identifier_or_timeline_fails_closed()
    {
        var node = Node(10, 1, "worker-a", "primary");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Build([node], candidate => Identity(candidate, string.Empty, 1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Build([node], candidate => Identity(candidate, "7312345678901234567", 0)));
    }

    [Fact]
    public async Task Replica_system_identifier_mismatch_fails_closed()
    {
        var nodes = new[]
        {
            Node(10, 1, "worker-a", "primary"),
            Node(11, 1, "worker-a-replica", "secondary")
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(nodes, node =>
            Identity(node, node.NodeId == 10 ? "7312345678901234567" : "7312345678901234568", 1,
                isInRecovery: node.NodeId == 11)));

        Assert.Contains("do not share one system identifier", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Same_system_identifier_cannot_bind_multiple_citus_groups()
    {
        var nodes = new[]
        {
            Node(10, 1, "worker-a", "primary"),
            Node(20, 2, "worker-b", "primary")
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(nodes, node =>
            Identity(node, "7312345678901234567", 1)));

        Assert.Contains("multiple Citus groups", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fingerprint_ignores_volatile_observation_fields_and_input_order()
    {
        var nodes = new[]
        {
            Node(20, 2, "WORKER-B", "primary"),
            Node(10, 1, "WORKER-A", "primary")
        };
        var first = await Build(nodes, node => Identity(
            node, SystemId(node), 1,
            observedAt: DateTimeOffset.Parse("2026-08-22T01:00:00Z"), lag: 10));
        var second = await Build(nodes.Reverse().ToArray(), node => Identity(
            node, SystemId(node), 1,
            observedAt: DateTimeOffset.Parse("2026-08-23T01:00:00Z"), lag: 999999));

        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Theory]
    [InlineData("system")]
    [InlineData("timeline")]
    [InlineData("instance")]
    [InlineData("tablespace")]
    public async Task Fingerprint_changes_when_stable_physical_identity_changes(string field)
    {
        var node = Node(10, 1, "worker-a", "primary");
        var baselineIdentity = Identity(node, "7312345678901234567", 1,
            tablespaces: [new(1663, "pg_default", "")]);
        var changedIdentity = field switch
        {
            "system" => baselineIdentity with
            {
                SystemIdentifier = "7312345678901234568",
                InstanceId = "postgres:7312345678901234568"
            },
            "timeline" => baselineIdentity with { TimelineId = 2 },
            "instance" => baselineIdentity with { InstanceId = "agent-instance-replaced" },
            "tablespace" => baselineIdentity with
            {
                Tablespaces = [new(1663, "pg_default", ""), new(20000, "archive", "/new/location")]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var baseline = await Build([node], _ => baselineIdentity);
        var changed = await Build([node], _ => changedIdentity);

        Assert.NotEqual(baseline.Fingerprint, changed.Fingerprint);
    }

    [Fact]
    public void Production_identity_queries_are_read_only_and_collect_required_fields()
    {
        Assert.Contains("pg_control_system()", DirectSqlPostgresPhysicalIdentitySource.IdentitySql, StringComparison.Ordinal);
        Assert.Contains("pg_control_checkpoint()", DirectSqlPostgresPhysicalIdentitySource.IdentitySql, StringComparison.Ordinal);
        Assert.Contains("pg_is_in_recovery()", DirectSqlPostgresPhysicalIdentitySource.IdentitySql, StringComparison.Ordinal);
        Assert.Contains("pg_tablespace_location", DirectSqlPostgresPhysicalIdentitySource.TablespacesSql, StringComparison.Ordinal);
        Assert.DoesNotContain("pg_ctl", DirectSqlPostgresPhysicalIdentitySource.IdentitySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE", DirectSqlPostgresPhysicalIdentitySource.IdentitySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE", DirectSqlPostgresPhysicalIdentitySource.TablespacesSql, StringComparison.OrdinalIgnoreCase);
    }

    private static Task<CitusPhysicalTopologySnapshot> Build(
        IReadOnlyList<CitusNodeCapability> nodes,
        Func<CitusNodeCapability, PostgresPhysicalIdentity> identity) =>
        CitusPhysicalTopologyCollector.BuildAsync(
            nodes, (node, _) => Task.FromResult(identity(node)), CancellationToken.None);

    private static CitusNodeCapability Node(int nodeId, int groupId, string host, string role) =>
        new(nodeId, groupId, host, 5432, role, true, false, true, true);

    private static PostgresPhysicalIdentity Identity(
        CitusNodeCapability node,
        string systemIdentifier,
        int timeline,
        bool isInRecovery = false,
        IReadOnlyList<PostgresTablespaceIdentity>? tablespaces = null,
        DateTimeOffset? observedAt = null,
        long? lag = null) =>
        new(
            node.NodeId, node.GroupId, node.Host, node.Port,
            $"postgres:{systemIdentifier}", systemIdentifier, timeline, 18, isInRecovery,
            tablespaces ?? [new(1663, "pg_default", "")],
            observedAt ?? DateTimeOffset.UtcNow, lag);

    private static string SystemId(CitusNodeCapability node) =>
        node.GroupId == 1 ? "7312345678901234567" : "8312345678901234567";
}
