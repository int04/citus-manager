using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CitusManager.Services;

public sealed class CitusClusterChangesBlockOptions
{
    public const string SectionName = "Backup:SnapshotBlock";
    public bool Enabled { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int BlockTimeoutMilliseconds { get; set; } = 60_000;
    public int SnapshotAcknowledgementBudgetMilliseconds { get; set; } = 30_000;
    public int SafetyMarginMilliseconds { get; set; } = 10_000;
    public int CleanupTimeoutSeconds { get; set; } = 30;
    public int HeartbeatSeconds { get; set; } = 10;
    public int StartupScanLimit { get; set; } = 50;
    public int EmergencyChallengeMinutes { get; set; } = 5;
    public bool AllowUnownedEmergencyUnblock { get; set; }
}

public sealed record ClusterChangesBlockStatus(
    CitusClusterChangeBlockState State, int? WorkerPid, int? RequestorPid,
    DateTimeOffset? BlockStartTime, int? TimeoutMilliseconds, int? NodeCount)
{
    public bool IsInactive => State == CitusClusterChangeBlockState.Inactive;
}

public sealed record SnapshotBlockPreparedEvidence(int RequestorPid);
public sealed record SnapshotBlockOwnershipEvidence(
    Guid RunId, int RequestorPid, int TimeoutMilliseconds, DateTimeOffset? BlockStartTime,
    DateTimeOffset StartedAt, DateTimeOffset DeadlineAt);

public sealed class SnapshotBlockOwnershipMismatchException() : InvalidOperationException(
    "The active cluster-change block does not match Manager-owned durable evidence.");

public interface ICitusClusterChangesBlockDatabase
{
    bool IsConfiguredFor(ClusterProfile cluster);
    Task<ClusterChangesBlockStatus> GetStatusAsync(ClusterProfile cluster, CancellationToken ct);
    Task<ClusterChangesBlockStatus> AcquireAsync(ClusterProfile cluster, int timeoutMilliseconds,
        Func<SnapshotBlockPreparedEvidence, CancellationToken, Task> beforeBlock, CancellationToken ct);
    Task<ClusterChangesBlockStatus> ReleaseExpectedAsync(ClusterProfile cluster,
        SnapshotBlockOwnershipEvidence expected, CancellationToken ct);
}

public sealed class CitusClusterChangesBlockDatabase(
    IOptions<CitusClusterChangesBlockOptions> configured,
    IOptions<CitusRecoveryPointOptions> recoveryConfigured) : ICitusClusterChangesBlockDatabase
{
    internal const string CapabilitySql = """
        WITH requested(signature) AS (VALUES
          ('citus_cluster_changes_block(integer)'),
          ('citus_cluster_changes_unblock()'),
          ('citus_cluster_changes_block_status()'))
        SELECT r.signature, n.nspname, pg_get_function_result(p.oid),
               e.extname = 'citus'
        FROM requested r
        LEFT JOIN pg_proc p ON p.oid = to_regprocedure(r.signature)
        LEFT JOIN pg_namespace n ON n.oid = p.pronamespace
        LEFT JOIN pg_depend d ON d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e'
        LEFT JOIN pg_extension e ON e.oid = d.refobjid
        ORDER BY r.signature
        """;
    internal const string IdentitySql = "SELECT current_user, rolsuper, pg_backend_pid() FROM pg_roles WHERE rolname = current_user";
    private readonly CitusClusterChangesBlockOptions _options = configured.Value;
    private readonly CitusRecoveryPointOptions _recovery = recoveryConfigured.Value;

    public bool IsConfiguredFor(ClusterProfile cluster) => _options.Enabled &&
        !string.IsNullOrWhiteSpace(_options.Username) && !string.IsNullOrWhiteSpace(_options.Password) &&
        !string.Equals(_options.Username, cluster.Username, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(_options.Username, _recovery.Username, StringComparison.OrdinalIgnoreCase);

    public async Task<ClusterChangesBlockStatus> GetStatusAsync(ClusterProfile cluster, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(cluster, ct);
        var (schema, _) = await DetectWithPidAsync(connection, _options.Username!, ct);
        return await ReadStatusAsync(connection, schema, ct);
    }

    public async Task<ClusterChangesBlockStatus> AcquireAsync(ClusterProfile cluster, int timeoutMilliseconds,
        Func<SnapshotBlockPreparedEvidence, CancellationToken, Task> beforeBlock, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(cluster, ct);
        var (schema, pid) = await DetectWithPidAsync(connection, _options.Username!, ct);
        var initial = await ReadStatusAsync(connection, schema, ct);
        if (!initial.IsInactive) throw new InvalidOperationException("A cluster-change block is already present.");
        await beforeBlock(new(pid), ct); // durable ownership evidence before the first possible side effect
        await using var command = new NpgsqlCommand($"SELECT {Quote(schema)}.citus_cluster_changes_block($1)", connection)
        { CommandTimeout = Math.Clamp((timeoutMilliseconds + 999) / 1000 + 5, 6, 125) };
        command.Parameters.AddWithValue(timeoutMilliseconds);
        if (await command.ExecuteScalarAsync(ct) is not bool acquired || !acquired)
            throw new InvalidOperationException("Citus did not confirm cluster-change block acquisition.");
        var status = await ReadStatusAsync(connection, schema, ct);
        if (status.State != CitusClusterChangeBlockState.Active || status.RequestorPid != pid ||
            status.TimeoutMilliseconds != timeoutMilliseconds)
            throw new InvalidOperationException("Citus returned ambiguous cluster-change block status.");
        return status;
    }

    public async Task<ClusterChangesBlockStatus> ReleaseExpectedAsync(ClusterProfile cluster,
        SnapshotBlockOwnershipEvidence expected, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(cluster, ct); // deliberately independent session
        var (schema, _) = await DetectWithPidAsync(connection, _options.Username!, ct);
        var before = await ReadStatusAsync(connection, schema, ct);
        if (!before.IsInactive)
        {
            if (!MatchesOwnership(before, expected)) throw new SnapshotBlockOwnershipMismatchException();
            await using var command = new NpgsqlCommand($"SELECT {Quote(schema)}.citus_cluster_changes_unblock()", connection)
            { CommandTimeout = Math.Clamp(_options.CleanupTimeoutSeconds, 1, 120) };
            if (await command.ExecuteScalarAsync(ct) is not bool)
                throw new InvalidOperationException("Citus did not confirm cluster-change block release.");
        }
        var after = await ReadStatusAsync(connection, schema, ct);
        if (!after.IsInactive) throw new InvalidOperationException("Cluster-change block release was not proven inactive.");
        return after;
    }

    internal static bool MatchesOwnership(ClusterChangesBlockStatus status, SnapshotBlockOwnershipEvidence expected)
    {
        if (status.IsInactive) return true;
        if (status.RequestorPid != expected.RequestorPid ||
            status.TimeoutMilliseconds != expected.TimeoutMilliseconds || status.BlockStartTime is null)
            return false;
        if (status.BlockStartTime < expected.StartedAt || status.BlockStartTime > expected.DeadlineAt)
            return false;
        return expected.BlockStartTime is null || status.BlockStartTime == expected.BlockStartTime;
    }

    private async Task<NpgsqlConnection> OpenVerifiedAsync(ClusterProfile cluster, CancellationToken ct)
    {
        if (!IsConfiguredFor(cluster)) throw new InvalidOperationException("Dedicated snapshot-block credential is disabled or invalid.");
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = CitusConnectionFactory.ResolveConnectionHost(cluster.Host), Port = cluster.Port,
            Database = cluster.Database, Username = _options.Username, Password = _options.Password,
            ApplicationName = "CitusManager-SnapshotBlock", Pooling = false, Timeout = 15,
            CommandTimeout = Math.Clamp(_options.CleanupTimeoutSeconds, 1, 120),
            SslMode = cluster.SslMode switch { ClusterSslMode.Disable => SslMode.Disable, ClusterSslMode.Prefer => SslMode.Prefer,
                ClusterSslMode.Require => SslMode.Require, ClusterSslMode.VerifyCa => SslMode.VerifyCA,
                ClusterSslMode.VerifyFull => SslMode.VerifyFull, _ => SslMode.Prefer }
        };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static async Task<(string Schema, int Pid)> DetectWithPidAsync(NpgsqlConnection connection, string expectedUsername, CancellationToken ct)
    {
        await using var identity = new NpgsqlCommand(IdentitySql, connection);
        await using var reader = await identity.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !reader.GetBoolean(1))
            throw new InvalidOperationException("Snapshot-block credential is not a PostgreSQL superuser.");
        if (!string.Equals(reader.GetString(0), expectedUsername, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Snapshot-block session role does not match the dedicated credential.");
        var pid = reader.GetInt32(2);
        await reader.DisposeAsync();
        return (await DetectAsync(connection, ct), pid);
    }

    private static async Task<string> DetectAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var rows = new List<(string Signature, string? Schema, string? Result, bool Owned)>();
        await using var command = new NpgsqlCommand(CapabilitySql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), !reader.IsDBNull(3) && reader.GetBoolean(3)));
        if (rows.Count != 3 || rows.Any(x => !x.Owned || string.IsNullOrWhiteSpace(x.Schema)) ||
            rows.Select(x => x.Schema).Distinct(StringComparer.Ordinal).Count() != 1 ||
            rows.Single(x => x.Signature.EndsWith("block(integer)", StringComparison.Ordinal)).Result != "boolean" ||
            rows.Single(x => x.Signature.EndsWith("unblock()", StringComparison.Ordinal)).Result != "boolean" ||
            rows.Single(x => x.Signature.EndsWith("block_status()", StringComparison.Ordinal)).Result != "record")
            throw new InvalidOperationException("Exact extension-owned Citus cluster-change block capability is unavailable.");
        return rows[0].Schema!;
    }

