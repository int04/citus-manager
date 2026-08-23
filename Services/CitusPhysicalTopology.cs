using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CitusManager.Services;

public enum PhysicalNodeCandidateKind
{
    ActivePrimary,
    StandbyCandidate
}

public sealed record PostgresTablespaceIdentity(uint Oid, string Name, string Location);

/// <summary>
/// Read-only PostgreSQL identity returned by a local/agent boundary. Binding fields are repeated in the
/// signed agent result in BR-0303/0304; the direct SQL implementation keeps the same fail-closed contract.
/// </summary>
public sealed record PostgresPhysicalIdentity(
    int BoundCitusNodeId,
    int BoundCitusGroupId,
    string BoundHost,
    int BoundPort,
    string InstanceId,
    string SystemIdentifier,
    int TimelineId,
    int PostgresMajor,
    bool IsInRecovery,
    IReadOnlyList<PostgresTablespaceIdentity> Tablespaces,
    DateTimeOffset ObservedAt,
    long? ReplicationLagBytes = null);

public sealed record PhysicalTopologyNode(
    int CitusNodeId,
    int CitusGroupId,
    string Host,
    int Port,
    string CitusRole,
    PhysicalNodeCandidateKind CandidateKind,
    string InstanceId,
    string SystemIdentifier,
    int TimelineId,
    int PostgresMajor,
    IReadOnlyList<PostgresTablespaceIdentity> Tablespaces,
    DateTimeOffset ObservedAt,
    long? ReplicationLagBytes);

public sealed record PhysicalTopologyGroup(
    int CitusGroupId,
    PhysicalTopologyNode ActivePrimary,
    IReadOnlyList<PhysicalTopologyNode> StandbyCandidates);

public sealed record CitusPhysicalTopologySnapshot(
    int FormatVersion,
    IReadOnlyList<PhysicalTopologyGroup> Groups,
    string Fingerprint,
    DateTimeOffset CapturedAt);

public interface IPostgresPhysicalIdentitySource
{
    Task<PostgresPhysicalIdentity> DiscoverAsync(
        ClusterProfile cluster, CitusNodeCapability node, CancellationToken cancellationToken);
}

