using System.Globalization;
using CitusManager.Domain;
using Npgsql;

namespace CitusManager.Services;

public enum CitusClusterChangeBlockState
{
    Unavailable,
    Unknown,
    Inactive,
    Starting,
    Active,
    Releasing,
    Error
}

public sealed record CitusExactFunctionCapability(
    string Signature,
    bool Available,
    string? Schema,
    string? Arguments,
    string? ResultType);

public sealed record CitusNodeCapability(
    int NodeId,
    int GroupId,
    string Host,
    int Port,
    string Role,
    bool Active,
    bool HasMetadata,
    bool MetadataSynced,
    bool ShouldHaveShards);

public sealed record CitusNodeReachability(
    int NodeId,
    int GroupId,
    bool Reachable,
    string Status);

public sealed record CitusCapabilitySnapshot(
    string PostgreSqlVersion,
    int PostgreSqlVersionNumber,
    string CitusVersion,
    IReadOnlyList<CitusExactFunctionCapability> ExactFunctions,
    IReadOnlyList<CitusNodeCapability> Nodes,
    IReadOnlyList<CitusNodeReachability> Reachability,
    bool HasMxMetadataWorkers,
    CitusClusterChangeBlockState BlockState,
    IReadOnlyList<string> SafetyBlockers,
    DateTimeOffset CheckedAt)
{
    public bool SupportsCoordinatedSnapshot =>
        BlockState == CitusClusterChangeBlockState.Inactive &&
        SafetyBlockers.Count == 0 &&
        RequiredSnapshotSignatures.All(signature =>
            ExactFunctions.Any(function => function.Signature == signature && function.Available));

    public static IReadOnlyList<string> RequiredSnapshotSignatures =>
        CitusCapabilityService.RequiredSnapshotSignatures;
}

public interface ICitusCapabilityService
{
    Task<CitusCapabilitySnapshot> ScanAsync(ClusterProfile cluster, CancellationToken cancellationToken);
}

/// <summary>
/// Read-only, fail-closed capability scan. Function discovery resolves exact signatures but never invokes
/// restore-point, cluster-block, unblock, topology mutation, or pairwise Citus health functions.
/// </summary>
public sealed class CitusCapabilityService(ICitusConnectionFactory connections) : ICitusCapabilityService
{
    internal static readonly IReadOnlyList<string> RequiredSnapshotSignatures = Array.AsReadOnly(
    [
        "citus_create_restore_point(text)",
        "citus_cluster_changes_block(integer)",
        "citus_cluster_changes_unblock()",
        "citus_cluster_changes_block_status()"
    ]);

    internal const int MaxConcurrentNodeProbes = 8;

    internal const string IdentitySql = """
        SELECT current_setting('server_version'),
               current_setting('server_version_num')::int,
               COALESCE((SELECT extversion FROM pg_extension WHERE extname = 'citus'), '')
        """;

    internal const string ExactFunctionsSql = """
        WITH requested(signature) AS (SELECT unnest($1::text[]))
        SELECT requested.signature,
               p.oid IS NOT NULL AND e.oid IS NOT NULL,
               n.nspname,
               pg_get_function_identity_arguments(p.oid),
               pg_get_function_result(p.oid)
        FROM requested
        LEFT JOIN pg_proc AS p ON p.oid = to_regprocedure(requested.signature)
        LEFT JOIN pg_namespace AS n ON n.oid = p.pronamespace
        LEFT JOIN pg_depend AS d ON d.classid = 'pg_proc'::regclass AND d.objid = p.oid
                                AND d.deptype = 'e'
        LEFT JOIN pg_extension AS e ON e.oid = d.refobjid AND e.extname = 'citus'
        ORDER BY requested.signature
        """;

    internal const string NodesSql = """
        SELECT nodeid, groupid, nodename, nodeport, noderole::text,
               isactive, hasmetadata, metadatasynced, shouldhaveshards
        FROM pg_dist_node
        ORDER BY groupid, nodeid
        """;

    internal const string BlockStatusSql = """
        SELECT state::text
        FROM citus_cluster_changes_block_status()
        """;

    internal const string ReachabilitySql = "SELECT 1";

