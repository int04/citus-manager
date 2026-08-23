using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class CitusCapabilityServiceTests
{
    [Fact]
    public void Capability_sql_resolves_exact_extension_owned_signatures_without_invoking_them()
    {
        Assert.Contains("to_regprocedure(requested.signature)", CitusCapabilityService.ExactFunctionsSql);
        Assert.Contains("pg_proc", CitusCapabilityService.ExactFunctionsSql);
        Assert.Contains("e.extname = 'citus'", CitusCapabilityService.ExactFunctionsSql);
        Assert.Equal(
        [
            "citus_create_restore_point(text)",
            "citus_cluster_changes_block(integer)",
            "citus_cluster_changes_unblock()",
            "citus_cluster_changes_block_status()"
        ], CitusCapabilityService.RequiredSnapshotSignatures);

        var scanSql = string.Join('\n',
            CitusCapabilityService.IdentitySql,
            CitusCapabilityService.ExactFunctionsSql,
            CitusCapabilityService.NodesSql,
            CitusCapabilityService.ReachabilitySql);
        Assert.DoesNotContain("citus_check_cluster_node_health", scanSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT citus_cluster_changes_block(", scanSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT citus_create_restore_point(", scanSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT citus_cluster_changes_unblock(", scanSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_exact_function_fails_closed()
    {
        var functions = CitusCapabilityService.RequiredSnapshotSignatures
            .Select(signature => new CitusExactFunctionCapability(
                signature, signature != "citus_cluster_changes_block(integer)",
                "public", string.Empty, "boolean"))
            .ToArray();
        var snapshot = Snapshot(functions, CitusClusterChangeBlockState.Inactive, []);

        Assert.False(snapshot.SupportsCoordinatedSnapshot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("future")]
    [InlineData("blocked")]
    public void Unknown_block_state_fails_closed(string? value)
    {
        Assert.Equal(CitusClusterChangeBlockState.Unknown,
            CitusCapabilityService.ParseBlockState(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("Citus unknown")]
    public void Unknown_citus_version_is_rejected(string value)
    {
        Assert.False(CitusCapabilityService.TryParseMajor(value, out _));
    }

    [Fact]
    public async Task Reachability_is_targeted_once_per_unique_endpoint_for_more_than_twenty_nodes()
    {
        var nodes = Enumerable.Range(1, 25)
            .Select(index => Node(index, $"node-{index}.internal", 5432))
            .Append(Node(99, "NODE-1.INTERNAL", 5432))
            .ToArray();
        var calls = new System.Collections.Concurrent.ConcurrentBag<int>();
        var active = 0;
        var peak = 0;

        var result = await CitusCapabilityService.ProbeNodesAsync(nodes, async (node, token) =>
        {
            calls.Add(node.NodeId);
            var current = Interlocked.Increment(ref active);
            int observed;
            while (current > (observed = Volatile.Read(ref peak)))
                Interlocked.CompareExchange(ref peak, current, observed);
            await Task.Delay(1, token);
            Interlocked.Decrement(ref active);
            return true;
        }, CancellationToken.None);

        Assert.Equal(25, calls.Count);
        Assert.Equal(25, calls.Distinct().Count());
        Assert.Equal(25, result.Count);
        Assert.InRange(peak, 1, CitusCapabilityService.MaxConcurrentNodeProbes);
        Assert.All(result, item => Assert.True(item.Reachable));
    }

    [Fact]
    public async Task Reachability_error_is_generic_and_does_not_leak_exception_or_endpoint()
    {
        var node = Node(7, "secret-db.internal", 6543);

        var result = await CitusCapabilityService.ProbeNodesAsync(
            [node],
            (_, _) => throw new InvalidOperationException("password=hunter2 secret-db.internal"),
            CancellationToken.None);

        var item = Assert.Single(result);
        Assert.False(item.Reachable);
        Assert.Equal("unreachable", item.Status);
        Assert.DoesNotContain("secret", item.Status, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", item.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mx_metadata_workers_are_explicit_in_snapshot()
    {
        var snapshot = Snapshot([], CitusClusterChangeBlockState.Unavailable, []);
        var detected = new CitusCapabilitySnapshot(
            snapshot.PostgreSqlVersion, snapshot.PostgreSqlVersionNumber, snapshot.CitusVersion, snapshot.ExactFunctions,
            [Node(1, "mx.internal", 5432) with { HasMetadata = true }], [], true,
            snapshot.BlockState, snapshot.SafetyBlockers, snapshot.CheckedAt);

        Assert.True(detected.HasMxMetadataWorkers);
    }

    private static CitusNodeCapability Node(int id, string host, int port) =>
        new(id, id, host, port, "primary", true, false, true, true);

    private static CitusCapabilitySnapshot Snapshot(
        IReadOnlyList<CitusExactFunctionCapability> functions,
        CitusClusterChangeBlockState state,
        IReadOnlyList<string> blockers) =>
        new("18.4", 180004, "14.1.0", functions, [], [], false, state, blockers, DateTimeOffset.UtcNow);
}