public sealed class PostgresPhysicalIdentityOptions
{
    public const string SectionName = "Backup:PhysicalIdentity";
    public bool UseAgents { get; set; }
    public int AgentResultTimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// Transitional local identity adapter. It performs only PostgreSQL read-only identity/catalog queries and
/// can be replaced by the authenticated pull-agent adapter without changing topology validation.
/// </summary>
public sealed class DirectSqlPostgresPhysicalIdentitySource(ICitusConnectionFactory connections)
    : IPostgresPhysicalIdentitySource
{
    internal const string IdentitySql = """
        SELECT s.system_identifier::text,
               c.timeline_id::int,
               current_setting('server_version_num')::int,
               pg_is_in_recovery(),
               CASE WHEN pg_is_in_recovery() THEN
                   pg_wal_lsn_diff(pg_last_wal_receive_lsn(), pg_last_wal_replay_lsn())::bigint
               ELSE NULL END
        FROM pg_control_system() AS s
        CROSS JOIN pg_control_checkpoint() AS c
        """;

    internal const string TablespacesSql = """
        SELECT oid, spcname, pg_tablespace_location(oid)
        FROM pg_tablespace
        ORDER BY oid
        """;

    public async Task<PostgresPhysicalIdentity> DiscoverAsync(
        ClusterProfile cluster, CitusNodeCapability node, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = connections.Create(cluster, node.Host, node.Port);
            await connection.OpenAsync(cancellationToken);
            await using var identityCommand = new NpgsqlCommand(IdentitySql, connection);
            await using var identityReader = await identityCommand.ExecuteReaderAsync(cancellationToken);
            if (!await identityReader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("PostgreSQL physical identity query returned no row.");
            var systemIdentifier = identityReader.GetString(0);
            var timeline = identityReader.GetInt32(1);
            var postgresMajor = identityReader.GetInt32(2) / 10_000;
            var isInRecovery = identityReader.GetBoolean(3);
            long? replicationLagBytes = identityReader.IsDBNull(4) ? null : identityReader.GetInt64(4);
            await identityReader.CloseAsync();

            var tablespaces = new List<PostgresTablespaceIdentity>();
            await using var tablespaceCommand = new NpgsqlCommand(TablespacesSql, connection);
            await using var tablespaceReader = await tablespaceCommand.ExecuteReaderAsync(cancellationToken);
            while (await tablespaceReader.ReadAsync(cancellationToken))
                tablespaces.Add(new(
                    tablespaceReader.GetFieldValue<uint>(0),
                    tablespaceReader.GetString(1),
                    tablespaceReader.GetString(2)));

            return new(
                node.NodeId, node.GroupId, node.Host, node.Port,
                $"postgres:{systemIdentifier}", systemIdentifier, timeline, postgresMajor,
                isInRecovery, tablespaces, DateTimeOffset.UtcNow, replicationLagBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NpgsqlException)
        {
            throw new InvalidOperationException(
                "PostgreSQL physical identity is unavailable. Verify direct endpoint connectivity and read-only pg_control/tablespace privileges.");
        }
    }
}

/// <summary>
/// Manager-side pull-agent adapter. The agent/instance is selected by exact normalized host and port;
/// the job payload freezes the registered local data-directory hash. Result persistence is accepted
/// only after <see cref="BackupAgentProtocolService"/> validates the typed result against that row.
/// </summary>
public sealed class AgentPostgresPhysicalIdentitySource(
    ControlDbContext db,
    IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter completionWaiter,
    IOptions<PostgresPhysicalIdentityOptions> options) : IPostgresPhysicalIdentitySource
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PostgresPhysicalIdentity> DiscoverAsync(
        ClusterProfile cluster, CitusNodeCapability node, CancellationToken cancellationToken)
    {
        var host = node.Host.Trim().ToLowerInvariant();
        var matches = await db.BackupAgentInstances.AsNoTracking()
            .Include(x => x.Agent)
            .Where(x => !x.Agent!.IsRevoked && x.Port == node.Port &&
                x.Agent.HostId.ToLower() == host)
            .ToArrayAsync(cancellationToken);
        var eligible = matches.Where(x => HasIdentityCapability(x.CapabilitiesJson) &&
            HasIdentityCapability(x.Agent!.CapabilitiesJson)).ToArray();
        if (eligible.Length != 1)
            throw new InvalidOperationException("Exactly one eligible backup agent instance is required for the PostgreSQL endpoint.");
        var instance = eligible[0];
        var payload = JsonSerializer.SerializeToElement(new DiscoverPostgresIdentityPayloadV1(
            instance.InstanceId, instance.DataDirectoryHash), JsonOptions);
        var jobId = await protocol.QueueAsync(new(
            instance.AgentId, instance.Id, BackupAgentOperation.DiscoverPostgresIdentity, 1, payload,
            $"identity:{cluster.Id:N}:{node.NodeId}:{instance.Id}:{Guid.NewGuid():N}", 2), cancellationToken);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.Value.AgentResultTimeoutSeconds, 5, 120));
        var job = await completionWaiter.WaitAsync(
            jobId,
            async ct => await db.BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == jobId, ct),
            timeout,
            cancellationToken);
        if (job.Status == NodeOperationStatus.Succeeded && job.ResultJson is not null)
        {
            DiscoverPostgresIdentityResultV1 result;
            try
            {
                result = JsonSerializer.Deserialize<DiscoverPostgresIdentityResultV1>(job.ResultJson, JsonOptions)
                    ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Backup agent returned an invalid PostgreSQL identity result.");
            }
            return new(node.NodeId, node.GroupId, node.Host, node.Port, result.InstanceId,
                result.SystemIdentifier, result.TimelineId, result.PostgresMajor, result.IsInRecovery,
                result.Tablespaces.Select(x => new PostgresTablespaceIdentity(x.Oid, x.Name, x.LocationHash)).ToArray(),
                result.ObservedAt, result.ReplicationLagBytes);
        }
        if (job.Status is NodeOperationStatus.Failed or NodeOperationStatus.Cancelled)
            throw new InvalidOperationException("Backup agent could not discover PostgreSQL identity.");
        throw new InvalidOperationException("Backup agent PostgreSQL identity discovery timed out.");
    }

    private static bool HasIdentityCapability(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<BackupAgentCapability[]>(json, JsonOptions)?
                .Contains(BackupAgentCapability.PostgreSqlIdentityRead) == true;
        }
        catch (JsonException) { return false; }
    }
}

public sealed class ConfiguredPostgresPhysicalIdentitySource(
    DirectSqlPostgresPhysicalIdentitySource direct,
    AgentPostgresPhysicalIdentitySource agent,
    IOptions<PostgresPhysicalIdentityOptions> options) : IPostgresPhysicalIdentitySource
{
    public Task<PostgresPhysicalIdentity> DiscoverAsync(
        ClusterProfile cluster, CitusNodeCapability node, CancellationToken cancellationToken) =>
        options.Value.UseAgents
            ? agent.DiscoverAsync(cluster, node, cancellationToken)
            : direct.DiscoverAsync(cluster, node, cancellationToken);
}

