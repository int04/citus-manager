using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace CitusManager.Agent;

public sealed record AgentJobEnvelopeV1(
    int SchemaVersion, Guid JobId, string Operation, string IdempotencyKey, string Nonce,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset LeaseExpiresAt, JsonElement Payload);

public sealed record PostgresIdentityTablespaceV1(uint Oid, string Name, string LocationHash);

public sealed record PostgresIdentityResultV1(
    int SchemaVersion, string InstanceId, string DataDirectoryHash, string SystemIdentifier,
    int TimelineId, int PostgresMajor, bool IsInRecovery, int ServerPort,
    IReadOnlyList<PostgresIdentityTablespaceV1> Tablespaces, bool AcceptingQueries,
    DateTimeOffset ObservedAt, long? ReplicationLagBytes = null);

public sealed record AgentPostgresInstance(
    string InstanceId, int Port, string DataDirectory, string ConnectionString);

public sealed class PostgresIdentityHandlerOptions
{
    public Guid AgentId { get; init; }
    public required string DurableStorePath { get; init; }
    public required IReadOnlyList<AgentPostgresInstance> Instances { get; init; }
    public TimeSpan MaximumClockSkew { get; init; } = TimeSpan.FromMinutes(2);
}

public class AgentJobValidationException(string message) : Exception(message);

public interface IPostgresIdentityProbe
{
    Task<PostgresIdentityProbeResult> ReadAsync(AgentPostgresInstance instance, CancellationToken cancellationToken);
}

public sealed record PostgresIdentityProbeResult(
    string DataDirectory, string SystemIdentifier, int TimelineId, int PostgresMajor,
    bool IsInRecovery, int ServerPort, IReadOnlyList<PostgresIdentityTablespaceProbe> Tablespaces,
    bool AcceptingQueries, DateTimeOffset ObservedAt, long? ReplicationLagBytes = null);

public sealed record PostgresIdentityTablespaceProbe(uint Oid, string Name, string Location);

