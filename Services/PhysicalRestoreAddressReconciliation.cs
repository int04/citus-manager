using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace CitusManager.Services;

public sealed class PhysicalRestoreAddressReconciliationOptions
{
    public const string SectionName = "Backup:PhysicalRestoreAddressReconciliation";
    public bool Enabled { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int UpdateNodeLockCooldownMilliseconds { get; set; } = 10_000;
}

public sealed record CitusAddressNodeV1(int NodeId, int GroupId, string Host, int Port,
    string Role, string Cluster, bool Active, bool HasMetadata, bool MetadataSynced);

public sealed record CitusAddressCapabilitiesV1(string FunctionSchema, int UpdateNodeArity,
    bool SetCoordinatorHostWithRoleAndCluster, bool StartMetadataSync);

public sealed record CitusAddressSnapshotV1(string SystemIdentifier, int PostgresMajor, string CitusVersion,
    CitusAddressCapabilitiesV1 Capabilities, IReadOnlyList<CitusAddressNodeV1> Nodes);

public sealed record CitusAddressMappingV1(int GroupId, int NodeId, string SourceHost, int SourcePort,
    string TargetHost, int TargetPort, string Role, string Cluster);

public sealed record CitusAddressReconciliationPlanV1(Guid RestoreRunId, Guid TargetClusterId,
    string RestorePlanHash, string InputHash, IReadOnlyList<CitusAddressMappingV1> Mappings);

public sealed record CitusAddressReconciliationResultV1(Guid RestoreRunId, string Status,
    string InputHash, int ReconciledNodeCount, int MetadataWorkerCount, DateTimeOffset CompletedAt);

public interface ICitusAddressReconciliationDatabase
{
    bool IsConfiguredFor(ClusterProfile target);
    Task<CitusAddressSnapshotV1> InspectCoordinatorAsync(ClusterProfile target, CancellationToken cancellationToken);
    Task ApplyAsync(ClusterProfile target, CitusAddressReconciliationPlanV1 plan,
        CitusAddressSnapshotV1 before, CancellationToken cancellationToken);
    Task<CitusAddressSnapshotV1> InspectEndpointAsync(ClusterProfile target, string host, int port,
        CancellationToken cancellationToken);
}

/// <summary>Dedicated, disabled-by-default privileged SQL boundary for Citus address metadata only.</summary>
public sealed class CitusAddressReconciliationDatabase(IOptions<PhysicalRestoreAddressReconciliationOptions> configured)
    : ICitusAddressReconciliationDatabase
{
    private readonly PhysicalRestoreAddressReconciliationOptions options = configured.Value;
    internal const string CapabilitySql = """
        SELECT n.nspname, p.proname, pg_get_function_identity_arguments(p.oid), p.pronargdefaults
        FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
        WHERE p.proname IN ('citus_update_node','citus_set_coordinator_host','start_metadata_sync_to_node')
        ORDER BY p.proname, pg_get_function_identity_arguments(p.oid)
        """;
    internal const string IdentitySql = """
        SELECT s.system_identifier::text, current_setting('server_version_num')::int / 10000,
               citus_version()::text
        FROM pg_control_system() s
        """;
    internal const string NodesSql = """
        SELECT nodeid, groupid, nodename, nodeport, noderole::text, nodecluster::text,
               isactive, hasmetadata, metadatasynced
        FROM pg_dist_node ORDER BY groupid, nodeid
        """;

    public bool IsConfiguredFor(ClusterProfile target) => options.Enabled &&
        !string.IsNullOrWhiteSpace(options.Username) && !string.IsNullOrWhiteSpace(options.Password) &&
        options.CommandTimeoutSeconds is >= 1 and <= 120 &&
        options.UpdateNodeLockCooldownMilliseconds is >= 1_000 and <= 60_000 &&
        (string.IsNullOrWhiteSpace(target.Username) ||
         !string.Equals(options.Username, target.Username, StringComparison.OrdinalIgnoreCase));

    public async Task<CitusAddressSnapshotV1> InspectCoordinatorAsync(ClusterProfile target, CancellationToken ct) =>
        await InspectEndpointAsync(target, target.Host, target.Port, ct);

    public async Task<CitusAddressSnapshotV1> InspectEndpointAsync(ClusterProfile target, string host, int port,
        CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(BuildConnectionString(target, host, port));
        await connection.OpenAsync(ct);
        var functions = new List<(string Schema, string Name, string Args, int Defaults)>();
        await using (var command = NewCommand(CapabilitySql, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) functions.Add((reader.GetString(0), reader.GetString(1),
                reader.GetString(2), Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture)));
        var capabilities = ParseCapabilities(functions);
        string system; int postgres; string citus;
        await using (var command = NewCommand(IdentitySql, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Target identity query returned no row.");
            system = reader.GetString(0); postgres = reader.GetInt32(1); citus = reader.GetString(2);
        }
        return new(system, postgres, citus, capabilities, await ReadNodesAsync(connection, ct));
    }

    public async Task ApplyAsync(ClusterProfile target, CitusAddressReconciliationPlanV1 plan,
        CitusAddressSnapshotV1 before, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(BuildConnectionString(target, target.Host, target.Port));
        await connection.OpenAsync(ct);
        var schema = QuoteIdentifier(before.Capabilities.FunctionSchema);
        foreach (var mapping in plan.Mappings.Where(x => x.GroupId != 0).OrderBy(x => x.GroupId))
        {
            await using var command = BuildUpdateNodeCommand(connection, schema, before.Capabilities, mapping,
                options.UpdateNodeLockCooldownMilliseconds, options.CommandTimeoutSeconds);
            await command.ExecuteNonQueryAsync(ct);
        }
        var coordinator = plan.Mappings.Single(x => x.GroupId == 0);
        var coordinatorSql = before.Capabilities.SetCoordinatorHostWithRoleAndCluster
            ? $"SELECT {schema}.citus_set_coordinator_host($1,$2,$3::noderole,$4::name)"
            : $"SELECT {schema}.citus_set_coordinator_host($1,$2)";
        await using (var command = NewCommand(coordinatorSql, connection))
        {
            command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = coordinator.TargetHost });
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = coordinator.TargetPort });
            if (before.Capabilities.SetCoordinatorHostWithRoleAndCluster)
            {
                command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = coordinator.Role });
                command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = coordinator.Cluster });
            }
            await command.ExecuteNonQueryAsync(ct);
        }
        if (before.Nodes.Any(x => x.GroupId != 0 && x.HasMetadata))
        {
            if (!before.Capabilities.StartMetadataSync)
                throw new InvalidOperationException("Installed Citus cannot synchronize metadata workers through a supported API.");
            foreach (var mapping in plan.Mappings.Where(x => x.GroupId != 0 &&
                         before.Nodes.Single(n => n.NodeId == x.NodeId).HasMetadata).OrderBy(x => x.GroupId))
            {
                await using var command = NewCommand($"SELECT {schema}.start_metadata_sync_to_node($1,$2)", connection);
                command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = mapping.TargetHost });
                command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = mapping.TargetPort });
                await command.ExecuteNonQueryAsync(ct);
            }
        }
    }

    internal static CitusAddressCapabilitiesV1 ParseCapabilities(
        IReadOnlyList<(string Schema, string Name, string Args, int Defaults)> rows)
    {
        var update5 = Matches(rows, "citus_update_node", "integer,text,integer,boolean,integer", 2);
        var update4 = Find(rows, "citus_update_node", "integer,text,integer,boolean", 1);
        var update3 = Find(rows, "citus_update_node", "integer,text,integer", 0);
        var coordinator4 = Find(rows, "citus_set_coordinator_host", "text,integer,noderole,name", 2);
        var coordinator2 = Find(rows, "citus_set_coordinator_host", "text,integer", 0);
        var sync = rows.FirstOrDefault(x => x.Name == "start_metadata_sync_to_node" &&
            ArgumentTypes(x.Args) == "text,integer");
        var recognizedUpdates = update5
            .Concat(update4 == default ? [] : [update4])
            .Concat(update3 == default ? [] : [update3]).ToArray();
        if (recognizedUpdates.Length != 1)
            throw new InvalidOperationException("Installed Citus update-node function signature is unsupported or ambiguous.");
        var selected = recognizedUpdates[0];
        var updateArity = ArgumentTypes(selected.Args).Split(',').Length;
        var coordinator = coordinator4 != default ? coordinator4 : coordinator2;
        if (selected == default || coordinator == default || selected.Schema != coordinator.Schema ||
            (sync != default && sync.Schema != selected.Schema))
            throw new InvalidOperationException("Installed Citus address-management function signatures are unsupported or ambiguous.");
        return new(selected.Schema, updateArity, coordinator4 != default, sync != default);
    }

    internal static NpgsqlCommand BuildUpdateNodeCommand(NpgsqlConnection connection, string quotedSchema,
        CitusAddressCapabilitiesV1 capabilities, CitusAddressMappingV1 mapping, int lockCooldownMilliseconds,
        int commandTimeoutSeconds)
    {
        if (capabilities.UpdateNodeArity is not (3 or 4 or 5) ||
            lockCooldownMilliseconds is < 1_000 or > 60_000 || commandTimeoutSeconds is < 1 or > 120)
            throw new InvalidOperationException("Citus update-node invocation settings are invalid.");
        var placeholders = string.Join(',', Enumerable.Range(1, capabilities.UpdateNodeArity).Select(x => $"${x}"));
        var command = new NpgsqlCommand($"SELECT {quotedSchema}.citus_update_node({placeholders})", connection)
            { CommandTimeout = commandTimeoutSeconds };
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = mapping.NodeId });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = mapping.TargetHost });
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = mapping.TargetPort });
        // force=false is deliberate: lock conflicts must fail into RecoveryRequired; BR-0604 never kills competing backends.
        if (capabilities.UpdateNodeArity >= 4)
            command.Parameters.Add(new NpgsqlParameter<bool> { NpgsqlDbType = NpgsqlDbType.Boolean, TypedValue = false });
        if (capabilities.UpdateNodeArity == 5)
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer,
                TypedValue = lockCooldownMilliseconds });
        return command;
    }

    private static IReadOnlyList<(string Schema, string Name, string Args, int Defaults)> Matches(
        IReadOnlyList<(string Schema, string Name, string Args, int Defaults)> rows, string name, string args, int minimumDefaults) =>
        rows.Where(x => x.Name == name && ArgumentTypes(x.Args) == args && x.Defaults >= minimumDefaults).ToArray();

    private static (string Schema, string Name, string Args, int Defaults) Find(
        IReadOnlyList<(string Schema, string Name, string Args, int Defaults)> rows, string name, string args, int minimumDefaults)
    {
        var matches = rows.Where(x => x.Name == name && ArgumentTypes(x.Args) == args && x.Defaults >= minimumDefaults).ToArray();
        return matches.Length == 1 ? matches[0] : default;
    }
    private static string ArgumentTypes(string value) => string.Join(',', value.Split(',', StringSplitOptions.TrimEntries)
        .Select(argument => argument.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1]
            .ToLowerInvariant()));
    private async Task<IReadOnlyList<CitusAddressNodeV1>> ReadNodesAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var nodes = new List<CitusAddressNodeV1>();
        await using var command = NewCommand(NodesSql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) nodes.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2),
            reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8)));
        return nodes;
    }
    private NpgsqlCommand NewCommand(string sql, NpgsqlConnection connection) => new(sql, connection)
        { CommandTimeout = options.CommandTimeoutSeconds };
    private string BuildConnectionString(ClusterProfile target, string host, int port)
    {
        if (!IsConfiguredFor(target)) throw new InvalidOperationException("Address-reconciliation credentials are disabled or unconfigured.");
        return new NpgsqlConnectionStringBuilder
        {
            Host = CitusConnectionFactory.ResolveConnectionHost(host), Port = port, Database = target.Database,
            Username = options.Username, Password = options.Password, ApplicationName = "CitusManager-AddressReconciliation",
            Timeout = Math.Min(options.CommandTimeoutSeconds, 30), CommandTimeout = options.CommandTimeoutSeconds,
            Pooling = false, SslMode = target.SslMode switch
            {
                ClusterSslMode.Disable => SslMode.Disable, ClusterSslMode.Prefer => SslMode.Prefer,
                ClusterSslMode.Require => SslMode.Require, ClusterSslMode.VerifyCa => SslMode.VerifyCA,
                ClusterSslMode.VerifyFull => SslMode.VerifyFull, _ => SslMode.Prefer
            }
        }.ConnectionString;
    }
    private static string QuoteIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 63 || value.Any(char.IsControl))
            throw new InvalidOperationException("Citus capability schema is invalid.");
        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}