public interface ICitusPhysicalTopologyCollector
{
    Task<CitusPhysicalTopologySnapshot> CollectAsync(
        ClusterProfile cluster, CancellationToken cancellationToken);
}

public sealed class CitusPhysicalTopologyCollector(
    ICitusCapabilityService capabilities,
    IPostgresPhysicalIdentitySource identities) : ICitusPhysicalTopologyCollector
{
    public async Task<CitusPhysicalTopologySnapshot> CollectAsync(
        ClusterProfile cluster, CancellationToken cancellationToken)
    {
        var capability = await capabilities.ScanAsync(cluster, cancellationToken);
        if (capability.Nodes.Count == 0)
            throw new InvalidOperationException("Physical topology is unavailable because Citus node metadata is empty.");
        return await BuildAsync(
            capability.Nodes,
            (node, ct) => identities.DiscoverAsync(cluster, node, ct),
            cancellationToken);
    }

    internal static async Task<CitusPhysicalTopologySnapshot> BuildAsync(
        IReadOnlyList<CitusNodeCapability> nodes,
        Func<CitusNodeCapability, CancellationToken, Task<PostgresPhysicalIdentity>> discover,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(discover);
        if (nodes.Count == 0)
            throw new InvalidOperationException("Physical topology cannot be built from empty Citus node metadata.");

        var duplicateNodeIds = nodes.GroupBy(node => node.NodeId).FirstOrDefault(group => group.Count() != 1);
        if (duplicateNodeIds is not null)
            throw new InvalidOperationException("Citus topology contains a duplicate node identifier.");
        var duplicateEndpoints = nodes
            .GroupBy(node => EndpointKey(node.Host, node.Port), StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() != 1);
        if (duplicateEndpoints is not null)
            throw new InvalidOperationException("A PostgreSQL endpoint is ambiguously registered by multiple Citus nodes.");

        var groups = new List<PhysicalTopologyGroup>();
        foreach (var group in nodes.GroupBy(node => node.GroupId).OrderBy(group => group.Key))
        {
            var activePrimaries = group.Where(IsActivePrimary).OrderBy(node => node.NodeId).ToArray();
            if (activePrimaries.Length != 1)
                throw new InvalidOperationException(
                    $"Citus group {group.Key.ToString(CultureInfo.InvariantCulture)} must have exactly one active primary.");

            var candidates = group
                .Where(node => IsActivePrimary(node) || IsStandbyCandidate(node))
                .OrderBy(node => node.NodeId)
                .ToArray();
            var discovered = new List<PhysicalTopologyNode>(candidates.Length);
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PostgresPhysicalIdentity identity;
                try
                {
                    identity = await discover(candidate, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not InvalidOperationException)
                {
                    throw new InvalidOperationException("Mandatory PostgreSQL physical identity is unavailable.");
                }
                ValidateBinding(candidate, identity);
                var kind = IsActivePrimary(candidate)
                    ? PhysicalNodeCandidateKind.ActivePrimary
                    : PhysicalNodeCandidateKind.StandbyCandidate;
                if (identity.IsInRecovery != (kind == PhysicalNodeCandidateKind.StandbyCandidate))
                    throw new InvalidOperationException("PostgreSQL recovery role does not match the registered Citus node role.");
                discovered.Add(new(
                    candidate.NodeId, candidate.GroupId, NormalizeHost(candidate.Host), candidate.Port,
                    NormalizeRole(candidate.Role), kind, identity.InstanceId, identity.SystemIdentifier,
                    identity.TimelineId, identity.PostgresMajor,
                    identity.Tablespaces.OrderBy(space => space.Oid).ToArray(),
                    identity.ObservedAt, identity.ReplicationLagBytes));
            }

            var systemIdentifiers = discovered.Select(node => node.SystemIdentifier)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (systemIdentifiers.Length != 1)
                throw new InvalidOperationException(
                    $"PostgreSQL instances in Citus group {group.Key.ToString(CultureInfo.InvariantCulture)} do not share one system identifier.");
            groups.Add(new(
                group.Key,
                discovered.Single(node => node.CandidateKind == PhysicalNodeCandidateKind.ActivePrimary),
                discovered.Where(node => node.CandidateKind == PhysicalNodeCandidateKind.StandbyCandidate)
                    .OrderBy(node => node.CitusNodeId).ToArray()));
        }

        var reusedSystemIdentifier = groups
            .GroupBy(group => group.ActivePrimary.SystemIdentifier, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (reusedSystemIdentifier is not null)
            throw new InvalidOperationException("One PostgreSQL system identifier is ambiguously bound to multiple Citus groups.");

        var frozenGroups = groups.ToArray();
        return new(2, frozenGroups, Fingerprint(frozenGroups), DateTimeOffset.UtcNow);
    }

    internal static string Fingerprint(IReadOnlyList<PhysicalTopologyGroup> groups)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", 2);
            writer.WriteStartArray("groups");
            foreach (var group in groups.OrderBy(group => group.CitusGroupId))
            {
                writer.WriteStartObject();
                writer.WriteNumber("groupId", group.CitusGroupId);
                writer.WritePropertyName("activePrimary");
                WriteStableNode(writer, group.ActivePrimary);
                writer.WriteStartArray("standbys");
                foreach (var standby in group.StandbyCandidates.OrderBy(node => node.CitusNodeId))
                    WriteStableNode(writer, standby);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    private static void WriteStableNode(Utf8JsonWriter writer, PhysicalTopologyNode node)
    {
        writer.WriteStartObject();
        writer.WriteNumber("nodeId", node.CitusNodeId);
        writer.WriteString("host", NormalizeHost(node.Host));
        writer.WriteNumber("port", node.Port);
        writer.WriteString("role", NormalizeRole(node.CitusRole));
        writer.WriteString("candidate", node.CandidateKind.ToString());
        writer.WriteString("instanceId", node.InstanceId);
        writer.WriteString("systemIdentifier", node.SystemIdentifier);
        writer.WriteNumber("timelineId", node.TimelineId);
        writer.WriteNumber("postgresMajor", node.PostgresMajor);
        writer.WriteStartArray("tablespaces");
        foreach (var space in node.Tablespaces.OrderBy(space => space.Oid))
        {
            writer.WriteStartObject();
            writer.WriteNumber("oid", space.Oid);
            writer.WriteString("name", space.Name);
            writer.WriteString("location", space.Location);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void ValidateBinding(CitusNodeCapability node, PostgresPhysicalIdentity identity)
    {
        if (identity.BoundCitusNodeId != node.NodeId || identity.BoundCitusGroupId != node.GroupId ||
            identity.BoundPort != node.Port ||
            !string.Equals(NormalizeHost(identity.BoundHost), NormalizeHost(node.Host), StringComparison.Ordinal))
            throw new InvalidOperationException("PostgreSQL instance identity does not match its registered Citus endpoint and group binding.");
        if (string.IsNullOrWhiteSpace(identity.InstanceId) ||
            string.IsNullOrWhiteSpace(identity.SystemIdentifier) ||
            !ulong.TryParse(identity.SystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var systemId) ||
            systemId == 0 || identity.TimelineId <= 0 || identity.PostgresMajor <= 0 ||
            identity.Tablespaces is null)
            throw new InvalidOperationException("Mandatory PostgreSQL physical identity is incomplete.");
        if (identity.Tablespaces.GroupBy(space => space.Oid).Any(group => group.Count() > 1) ||
            identity.Tablespaces.Any(space => string.IsNullOrWhiteSpace(space.Name)))
            throw new InvalidOperationException("PostgreSQL tablespace identity is invalid or ambiguous.");
    }

    private static bool IsActivePrimary(CitusNodeCapability node) =>
        node.Active && NormalizeRole(node.Role) == "primary";

    private static bool IsStandbyCandidate(CitusNodeCapability node) =>
        node.Active && NormalizeRole(node.Role) is "secondary" or "standby";

    private static string NormalizeHost(string value) => value.Trim().ToLowerInvariant();
    private static string NormalizeRole(string value) => value.Trim().ToLowerInvariant();
    private static string EndpointKey(string host, int port) =>
        $"{NormalizeHost(host)}:{port.ToString(CultureInfo.InvariantCulture)}";
}

public interface ICitusPhysicalTopologyService
{
    Task<CitusPhysicalTopologySnapshot> GetAsync(Guid clusterId, CancellationToken cancellationToken);
}

public sealed class CitusPhysicalTopologyService(
    ControlDbContext db,
    ICitusPhysicalTopologyCollector collector) : ICitusPhysicalTopologyService
{
    public async Task<CitusPhysicalTopologySnapshot> GetAsync(
        Guid clusterId, CancellationToken cancellationToken)
    {
        var cluster = await db.Clusters.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == clusterId, cancellationToken)
            ?? throw new KeyNotFoundException("Cluster not found.");
        return await collector.CollectAsync(cluster, cancellationToken);
    }
}