public sealed class NpgsqlPostgresIdentityProbe : IPostgresIdentityProbe
{
    internal const string ReadOnlyTransactionSql = "SET TRANSACTION READ ONLY";
    internal const string IdentitySql = """
        SELECT s.system_identifier::text,
               c.timeline_id::int,
               current_setting('server_version_num')::int,
               pg_is_in_recovery(),
               current_setting('port')::int,
               current_setting('data_directory'),
               true,
               clock_timestamp(),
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

    public async Task<PostgresIdentityProbeResult> ReadAsync(
        AgentPostgresInstance instance, CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(instance.ConnectionString)
        {
            ApplicationName = "citus-manager-agent-identity",
            Timeout = 10,
            CommandTimeout = 15
        };
        EnsureLocalHost(builder.Host ?? string.Empty);
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        await using (var readOnly = new NpgsqlCommand(ReadOnlyTransactionSql, connection, transaction))
            await readOnly.ExecuteNonQueryAsync(cancellationToken);

        string systemIdentifier;
        int timeline;
        int major;
        bool recovery;
        int port;
        string dataDirectory;
        bool accepting;
        DateTimeOffset observed;
        long? replicationLagBytes;
        await using (var command = new NpgsqlCommand(IdentitySql, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new AgentJobValidationException("PostgreSQL identity is unavailable.");
            systemIdentifier = reader.GetString(0);
            timeline = reader.GetInt32(1);
            major = reader.GetInt32(2) / 10_000;
            recovery = reader.GetBoolean(3);
            port = reader.GetInt32(4);
            dataDirectory = reader.GetString(5);
            accepting = reader.GetBoolean(6);
            observed = reader.GetFieldValue<DateTimeOffset>(7);
            replicationLagBytes = reader.IsDBNull(8) ? null : reader.GetInt64(8);
        }

        var tablespaces = new List<PostgresIdentityTablespaceProbe>();
        await using (var command = new NpgsqlCommand(TablespacesSql, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                tablespaces.Add(new(reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetString(2)));
        await transaction.CommitAsync(cancellationToken);
        return new(dataDirectory, systemIdentifier, timeline, major, recovery, port,
            tablespaces, accepting, observed, replicationLagBytes);
    }

    internal static void EnsureLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains(','))
            throw new AgentJobValidationException("PostgreSQL instance endpoint is not local.");
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)) ||
            Path.IsPathFullyQualified(host))
            return;
        throw new AgentJobValidationException("PostgreSQL instance endpoint is not local.");
    }
}

public sealed class PostgresIdentityJobHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };
    private readonly PostgresIdentityHandlerOptions _options;
    private readonly IPostgresIdentityProbe _probe;
    private readonly TimeProvider _time;
    private readonly AgentDurableIdempotencyStore _store;

    public PostgresIdentityJobHandler(
        PostgresIdentityHandlerOptions options, IPostgresIdentityProbe probe, TimeProvider? timeProvider = null,
        AgentDurableIdempotencyStore? durableStore = null)
    {
        _options = options;
        _probe = probe;
        _time = timeProvider ?? TimeProvider.System;
        ValidateConfiguration(options);
        _store = durableStore ?? new(options.DurableStorePath);
    }

    public async Task<PostgresIdentityResultV1> HandleAsync(
        Guid authenticatedAgentId, string acquiredInstanceId, AgentJobEnvelopeV1 job,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = ValidateBeforeQuery(authenticatedAgentId, acquiredInstanceId, job);
            var fingerprint = JobFingerprint(job);
            return await _store.ExecuteAsync(job.IdempotencyKey, fingerprint, job.Nonce, async ct =>
            {
                var instance = _options.Instances.Single(x => x.InstanceId == payload.InstanceId);
                var configuredHash = HashPath(instance.DataDirectory);
                if (!FixedEquals(configuredHash, payload.ExpectedDataDirectoryHash))
                    throw new AgentJobValidationException("PostgreSQL data-directory binding is invalid.");
                var observed = await _probe.ReadAsync(instance, ct);
                if (observed.ServerPort != instance.Port || !FixedEquals(HashPath(observed.DataDirectory), configuredHash))
                    throw new AgentJobValidationException("Observed PostgreSQL instance binding is invalid.");
                ValidateProbe(observed);
                return new PostgresIdentityResultV1(1, instance.InstanceId, configuredHash, observed.SystemIdentifier,
                    observed.TimelineId, observed.PostgresMajor, observed.IsInRecovery, observed.ServerPort,
                    observed.Tablespaces.OrderBy(x => x.Oid)
                        .Select(x => new PostgresIdentityTablespaceV1(x.Oid, x.Name, HashLocation(x.Location))).ToArray(),
                    observed.AcceptingQueries, observed.ObservedAt, observed.ReplicationLagBytes);
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (AgentJobValidationException) { throw; }
        catch (Exception)
        {
            // Never surface provider diagnostics, connection strings, credentials or local paths.
            throw new AgentJobValidationException("PostgreSQL identity discovery failed.");
        }
    }

    private IdentityPayload ValidateBeforeQuery(Guid authenticatedAgentId, string acquiredInstanceId, AgentJobEnvelopeV1 job)
    {
        var now = _time.GetUtcNow();
        if (_options.AgentId == Guid.Empty || authenticatedAgentId != _options.AgentId)
            throw new AgentJobValidationException("Agent binding is invalid.");
        if (job.SchemaVersion != 1 || job.JobId == Guid.Empty || job.Operation != "DiscoverPostgresIdentity" ||
            string.IsNullOrWhiteSpace(job.IdempotencyKey) || job.IdempotencyKey.Length > 255 ||
            string.IsNullOrWhiteSpace(job.Nonce) || job.Nonce.Length > 128 ||
            job.IssuedAt > now + _options.MaximumClockSkew || job.ExpiresAt <= now ||
            job.LeaseExpiresAt <= now || job.ExpiresAt < job.IssuedAt || job.LeaseExpiresAt > job.ExpiresAt)
            throw new AgentJobValidationException("Agent job envelope is invalid or expired.");
        RequireExactObject(job.Payload, "instanceId", "expectedDataDirectoryHash");
        var payload = job.Payload.Deserialize<IdentityPayload>(JsonOptions)
            ?? throw new AgentJobValidationException("Agent job payload is invalid.");
        if (string.IsNullOrWhiteSpace(payload.InstanceId) || payload.InstanceId.Length > 255 ||
            string.IsNullOrWhiteSpace(payload.ExpectedDataDirectoryHash) || payload.ExpectedDataDirectoryHash.Length != 64 ||
            !payload.ExpectedDataDirectoryHash.All(Uri.IsHexDigit) ||
            !FixedEquals(payload.InstanceId, acquiredInstanceId) ||
            _options.Instances.Count(x => x.InstanceId == payload.InstanceId) != 1)
            throw new AgentJobValidationException("Agent instance binding is invalid.");
        return payload;
    }

    private static void ValidateConfiguration(PostgresIdentityHandlerOptions options)
    {
        if (options.AgentId == Guid.Empty || string.IsNullOrWhiteSpace(options.DurableStorePath) ||
            options.Instances.Count == 0 || options.Instances.GroupBy(x => x.InstanceId, StringComparer.Ordinal).Any(x => x.Count() != 1))
            throw new AgentJobValidationException("Agent PostgreSQL allowlist configuration is invalid.");
        foreach (var instance in options.Instances)
        {
            if (string.IsNullOrWhiteSpace(instance.InstanceId) || instance.Port is < 1 or > 65535 ||
                !Path.IsPathFullyQualified(instance.DataDirectory) || string.IsNullOrWhiteSpace(instance.ConnectionString))
                throw new AgentJobValidationException("Agent PostgreSQL allowlist configuration is invalid.");
            var builder = new NpgsqlConnectionStringBuilder(instance.ConnectionString);
            NpgsqlPostgresIdentityProbe.EnsureLocalHost(builder.Host ?? string.Empty);
            if (builder.Port != instance.Port)
                throw new AgentJobValidationException("Agent PostgreSQL allowlist configuration is invalid.");
        }
    }

    private static void ValidateProbe(PostgresIdentityProbeResult result)
    {
        if (!ulong.TryParse(result.SystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
            result.TimelineId <= 0 || result.PostgresMajor < 10 || result.ServerPort is < 1 or > 65535 ||
            result.ReplicationLagBytes is < 0 ||
            result.Tablespaces.Any(x => string.IsNullOrWhiteSpace(x.Name)) ||
            result.Tablespaces.GroupBy(x => x.Oid).Any(x => x.Count() != 1))
            throw new AgentJobValidationException("PostgreSQL identity result is invalid.");
    }

    internal static string HashPath(string path)
    {
        var normalized = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        return Hash(normalized);
    }

    internal static string HashLocation(string path) =>
        string.IsNullOrEmpty(path) ? Hash("<postgres-default-tablespace>") : HashPath(path);

    private static string JobFingerprint(AgentJobEnvelopeV1 job) => Hash(string.Join('|',
        job.SchemaVersion, job.JobId.ToString("D"), job.Operation, job.Nonce,
        job.IssuedAt.ToUniversalTime().ToString("O"), job.ExpiresAt.ToUniversalTime().ToString("O"),
        job.Payload.GetRawText()));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool FixedEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static void RequireExactObject(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new AgentJobValidationException("Agent job payload is invalid.");
        var actual = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != names.Length || actual.Except(names, StringComparer.Ordinal).Any())
            throw new AgentJobValidationException("Agent job payload contains unknown fields.");
    }

    private sealed record IdentityPayload(
        [property: JsonPropertyName("instanceId")] string InstanceId,
        [property: JsonPropertyName("expectedDataDirectoryHash")] string ExpectedDataDirectoryHash);
}