public interface IPhysicalRestoreAddressReconciliationService
{
    Task<CitusAddressReconciliationResultV1> ExecuteAsync(Guid restoreRunId, CancellationToken cancellationToken);
}

public sealed class PhysicalRestoreAddressReconciliationService(
    ControlDbContext db, ICitusAddressReconciliationDatabase database,
    IPhysicalBackupLeaseService leases, TimeProvider timeProvider) : IPhysicalRestoreAddressReconciliationService
{
    internal const string StepName = "AddressReconciliation";
    private const int MaximumNodes = RecoveryScaleGuards.MaximumMandatoryGroups;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<CitusAddressReconciliationResultV1> ExecuteAsync(Guid restoreRunId, CancellationToken cancellationToken)
    {
        if (restoreRunId == Guid.Empty) throw new ArgumentException("Restore run ID is required.", nameof(restoreRunId));
        var seed = await LoadRunAsync(restoreRunId, cancellationToken);
        var plan = BuildPlan(seed.Run, seed.Plan);
        var existing = seed.Run.Steps.SingleOrDefault(x => x.Name == StepName);
        if (existing is not null) return await ResolveExistingAsync(seed.Run, plan, existing, cancellationToken);
        var owner = $"address-{Guid.NewGuid():N}";
        var handles = new List<IPhysicalBackupLeaseHandle>();
        try
        {
            handles.Add(await leases.TryAcquireAsync($"restore-address-cluster:{seed.Target.Id:N}", seed.Run.Id, owner,
                cancellationToken) ?? throw new InvalidOperationException("Another manager owns target address reconciliation."));
            foreach (var mapping in plan.Mappings.OrderBy(x => x.GroupId))
                handles.Add(await leases.TryAcquireAsync($"restore-address-node:{seed.Target.Id:N}:{mapping.NodeId}", seed.Run.Id,
                    owner, cancellationToken) ?? throw new InvalidOperationException("Another manager owns a target node address lease."));
            using var leaseLost = CancellationTokenSource.CreateLinkedTokenSource(
                [cancellationToken, .. handles.Select(x => x.LeaseLost)]);
            if (!database.IsConfiguredFor(seed.Target))
                throw new InvalidOperationException("Address-reconciliation credentials are disabled or unconfigured.");
            var before = await database.InspectCoordinatorAsync(seed.Target, leaseLost.Token);
            ValidateBefore(seed, plan, before);
            await RecordIntentAsync(seed.Run.Id, plan, leaseLost.Token);
            try
            {
                await database.ApplyAsync(seed.Target, plan, before, leaseLost.Token);
                var coordinatorAfter = await database.InspectCoordinatorAsync(seed.Target, leaseLost.Token);
                ValidateAfter(seed, plan, before, coordinatorAfter, plan.Mappings.Single(x => x.GroupId == 0).NodeId);
                var metadataWorkers = coordinatorAfter.Nodes.Where(x => x.GroupId != 0 && x.HasMetadata).ToArray();
                foreach (var worker in metadataWorkers)
                {
                    var workerView = await database.InspectEndpointAsync(seed.Target, worker.Host, worker.Port, leaseLost.Token);
                    ValidateAfter(seed, plan, before, workerView, worker.NodeId);
                }
                return await CompleteAsync(seed.Run.Id, plan, metadataWorkers.Length, leaseLost.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                await MarkRecoveryRequiredAsync(seed.Run.Id, SafeFailure(ex), CancellationToken.None);
                throw new InvalidOperationException("Address reconciliation became uncertain; operator recovery is required.");
            }
        }
        finally
        {
            foreach (var handle in handles.AsEnumerable().Reverse()) await handle.DisposeAsync();
        }
    }

    internal static CitusAddressReconciliationPlanV1 BuildPlan(RestoreRun run, PhysicalRestorePlanV1 frozen)
    {
        if (run.Engine != BackupEngine.PhysicalPitr || run.Status != RestoreRunStatus.Succeeded ||
            run.CurrentPhase is not ("RestoredIsolated" or "AddressesReconciled") ||
            !run.NetworkIsolationAcknowledged || run.TrafficReleased ||
            !run.AllNodesReachedTarget || run.TargetClusterId is null || run.RestorePlanHash is null ||
            run.Nodes.Count is < 1 or > MaximumNodes || run.Nodes.Any(x => !x.Promoted))
            throw new InvalidOperationException("Physical restore is not at the isolated, fully promoted reconciliation barrier.");
        if (frozen.SchemaVersion != 1 || frozen.TargetClusterId != run.TargetClusterId ||
            frozen.Nodes.Count != run.Nodes.Count || !FixedHex(Hash(PhysicalRestorePlanService.Canonical(frozen)), run.RestorePlanHash))
            throw new InvalidOperationException("Immutable physical restore plan binding failed.");
        var mappings = frozen.Nodes.OrderBy(x => x.CitusGroupId).Select(node =>
        {
            var durable = run.Nodes.SingleOrDefault(x => x.CitusGroupId == node.CitusGroupId)
                ?? throw new InvalidOperationException("Durable restore node is absent from the immutable plan.");
            if (node.SourceCitusNodeId is null || string.IsNullOrWhiteSpace(node.SourceHost) || node.SourcePort is not (>= 1 and <= 65535) ||
                string.IsNullOrWhiteSpace(node.TargetEndpointHost) || node.TargetEndpointPort is not (>= 1 and <= 65535) ||
                durable.TargetHost != node.TargetEndpointHost || durable.TargetPort != node.TargetEndpointPort)
                throw new InvalidOperationException("Immutable source-to-target endpoint mapping is incomplete or drifted.");
            return new CitusAddressMappingV1(node.CitusGroupId, node.SourceCitusNodeId.Value,
                node.SourceHost, node.SourcePort.Value, node.TargetEndpointHost, node.TargetEndpointPort.Value,
                "primary", "default");
        }).ToArray();
        ValidateMappingShape(mappings);
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { run.Id, run.TargetClusterId, run.RestorePlanHash, mappings }, JsonOptions);
        var input = Hash(raw);
        return new(run.Id, run.TargetClusterId.Value, run.RestorePlanHash, input, mappings);
    }

    internal static void ValidateMappingShape(IReadOnlyList<CitusAddressMappingV1> mappings)
    {
        if (mappings.Count is < 1 or > MaximumNodes || mappings.Count(x => x.GroupId == 0) != 1 ||
            mappings.Select(x => x.GroupId).Distinct().Count() != mappings.Count ||
            mappings.Select(x => x.NodeId).Distinct().Count() != mappings.Count ||
            mappings.Any(x => x.NodeId <= 0 || !ValidEndpoint(x.SourceHost, x.SourcePort) || !ValidEndpoint(x.TargetHost, x.TargetPort)) ||
            mappings.GroupBy(x => EndpointKey(x.SourceHost, x.SourcePort), StringComparer.Ordinal).Any(x => x.Count() != 1) ||
            mappings.GroupBy(x => EndpointKey(x.TargetHost, x.TargetPort), StringComparer.Ordinal).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Address mapping contains missing, duplicate, or invalid group/node endpoints.");
    }

    internal static void ValidateTopology(CitusAddressReconciliationPlanV1 plan,
        CitusAddressSnapshotV1 snapshot, bool expectTargets)
    {
        if (snapshot.Nodes.Count != plan.Mappings.Count || snapshot.Nodes.Count is < 1 or > MaximumNodes ||
            snapshot.Nodes.Select(x => x.NodeId).Distinct().Count() != snapshot.Nodes.Count ||
            snapshot.Nodes.Select(x => x.GroupId).Distinct().Count() != snapshot.Nodes.Count ||
            snapshot.Nodes.GroupBy(x => EndpointKey(x.Host, x.Port), StringComparer.Ordinal).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Citus metadata contains duplicate, missing, or unexpected nodes/groups.");
        foreach (var mapping in plan.Mappings)
        {
            var actual = snapshot.Nodes.SingleOrDefault(x => x.NodeId == mapping.NodeId && x.GroupId == mapping.GroupId)
                ?? throw new InvalidOperationException("Citus metadata node/group identity changed.");
            var expected = expectTargets ? EndpointKey(mapping.TargetHost, mapping.TargetPort) : EndpointKey(mapping.SourceHost, mapping.SourcePort);
            if (EndpointKey(actual.Host, actual.Port) != expected || !actual.Active || actual.Role != "primary")
                throw new InvalidOperationException("Citus metadata endpoint, role, or active state differs from the immutable mapping.");
        }
        if (expectTargets)
        {
            var targetKeys = plan.Mappings.Select(x => EndpointKey(x.TargetHost, x.TargetPort)).ToHashSet(StringComparer.Ordinal);
            foreach (var source in plan.Mappings)
            {
                var sourceKey = EndpointKey(source.SourceHost, source.SourcePort);
                var authorizedSame = sourceKey == EndpointKey(source.TargetHost, source.TargetPort);
                if (!authorizedSame && snapshot.Nodes.Any(x => EndpointKey(x.Host, x.Port) == sourceKey))
                    throw new InvalidOperationException("A production source endpoint remains in restored Citus metadata.");
                if (!authorizedSame && targetKeys.Contains(sourceKey))
                    throw new InvalidOperationException("A source endpoint is aliased to a different authorized target node.");
            }
        }
    }

    private static void ValidateBefore(RunSeed seed, CitusAddressReconciliationPlanV1 plan, CitusAddressSnapshotV1 snapshot)
    {
        ValidateTopology(plan, snapshot, false);
        var coordinator = plan.Mappings.Single(x => x.GroupId == 0);
        if (EndpointKey(seed.Target.Host, seed.Target.Port) != EndpointKey(coordinator.TargetHost, coordinator.TargetPort))
            throw new InvalidOperationException("Target cluster profile is not bound to the immutable target coordinator endpoint.");
        if (snapshot.PostgresMajor != seed.Plan.RequiredPostgresMajor ||
            Major(snapshot.CitusVersion) != Major(seed.Plan.RequiredCitusVersion) ||
            snapshot.SystemIdentifier != seed.Plan.Nodes.Single(x => x.CitusGroupId == 0).SourceSystemIdentifier ||
            (snapshot.Nodes.Any(x => x.GroupId != 0 && x.HasMetadata) && !snapshot.Capabilities.StartMetadataSync) ||
            snapshot.Nodes.Any(x => x.HasMetadata && !x.MetadataSynced))
            throw new InvalidOperationException("Target version or metadata synchronization preflight failed.");
    }

    private static void ValidateAfter(RunSeed seed, CitusAddressReconciliationPlanV1 plan,
        CitusAddressSnapshotV1 before, CitusAddressSnapshotV1 after, int observedNodeId)
    {
        var mapping = plan.Mappings.SingleOrDefault(x => x.NodeId == observedNodeId)
            ?? throw new InvalidOperationException("Observed endpoint is absent from the immutable mapping.");
        var expectedSystem = seed.Plan.Nodes.Single(x => x.CitusGroupId == mapping.GroupId).SourceSystemIdentifier;
        if (after.SystemIdentifier != expectedSystem || after.PostgresMajor != before.PostgresMajor ||
            Major(after.CitusVersion) != Major(before.CitusVersion) || after.Nodes.Any(x => x.HasMetadata && !x.MetadataSynced))
            throw new InvalidOperationException("Target cluster identity/version or metadata synchronization drifted during reconciliation.");
        ValidateTopology(plan, after, true);
        _ = seed;
    }

    private async Task<RunSeed> LoadRunAsync(Guid id, CancellationToken ct)
    {
        var run = await db.RestoreRuns.Include(x => x.Nodes).Include(x => x.Steps).SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new KeyNotFoundException("Physical restore run not found.");
        var target = run.TargetClusterId is null ? null : await db.Clusters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == run.TargetClusterId, ct);
        if (target is null || !target.IsEnabled) throw new InvalidOperationException("Target cluster is unavailable.");
        PhysicalRestorePlanV1 plan;
        try { plan = JsonSerializer.Deserialize<PhysicalRestorePlanV1>(run.RestorePlanJson ?? string.Empty, JsonOptions)!; }
        catch (JsonException) { throw new InvalidOperationException("Immutable physical restore plan is invalid."); }
        return new(run, target, plan ?? throw new InvalidOperationException("Immutable physical restore plan is invalid."));
    }

    private async Task RecordIntentAsync(Guid runId, CitusAddressReconciliationPlanV1 plan, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var run = await db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == runId, ct);
        if (run.Steps.Any(x => x.Name == StepName)) throw new InvalidOperationException("Address reconciliation was already claimed.");
        run.Steps.Add(new RestoreRunStep { Name = StepName, Sequence = run.Steps.Select(x => x.Sequence).DefaultIfEmpty().Max() + 1,
            Status = "MutationIntentRecorded", StartedAt = timeProvider.GetUtcNow(), HeartbeatAt = timeProvider.GetUtcNow(),
            DetailJson = JsonSerializer.Serialize(new { schemaVersion = 1, plan.InputHash, plan.RestorePlanHash,
                nodeCount = plan.Mappings.Count }, JsonOptions) });
        run.CurrentPhase = "AddressReconciliationMutationIntent"; run.HeartbeatAt = timeProvider.GetUtcNow(); run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy, "physical-restore.address-reconciliation.intent",
            "restore-run", run.Id, new { plan.InputHash, plan.RestorePlanHash, nodeCount = plan.Mappings.Count }));
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
    }

    private async Task<CitusAddressReconciliationResultV1> CompleteAsync(Guid runId,
        CitusAddressReconciliationPlanV1 plan, int metadataWorkers, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var result = new CitusAddressReconciliationResultV1(runId, "AddressesReconciled", plan.InputHash,
            plan.Mappings.Count, metadataWorkers, now);
        var run = await db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == runId, ct);
        var step = run.Steps.Single(x => x.Name == StepName && x.Status == "MutationIntentRecorded");
        step.Status = "Succeeded"; step.CompletedAt = now; step.HeartbeatAt = now; step.DetailJson = JsonSerializer.Serialize(result, JsonOptions);
        run.CurrentPhase = "AddressesReconciled"; run.HeartbeatAt = now; run.SafeError = null; run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy, "physical-restore.address-reconciliation.succeeded",
            "restore-run", run.Id, new { plan.InputHash, nodeCount = plan.Mappings.Count, metadataWorkers }));
        await db.SaveChangesAsync(ct); return result;
    }

    private async Task<CitusAddressReconciliationResultV1> ResolveExistingAsync(RestoreRun run,
        CitusAddressReconciliationPlanV1 plan, RestoreRunStep step, CancellationToken ct)
    {
        if (step.Status == "Succeeded" && run.CurrentPhase == "AddressesReconciled")
        {
            CitusAddressReconciliationResultV1? result;
            try { result = JsonSerializer.Deserialize<CitusAddressReconciliationResultV1>(step.DetailJson ?? string.Empty, JsonOptions); }
            catch (JsonException) { result = null; }
            if (result is not null && FixedHex(result.InputHash, plan.InputHash)) return result;
            throw new InvalidOperationException("Completed address-reconciliation evidence conflicts with the immutable input.");
        }
        await MarkRecoveryRequiredAsync(run.Id, "A previous address-reconciliation mutation did not commit completed evidence.", ct);
        throw new InvalidOperationException("Address reconciliation has uncertain prior mutation; operator recovery is required.");
    }

    private async Task MarkRecoveryRequiredAsync(Guid runId, string safeError, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == runId, ct);
        var step = run.Steps.SingleOrDefault(x => x.Name == StepName);
        if (step is not null && step.Status != "Succeeded") { step.Status = "RecoveryRequired"; step.SafeError = safeError; step.CompletedAt = now; }
        run.Status = RestoreRunStatus.RecoveryRequired; run.CurrentPhase = "AddressReconciliationRecoveryRequired";
        run.SafeError = safeError; run.CompletedAt = now; run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy, "physical-restore.address-reconciliation.recovery-required",
            "restore-run", run.Id, new { safeError }));
        await db.SaveChangesAsync(ct);
    }

    internal static string EndpointKey(string host, int port)
    {
        var value = host.Trim();
        if (value.Length is < 1 or > 255 || port is < 1 or > 65535 || value.Any(char.IsControl))
            throw new InvalidOperationException("PostgreSQL endpoint is invalid.");
        if (value.Length > 2 && value[0] == '[' && value[^1] == ']' && IPAddress.TryParse(value[1..^1], out var bracketed))
            value = bracketed.ToString();
        else if (IPAddress.TryParse(value, out var address)) value = address.ToString();
        else
        {
            value = value.TrimEnd('.').ToLowerInvariant();
            var labels = value.Split('.');
            if (labels.Any(label => label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-' ||
                    label.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))))
                throw new InvalidOperationException("PostgreSQL endpoint host must be one ASCII DNS name or IP literal.");
        }
        return $"{value}\u001f{port.ToString(CultureInfo.InvariantCulture)}";
    }
    private static bool ValidEndpoint(string host, int port) { try { _ = EndpointKey(host, port); return true; } catch { return false; } }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Major(string value) => value.Split('.', '-', '+')[0];
    private static bool FixedHex(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left.ToUpperInvariant()), Encoding.ASCII.GetBytes(right.ToUpperInvariant()));
    private static string SafeFailure(Exception exception) => exception is OperationCanceledException
        ? "Address reconciliation was cancelled after mutation intent."
        : "Address reconciliation failed after mutation intent.";
    private sealed record RunSeed(RestoreRun Run, ClusterProfile Target, PhysicalRestorePlanV1 Plan);
}