    private static async Task<ClusterChangesBlockStatus> ReadStatusAsync(NpgsqlConnection connection, string schema, CancellationToken ct)
    {
        var sql = $"SELECT state::text, worker_pid, requestor_pid, block_start_time, timeout_ms, node_count FROM {Quote(schema)}.citus_cluster_changes_block_status()";
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Citus block status returned no row.");
        var status = new ClusterChangesBlockStatus(CitusCapabilityService.ParseBlockState(reader.GetString(0)),
            reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3), reader.IsDBNull(4) ? null : reader.GetInt32(4),
            reader.IsDBNull(5) ? null : reader.GetInt32(5));
        if (await reader.ReadAsync(ct) || status.State is CitusClusterChangeBlockState.Unknown or CitusClusterChangeBlockState.Error or CitusClusterChangeBlockState.Unavailable)
            throw new InvalidOperationException("Citus returned ambiguous cluster-change block status.");
        return status;
    }

    internal static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}

public sealed record SnapshotBlockResult(Guid OperationId, Guid RunId, SnapshotBlockPhase Phase,
    DateTimeOffset DeadlineAt, string? SafeError);

public interface ICitusClusterChangesBlockService
{
    Task<IAsyncDisposable> AcquireAsync(Guid clusterId, Guid runId, string ownerInstanceId, Guid actorId, CancellationToken ct);
    Task<ClusterChangesBlockStatus> StatusAsync(Guid clusterId, CancellationToken ct);
    Task<SnapshotBlockEmergencyPrepared> PrepareEmergencyAsync(Guid clusterId, Guid? runId, Guid actorId, CancellationToken ct);
    Task<ClusterChangesBlockStatus> ConfirmEmergencyAsync(Guid clusterId, Guid challengeId, string confirmation,
        bool acknowledgeUnowned, Guid actorId, CancellationToken ct);
}