    public async Task<CitusCapabilitySnapshot> ScanAsync(
        ClusterProfile cluster, CancellationToken cancellationToken)
    {
        try
        {
            await using var coordinator = connections.Create(cluster);
            await coordinator.OpenAsync(cancellationToken);
            var (postgresVersion, postgresVersionNumber, citusVersion) =
                await ReadIdentityAsync(coordinator, cancellationToken);

            if (string.IsNullOrWhiteSpace(citusVersion))
                return FailClosed(postgresVersion, postgresVersionNumber, "Citus extension is unavailable.");

            var exactFunctions = await ReadExactFunctionsAsync(coordinator, cancellationToken);
            var nodes = await ReadNodesAsync(coordinator, cancellationToken);
            var blockers = BuildStaticBlockers(postgresVersionNumber, citusVersion, exactFunctions, nodes);
            var blockState = await ReadBlockStateAsync(coordinator, exactFunctions, blockers, cancellationToken);
            var reachability = await ProbeNodesAsync(
                nodes,
                (node, ct) => ProbeNodeAsync(cluster, node, ct),
                cancellationToken);
            if (reachability.Any(node => !node.Reachable))
                blockers.Add("One or more registered Citus nodes are unreachable.");

            return new(
                postgresVersion,
                postgresVersionNumber,
                citusVersion,
                exactFunctions,
                nodes,
                reachability,
                nodes.Any(node => node.GroupId != 0 && node.Active && node.HasMetadata),
                blockState,
                blockers.Distinct(StringComparer.Ordinal).ToArray(),
                DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NpgsqlException)
        {
            throw new InvalidOperationException(
                "Citus capability scan failed. Verify read-only metadata privileges and cluster connectivity.");
        }
    }

    private static async Task<(string Version, int VersionNumber, string CitusVersion)> ReadIdentityAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(IdentitySql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("PostgreSQL identity query returned no row.");
        return (reader.GetString(0), reader.GetInt32(1), reader.GetString(2));
    }

    private static async Task<List<CitusExactFunctionCapability>> ReadExactFunctionsAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var result = new List<CitusExactFunctionCapability>();
        await using var command = new NpgsqlCommand(ExactFunctionsSql, connection);
        command.Parameters.AddWithValue(RequiredSnapshotSignatures.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(
                reader.GetString(0),
                reader.GetBoolean(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        return result;
    }

    private static async Task<List<CitusNodeCapability>> ReadNodesAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var result = new List<CitusNodeCapability>();
        await using var command = new NpgsqlCommand(NodesSql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(
                reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetString(4), reader.GetBoolean(5), reader.GetBoolean(6),
                reader.GetBoolean(7), reader.GetBoolean(8)));
        return result;
    }

    private static List<string> BuildStaticBlockers(
        int postgresVersionNumber,
        string citusVersion,
        IReadOnlyList<CitusExactFunctionCapability> exactFunctions,
        IReadOnlyList<CitusNodeCapability> nodes)
    {
        var blockers = new List<string>();
        if (postgresVersionNumber <= 0)
            blockers.Add("PostgreSQL version is unknown.");
        if (!TryParseMajor(citusVersion, out _))
            blockers.Add("Citus version is unknown.");
        foreach (var signature in RequiredSnapshotSignatures)
            if (!exactFunctions.Any(function => function.Signature == signature && function.Available))
                blockers.Add($"Required Citus capability is unavailable: {signature}.");
        if (nodes.Count == 0)
            blockers.Add("Citus node metadata is empty.");
        if (nodes.Any(node => !node.Active))
            blockers.Add("One or more registered Citus nodes are inactive.");
        if (nodes.Any(node => node.HasMetadata && !node.MetadataSynced))
            blockers.Add("One or more Citus metadata nodes are not synchronized.");
        return blockers;
    }

    private static async Task<CitusClusterChangeBlockState> ReadBlockStateAsync(
        NpgsqlConnection coordinator,
        IReadOnlyList<CitusExactFunctionCapability> exactFunctions,
        ICollection<string> blockers,
        CancellationToken cancellationToken)
    {
        if (!exactFunctions.Any(function =>
                function.Signature == "citus_cluster_changes_block_status()" && function.Available))
            return CitusClusterChangeBlockState.Unavailable;
        try
        {
            var value = Convert.ToString(
                await new NpgsqlCommand(BlockStatusSql, coordinator).ExecuteScalarAsync(cancellationToken),
                CultureInfo.InvariantCulture);
            var state = ParseBlockState(value);
            if (state != CitusClusterChangeBlockState.Inactive)
                blockers.Add(state == CitusClusterChangeBlockState.Unknown
                    ? "Citus cluster-change block state is unknown."
                    : "A Citus cluster-change block is already present.");
            return state;
        }
        catch (NpgsqlException)
        {
            blockers.Add("Citus cluster-change block state could not be read.");
            return CitusClusterChangeBlockState.Unknown;
        }
    }

    internal static CitusClusterChangeBlockState ParseBlockState(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "inactive" => CitusClusterChangeBlockState.Inactive,
            "starting" => CitusClusterChangeBlockState.Starting,
            "active" => CitusClusterChangeBlockState.Active,
            "releasing" => CitusClusterChangeBlockState.Releasing,
            "error" => CitusClusterChangeBlockState.Error,
            _ => CitusClusterChangeBlockState.Unknown
        };

    internal static async Task<IReadOnlyList<CitusNodeReachability>> ProbeNodesAsync(
        IReadOnlyList<CitusNodeCapability> nodes,
        Func<CitusNodeCapability, CancellationToken, Task<bool>> probe,
        CancellationToken cancellationToken)
    {
        var unique = nodes
            .GroupBy(node => (node.Host.ToUpperInvariant(), node.Port))
            .Select(group => group.OrderBy(node => node.NodeId).First())
            .OrderBy(node => node.GroupId)
            .ThenBy(node => node.NodeId)
            .ToArray();
        using var concurrency = new SemaphoreSlim(MaxConcurrentNodeProbes, MaxConcurrentNodeProbes);
        var tasks = unique.Select(async node =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            await concurrency.WaitAsync(cancellationToken);
            bool reachable;
            try
            {
                reachable = await probe(node, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                reachable = false;
            }
            finally
            {
                concurrency.Release();
            }
            return new CitusNodeReachability(
                node.NodeId, node.GroupId, reachable, reachable ? "reachable" : "unreachable");
        }).ToArray();
        return await Task.WhenAll(tasks);
    }

    private async Task<bool> ProbeNodeAsync(
        ClusterProfile cluster,
        CitusNodeCapability node,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = connections.Create(cluster, node.Host, node.Port);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(ReachabilitySql, connection);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NpgsqlException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    internal static bool TryParseMajor(string value, out int major)
    {
        var token = value.Split(['.', '-', ' '], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _));
        return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out major);
    }

    private static CitusCapabilitySnapshot FailClosed(
        string postgresVersion, int postgresVersionNumber, string blocker) =>
        new(postgresVersion, postgresVersionNumber, string.Empty, [], [], [], false,
            CitusClusterChangeBlockState.Unavailable, [blocker], DateTimeOffset.UtcNow);
}