public sealed record SnapshotBlockEmergencyPrepared(Guid ChallengeId, string ConfirmationPhrase,
    DateTimeOffset ExpiresAt, ClusterChangesBlockStatus Status);

public sealed class CitusClusterChangesBlockService(
    ControlDbContext db, ICitusClusterChangesBlockDatabase database, IPhysicalBackupLeaseService leases,
    IOptions<CitusClusterChangesBlockOptions> configured, TimeProvider clock,
    IServiceScopeFactory scopes) : ICitusClusterChangesBlockService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly CitusClusterChangesBlockOptions _options = configured.Value;

    public async Task<IAsyncDisposable> AcquireAsync(Guid clusterId, Guid runId, string ownerInstanceId, Guid actorId, CancellationToken ct)
    {
        ValidateOptions();
        var cluster = await GetCluster(clusterId, ct);
        var lease = await leases.TryAcquireAsync($"cluster:{clusterId:N}", runId, ownerInstanceId, ct)
            ?? throw new InvalidOperationException("Another physical cluster operation owns the cluster lease.");
        var now = clock.GetUtcNow();
        var input = JsonSerializer.Serialize(new { clusterId, runId, ownerInstanceId,
            timeoutMilliseconds = _options.BlockTimeoutMilliseconds }, JsonOptions);
        var row = new SnapshotBlockOperation { ClusterId = clusterId, RunId = runId, OwnerInstanceId = ownerInstanceId,
            InputHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))),
            TimeoutMilliseconds = _options.BlockTimeoutMilliseconds, HeartbeatAt = now,
            DeadlineAt = now.AddMilliseconds(_options.BlockTimeoutMilliseconds), StartedAt = now, ActorId = actorId };
        db.SnapshotBlockOperations.Add(row);
        await db.SaveChangesAsync(ct);
        var possiblyAcquired = false;
        try
        {
            var status = await database.AcquireAsync(cluster, row.TimeoutMilliseconds, async (prepared, token) =>
            {
                row.RequestorPid = prepared.RequestorPid; row.HeartbeatAt = clock.GetUtcNow();
                await db.SaveChangesAsync(token); possiblyAcquired = true;
            }, ct);
            ApplyStatus(row, status, SnapshotBlockPhase.Active); await Audit("snapshot.block.active", row, actorId, ct);
            await db.SaveChangesAsync(ct);
            return new Handle(this, lease, row, cluster, actorId, scopes, clock,
                TimeSpan.FromSeconds(Math.Clamp(_options.HeartbeatSeconds, 5, 60)));
        }
        catch
        {
            if (possiblyAcquired) await CleanupAsync(row, cluster, actorId);
            else { row.Phase = SnapshotBlockPhase.Inactive; row.CompletedAt = clock.GetUtcNow(); await db.SaveChangesAsync(CancellationToken.None); }
            await lease.DisposeAsync();
            throw;
        }
    }

    public async Task<ClusterChangesBlockStatus> StatusAsync(Guid clusterId, CancellationToken ct) =>
        await database.GetStatusAsync(await GetCluster(clusterId, ct), ct);

    public async Task<SnapshotBlockEmergencyPrepared> PrepareEmergencyAsync(Guid clusterId, Guid? runId, Guid actorId, CancellationToken ct)
    {
        var status = await StatusAsync(clusterId, ct); var now = clock.GetUtcNow();
        var expiry = now.AddMinutes(Math.Clamp(_options.EmergencyChallengeMinutes, 1, 15));
        var statusHash = StatusHash(status); var phrase = $"UNBLOCK {clusterId:D} {(runId?.ToString("D") ?? "UNOWNED")} {statusHash[..12]} {expiry.UtcDateTime:yyyyMMddHHmmss}";
        var challenge = new SnapshotBlockEmergencyChallenge { ClusterId = clusterId, RunId = runId, ActorId = actorId,
            StatusHash = statusHash, ConfirmationHash = Hash(phrase), ExpiresAt = expiry };
        db.SnapshotBlockEmergencyChallenges.Add(challenge); await db.SaveChangesAsync(ct);
        await Audit("snapshot.block.emergency-prepared", challenge.Id, actorId, new { clusterId, runId, status = status.State }, ct);
        return new(challenge.Id, phrase, expiry, status);
    }

    public async Task<ClusterChangesBlockStatus> ConfirmEmergencyAsync(Guid clusterId, Guid challengeId, string confirmation,
        bool acknowledgeUnowned, Guid actorId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var challenge = await db.SnapshotBlockEmergencyChallenges.SingleOrDefaultAsync(x => x.Id == challengeId, ct)
            ?? throw new KeyNotFoundException("Emergency challenge not found.");
        if (challenge.ClusterId != clusterId || challenge.ActorId != actorId || challenge.UsedAt is not null || challenge.ExpiresAt <= now ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(challenge.ConfirmationHash), Convert.FromHexString(Hash(confirmation))))
            throw new InvalidOperationException("Emergency unblock confirmation is invalid or expired.");
        var cluster = await GetCluster(challenge.ClusterId, ct); var status = await database.GetStatusAsync(cluster, ct);
        if (StatusHash(status) != challenge.StatusHash) throw new InvalidOperationException("Block status changed; prepare a new challenge.");
        var ownedRow = challenge.RunId is null ? null : await db.SnapshotBlockOperations.SingleOrDefaultAsync(x =>
            x.ClusterId == challenge.ClusterId && x.RunId == challenge.RunId &&
            x.Phase != SnapshotBlockPhase.Inactive && x.RequestorPid != null, ct);
        var owned = ownedRow is not null &&
            CitusClusterChangesBlockDatabase.MatchesOwnership(status, Ownership(ownedRow));
        if (!owned && (!_options.AllowUnownedEmergencyUnblock || !acknowledgeUnowned))
            throw new InvalidOperationException("Unowned block will not be released without explicit configuration and acknowledgement.");
        if (status.RequestorPid is null || status.TimeoutMilliseconds is null || status.BlockStartTime is null)
            throw new InvalidOperationException("Block identity is incomplete; prepare a new challenge after status stabilizes.");
        challenge.UsedAt = now; await db.SaveChangesAsync(ct); // consume before side effect
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(_options.CleanupTimeoutSeconds, 1, 120)));
        var expectedStatus = new SnapshotBlockOwnershipEvidence(challenge.RunId ?? Guid.Empty,
            status.RequestorPid.Value, status.TimeoutMilliseconds.Value, status.BlockStartTime,
            status.BlockStartTime.Value, status.BlockStartTime.Value);
        var released = await database.ReleaseExpectedAsync(cluster, expectedStatus, cleanup.Token);
        await Audit("snapshot.block.emergency-unblocked", challenge.Id, actorId,
            new { challenge.ClusterId, challenge.RunId, owned, severity = "Critical" }, CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None); return released;
    }

    internal async Task CleanupAsync(SnapshotBlockOperation row, ClusterProfile cluster, Guid actorId)
    {
        row.Phase = SnapshotBlockPhase.Releasing; row.HeartbeatAt = clock.GetUtcNow(); await db.SaveChangesAsync(CancellationToken.None);
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(_options.CleanupTimeoutSeconds, 1, 120)));
            if (row.RequestorPid is null) throw new SnapshotBlockOwnershipMismatchException();
            var status = await database.ReleaseExpectedAsync(cluster, Ownership(row), cleanup.Token);
            ApplyStatus(row, status, SnapshotBlockPhase.Inactive); row.CompletedAt = clock.GetUtcNow(); row.SafeError = null;
            await Audit("snapshot.block.inactive", row, actorId, CancellationToken.None);
        }
        catch (SnapshotBlockOwnershipMismatchException)
        {
            row.Phase = SnapshotBlockPhase.Uncertain;
            row.SafeError = "An external or unowned cluster-change block is active; automatic release was refused.";
            await RecordOwnershipMismatchAsync(row, actorId);
        }
        catch
        {
            row.Phase = SnapshotBlockPhase.Uncertain; row.SafeError = "Cluster-change block release could not be proven; operator action is required.";
            await Audit("snapshot.block.release-uncertain", row, actorId, CancellationToken.None, "Critical");
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    internal static SnapshotBlockOwnershipEvidence Ownership(SnapshotBlockOperation row) => new(
        row.RunId, row.RequestorPid ?? 0, row.TimeoutMilliseconds, row.BlockStartTime,
        row.StartedAt, row.DeadlineAt);

    private async Task RecordOwnershipMismatchAsync(SnapshotBlockOperation row, Guid actorId)
    {
        var now = clock.GetUtcNow(); var fingerprint = $"snapshot-block-unowned:{row.ClusterId:N}";
        var alert = await db.Alerts.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint && x.State == AlertState.Open,
            CancellationToken.None) ?? new AlertRecord { ClusterId = row.ClusterId, Fingerprint = fingerprint,
            Title = "External or unowned Citus cluster-change block",
            Detail = "Automatic release was refused. An Admin must inspect status and use the two-step emergency workflow if appropriate.",
            Severity = AlertSeverity.Critical, FirstSeenAt = now };
        alert.LastSeenAt = now;
        if (db.Entry(alert).State == EntityState.Detached) db.Alerts.Add(alert);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "snapshot.block.external-detected", "snapshot-block", row.Id,
            new { row.ClusterId, row.RunId, severity = "Critical", autoUnblock = false }));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private void ValidateOptions()
    {
        var timeout = _options.BlockTimeoutMilliseconds; var required = _options.SnapshotAcknowledgementBudgetMilliseconds + _options.SafetyMarginMilliseconds;
        if (timeout < 1_000 || timeout > 120_000 || timeout <= required)
            throw new InvalidOperationException("Snapshot block timeout must be bounded and exceed acknowledgement budget plus safety margin.");
    }

    private Task<ClusterProfile> GetCluster(Guid id, CancellationToken ct) => db.Clusters.SingleOrDefaultAsync(x => x.Id == id && x.IsEnabled, ct)
        .ContinueWith(x => x.Result ?? throw new KeyNotFoundException("Enabled cluster not found."), ct, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static void ApplyStatus(SnapshotBlockOperation row, ClusterChangesBlockStatus status, SnapshotBlockPhase phase)
    { row.Phase = phase; row.WorkerPid = status.WorkerPid; row.RequestorPid ??= status.RequestorPid; row.BlockStartTime = status.BlockStartTime; row.NodeCount = status.NodeCount; row.HeartbeatAt = DateTimeOffset.UtcNow; }
    private static string StatusHash(ClusterChangesBlockStatus s) => Hash(JsonSerializer.Serialize(s, JsonOptions));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private Task Audit(string action, SnapshotBlockOperation row, Guid actor, CancellationToken ct, string severity = "Normal") =>
        Audit(action, row.Id, actor, new { row.ClusterId, row.RunId, row.Phase, severity }, ct);
    private async Task Audit(string action, Guid resourceId, Guid actor, object detail, CancellationToken ct)
    { db.AuditEvents.Add(ClusterService.Audit(actor, action, "snapshot-block", resourceId, detail)); await db.SaveChangesAsync(ct); }

    private sealed class Handle : IAsyncDisposable
    {
        private readonly CitusClusterChangesBlockService _owner;
        private readonly IPhysicalBackupLeaseHandle _lease;
        private readonly SnapshotBlockOperation _operation;
        private readonly ClusterProfile _cluster;
        private readonly Guid _actor;
        private readonly IServiceScopeFactory _scopes;
        private readonly TimeProvider _clock;
        private readonly TimeSpan _heartbeatInterval;
        private int _disposed;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _heartbeat;

        public Handle(CitusClusterChangesBlockService owner, IPhysicalBackupLeaseHandle lease,
            SnapshotBlockOperation operation, ClusterProfile cluster, Guid actor,
            IServiceScopeFactory scopes, TimeProvider clock, TimeSpan heartbeatInterval)
        {
            _owner = owner; _lease = lease; _operation = operation; _cluster = cluster; _actor = actor;
            _scopes = scopes; _clock = clock; _heartbeatInterval = heartbeatInterval;
            _heartbeat = HeartbeatAsync();
        }

        private async Task HeartbeatAsync()
        {
            using var timer = new PeriodicTimer(_heartbeatInterval, _clock);
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    await using var scope = _scopes.CreateAsyncScope();
                    var heartbeatDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                    var updated = await heartbeatDb.SnapshotBlockOperations
                        .Where(x => x.Id == _operation.Id && x.Phase == SnapshotBlockPhase.Active && x.DeadlineAt > _clock.GetUtcNow())
                        .ExecuteUpdateAsync(x => x.SetProperty(p => p.HeartbeatAt, _clock.GetUtcNow()), _stop.Token);
                    if (updated != 1) return;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch { /* deadline and startup watchdog remain the fail-safe */ }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Cancel();
            try { await _heartbeat; } catch { }
            try { await _owner.CleanupAsync(_operation, _cluster, _actor); }
            finally { await _lease.DisposeAsync(); _stop.Dispose(); }
        }
    }
}

public sealed class SnapshotBlockStartupWatchdog(
    IServiceScopeFactory scopes, IOptions<CitusClusterChangesBlockOptions> configured,
    TimeProvider clock, ILogger<SnapshotBlockStartupWatchdog> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await ReconcileAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogCritical(ex, "Snapshot block startup watchdog failed closed."); }
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var api = scope.ServiceProvider.GetRequiredService<ICitusClusterChangesBlockDatabase>();
        var service = scope.ServiceProvider.GetRequiredService<ICitusClusterChangesBlockService>();
        var options = configured.Value; var now = clock.GetUtcNow(); var stale = now.AddSeconds(-Math.Clamp(options.HeartbeatSeconds * 3, 30, 300));
        var rows = await db.SnapshotBlockOperations.Include(x => x.Cluster)
            .Where(x => x.Phase != SnapshotBlockPhase.Inactive && (x.HeartbeatAt <= stale || x.DeadlineAt <= now))
            .OrderBy(x => x.HeartbeatAt).Take(Math.Clamp(options.StartupScanLimit, 1, 50)).ToListAsync(ct);
        foreach (var row in rows)
        {
            var liveLease = await db.PhysicalBackupLeases.AnyAsync(x =>
                x.ResourceKey == $"cluster:{row.ClusterId:N}" && x.OwnerRunId == row.RunId &&
                x.OwnerInstanceId == row.OwnerInstanceId && x.ExpiresAt > now, ct);
            if (liveLease && row.DeadlineAt > now) continue;
            ClusterChangesBlockStatus status;
            try { status = await api.GetStatusAsync(row.Cluster!, ct); }
            catch { row.Phase = SnapshotBlockPhase.Uncertain; row.SafeError = "Startup watchdog could not read cluster block status."; continue; }
            if (status.IsInactive) { row.Phase = SnapshotBlockPhase.Inactive; row.CompletedAt = now; continue; }
            var matches = row.RequestorPid is not null &&
                CitusClusterChangesBlockDatabase.MatchesOwnership(status,
                    CitusClusterChangesBlockService.Ownership(row));
            if (!matches)
            {
                row.Phase = SnapshotBlockPhase.Uncertain; row.SafeError = "An external or unowned cluster-change block is active; operator action is required.";
                await AddExternalAlertAsync(db, row.ClusterId, row.Id, row.RunId, now, ct);
                continue;
            }
            await ((CitusClusterChangesBlockService)service).CleanupAsync(row, row.Cluster!, row.ActorId);
        }

        var activeRows = await db.SnapshotBlockOperations.AsNoTracking()
            .Where(x => x.Phase != SnapshotBlockPhase.Inactive)
            .Select(x => new { x.ClusterId, x.Id, x.RunId, x.RequestorPid, x.TimeoutMilliseconds,
                x.BlockStartTime, x.StartedAt, x.DeadlineAt })
            .ToListAsync(ct);
        var clusters = await db.Clusters.AsNoTracking().Where(x => x.IsEnabled).OrderBy(x => x.Id)
            .Take(Math.Clamp(options.StartupScanLimit, 1, 50)).ToListAsync(ct);
        foreach (var cluster in clusters)
        {
            if (!api.IsConfiguredFor(cluster)) continue;
            ClusterChangesBlockStatus status;
            try { status = await api.GetStatusAsync(cluster, ct); } catch { continue; }
            if (status.IsInactive) continue;
            var owned = activeRows.Any(x => x.ClusterId == cluster.Id && x.RequestorPid is not null &&
                CitusClusterChangesBlockDatabase.MatchesOwnership(status,
                    new SnapshotBlockOwnershipEvidence(x.RunId, x.RequestorPid.Value, x.TimeoutMilliseconds,
                        x.BlockStartTime, x.StartedAt, x.DeadlineAt)));
            if (owned) continue;
            await AddExternalAlertAsync(db, cluster.Id, null, null, now, ct);
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task AddExternalAlertAsync(ControlDbContext db, Guid clusterId, Guid? operationId,
        Guid? runId, DateTimeOffset now, CancellationToken ct)
    {
        var fingerprint = $"snapshot-block-unowned:{clusterId:N}";
        var alert = db.Alerts.Local.FirstOrDefault(x => x.Fingerprint == fingerprint && x.State == AlertState.Open)
            ?? await db.Alerts.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint && x.State == AlertState.Open, ct)
            ?? new AlertRecord { ClusterId = clusterId, Fingerprint = fingerprint,
                Title = "External or unowned Citus cluster-change block",
                Detail = "Automatic release was refused. An Admin must inspect status and use the two-step emergency workflow if appropriate.",
                Severity = AlertSeverity.Critical, FirstSeenAt = now };
        alert.LastSeenAt = now;
        if (alert.Id == 0 && db.Entry(alert).State == EntityState.Detached) db.Alerts.Add(alert);
        db.AuditEvents.Add(ClusterService.Audit(null, "snapshot.block.external-detected", "snapshot-block", operationId ?? clusterId,
            new { clusterId, runId, severity = "Critical", autoUnblock = false }));
    }
}
