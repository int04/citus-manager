using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace CitusManager.Services;

public sealed class CitusRecoveryPointOptions
{
    public const string SectionName = "Backup:RecoveryPoint";
    public bool Enabled { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 30;
    public int CrashRecoverySafetySeconds { get; set; } = 60;
}

public sealed record CitusRecoveryPointCapture(
    Guid OperationId, Guid RequestId, OperationStatus Status, string Name,
    string? CoordinatorLsn, DateTimeOffset? CapturedAt,
    long? DurationMilliseconds, string? SafeError);

public interface ICitusRecoveryPointService
{
    Task<CitusRecoveryPointCapture> CreateAsync(
        Guid clusterId, Guid requestId, string typedConfirmation, Guid actorId,
        CancellationToken cancellationToken);
}

public interface IHighImpactRestorePointExecutor
{
    bool IsConfiguredFor(ClusterProfile cluster);
    Task<string?> ExecuteAsync(
        ClusterProfile cluster, string functionSchema, string restorePointName,
        CancellationToken cancellationToken);
}

/// <summary>
/// Dedicated credential boundary for the only high-impact SQL in BR-0501. It never reads or falls
/// back to <see cref="ClusterProfile.Username"/> or <see cref="ClusterProfile.ProtectedPassword"/>.
/// </summary>
public sealed class HighImpactRestorePointExecutor(IOptions<CitusRecoveryPointOptions> configured)
    : IHighImpactRestorePointExecutor
{
    internal const string FunctionSignature = "citus_create_restore_point(text)";
    internal const string FunctionName = "citus_create_restore_point";
    private readonly CitusRecoveryPointOptions options = configured.Value;

    private bool HasCredential => options.Enabled &&
        !string.IsNullOrWhiteSpace(options.Username) &&
        !string.IsNullOrWhiteSpace(options.Password) &&
        options.CommandTimeoutSeconds is >= 1 and <= 120;

    public async Task<string?> ExecuteAsync(
        ClusterProfile cluster, string functionSchema, string restorePointName,
        CancellationToken cancellationToken)
    {
        if (!IsConfiguredFor(cluster))
            throw new InvalidOperationException("High-impact restore-point credentials are not configured.");

        var connectionString = BuildConnectionString(cluster);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.CommandTimeoutSeconds));
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(deadline.Token);
            await using var command = new NpgsqlCommand(BuildCallSql(functionSchema), connection)
            {
                CommandTimeout = options.CommandTimeoutSeconds
            };
            command.Parameters.Add(new NpgsqlParameter<string>("name", NpgsqlDbType.Text)
            {
                TypedValue = restorePointName
            });
            return Convert.ToString(await command.ExecuteScalarAsync(deadline.Token), CultureInfo.InvariantCulture);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The cluster restore-point operation timed out.");
        }
    }

    internal string BuildConnectionString(ClusterProfile cluster)
    {
        if (!IsConfiguredFor(cluster))
            throw new InvalidOperationException("High-impact restore-point credentials are not configured.");
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = CitusConnectionFactory.ResolveConnectionHost(cluster.Host),
            Port = cluster.Port,
            Database = cluster.Database,
            Username = options.Username,
            Password = options.Password,
            ApplicationName = "CitusManager-RecoveryPoint",
            Timeout = Math.Min(options.CommandTimeoutSeconds, 30),
            CommandTimeout = options.CommandTimeoutSeconds,
            Pooling = false,
            SslMode = cluster.SslMode switch
            {
                ClusterSslMode.Disable => SslMode.Disable,
                ClusterSslMode.Prefer => SslMode.Prefer,
                ClusterSslMode.Require => SslMode.Require,
                ClusterSslMode.VerifyCa => SslMode.VerifyCA,
                ClusterSslMode.VerifyFull => SslMode.VerifyFull,
                _ => SslMode.Prefer
            }
        };
        return builder.ConnectionString;
    }

    public bool IsConfiguredFor(ClusterProfile cluster) => HasCredential &&
        (string.IsNullOrWhiteSpace(cluster.Username) ||
         !string.Equals(options.Username, cluster.Username, StringComparison.OrdinalIgnoreCase));

    internal static string BuildCallSql(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema) || schema.IndexOf('\0') >= 0)
            throw new InvalidOperationException("The restore-point capability schema is invalid.");
        var quotedSchema = $"\"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        return $"SELECT {quotedSchema}.{FunctionName}($1)::text";
    }
}

public sealed record RecoveryPointClaim(CitusRecoveryPointCapture Capture, bool Acquired);

public interface ICitusRecoveryPointStore
{
    Task<ClusterProfile> GetClusterAsync(Guid clusterId, CancellationToken cancellationToken);
    Task<RecoveryPointClaim> ClaimAsync(
        ClusterProfile cluster, Guid requestId, string name, Guid actorId,
        CancellationToken cancellationToken);
    Task<CitusRecoveryPointCapture> CompleteAsync(
        Guid operationId, Guid requestId, string name, string coordinatorLsn, DateTimeOffset capturedAt,
        long durationMilliseconds, Guid actorId, CancellationToken cancellationToken);
    Task<CitusRecoveryPointCapture> FailAsync(
        Guid operationId, Guid requestId, string name, string safeError,
        long durationMilliseconds, Guid actorId, CancellationToken cancellationToken);
    Task<CitusRecoveryPointCapture> MarkUncertainAsync(
        Guid operationId, Guid requestId, string name, long durationMilliseconds,
        Guid actorId, CancellationToken cancellationToken);
}

public sealed class CitusRecoveryPointStore(
    ControlDbContext db,
    IOptions<CitusRecoveryPointOptions> configured,
    TimeProvider timeProvider) : ICitusRecoveryPointStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ClusterProfile> GetClusterAsync(Guid clusterId, CancellationToken cancellationToken) =>
        await db.Clusters.SingleOrDefaultAsync(x => x.Id == clusterId && x.IsEnabled, cancellationToken)
        ?? throw new KeyNotFoundException("Enabled cluster not found.");

    public async Task<RecoveryPointClaim> ClaimAsync(
        ClusterProfile cluster, Guid requestId, string name, Guid actorId,
        CancellationToken cancellationToken)
    {
        var key = IdempotencyKey(requestId);
        var existing = await db.Operations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ClusterId == cluster.Id && x.IdempotencyKey == key, cancellationToken);
        if (existing is not null)
            return new(await RecoverStaleAsync(existing, requestId, actorId, cancellationToken), false);

        var plan = JsonSerializer.Serialize(new
        {
            requestId,
            name,
            signature = HighImpactRestorePointExecutor.FunctionSignature,
            evidenceScope = "CoordinatorLsnOnly_NotValidatedRecoverySet"
        }, JsonOptions);
        var operation = new ClusterOperation
        {
            ClusterId = cluster.Id,
            Kind = OperationKind.CreateClusterRestorePoint,
            Risk = OperationRisk.Impact,
            Status = OperationStatus.Running,
            PlanJson = plan,
            PlanHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan))),
            IdempotencyKey = key,
            RequestedBy = actorId,
            ApprovedBy = actorId,
            RequestedAt = DateTimeOffset.UtcNow,
            ApprovedAt = DateTimeOffset.UtcNow,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Operations.Add(operation);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return new(new(operation.Id, requestId, operation.Status, name, null, null, null, null), true);
        }
        catch (DbUpdateException)
        {
            db.Entry(operation).State = EntityState.Detached;
            existing = await db.Operations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ClusterId == cluster.Id && x.IdempotencyKey == key, cancellationToken);
            if (existing is null) throw;
            return new(await RecoverStaleAsync(existing, requestId, actorId, cancellationToken), false);
        }
    }

    public Task<CitusRecoveryPointCapture> CompleteAsync(
        Guid operationId, Guid requestId, string name, string coordinatorLsn, DateTimeOffset capturedAt,
        long durationMilliseconds, Guid actorId, CancellationToken cancellationToken) =>
        FinishAsync(operationId, requestId, name, OperationStatus.Succeeded, coordinatorLsn, capturedAt,
            null, durationMilliseconds, actorId, cancellationToken);

    public Task<CitusRecoveryPointCapture> FailAsync(
        Guid operationId, Guid requestId, string name, string safeError,
        long durationMilliseconds, Guid actorId, CancellationToken cancellationToken) =>
        FinishAsync(operationId, requestId, name, OperationStatus.Failed, null, null,
            safeError, durationMilliseconds, actorId, cancellationToken);

    public Task<CitusRecoveryPointCapture> MarkUncertainAsync(
        Guid operationId, Guid requestId, string name, long durationMilliseconds,
        Guid actorId, CancellationToken cancellationToken) =>
        FinishAsync(operationId, requestId, name, OperationStatus.RecoveryRequired, null, null,
            CitusRecoveryPointService.GenericUncertainError, durationMilliseconds, actorId, cancellationToken);

    private async Task<CitusRecoveryPointCapture> FinishAsync(
        Guid operationId, Guid requestId, string name, OperationStatus status,
        string? coordinatorLsn, DateTimeOffset? capturedAt, string? safeError, long durationMilliseconds,
        Guid actorId, CancellationToken cancellationToken)
    {
        var operation = await db.Operations.SingleAsync(x => x.Id == operationId, cancellationToken);
        if (operation.Status != OperationStatus.Running)
            return ToCapture(operation, requestId);

        operation.Status = status;
        operation.CompletedAt = DateTimeOffset.UtcNow;
        operation.SafeError = safeError;
        operation.ResultJson = JsonSerializer.Serialize(new
        {
            requestId,
            name,
            coordinatorLsn,
            capturedAt,
            durationMilliseconds,
            classification = "CaptureEvidenceOnly",
            recoverySetValidated = false
        }, JsonOptions);
        var action = status switch
        {
            OperationStatus.Succeeded => "backup.cluster-restore-point.succeeded",
            OperationStatus.RecoveryRequired => "backup.cluster-restore-point.recovery-required",
            _ => "backup.cluster-restore-point.failed"
        };
        db.AuditEvents.Add(ClusterService.Audit(actorId, action,
            "operation", operation.Id,
            new { requestId, name, success = status == OperationStatus.Succeeded,
                severity = status == OperationStatus.RecoveryRequired ? "Critical" : "Normal",
                durationMilliseconds, safeError }));
        await db.SaveChangesAsync(cancellationToken);
        return new(operation.Id, requestId, status, name, coordinatorLsn, capturedAt,
            durationMilliseconds, safeError);
    }

    private static CitusRecoveryPointCapture ToCapture(ClusterOperation operation, Guid requestId)
    {
        string name = string.Empty;
        string? lsn = null;
        DateTimeOffset? capturedAt = null;
        long? duration = null;
        try
        {
            using var plan = JsonDocument.Parse(operation.PlanJson);
            name = plan.RootElement.GetProperty("name").GetString() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(operation.ResultJson))
            {
                using var result = JsonDocument.Parse(operation.ResultJson);
                if (result.RootElement.TryGetProperty("coordinatorLsn", out var lsnElement) &&
                    lsnElement.ValueKind == JsonValueKind.String)
                    lsn = lsnElement.GetString();
                if (result.RootElement.TryGetProperty("durationMilliseconds", out var durationElement) &&
                    durationElement.TryGetInt64(out var value))
                    duration = value;
                if (result.RootElement.TryGetProperty("capturedAt", out var capturedElement) &&
                    capturedElement.TryGetDateTimeOffset(out var capturedValue))
                    capturedAt = capturedValue;
            }
        }
        catch (JsonException)
        {
            // Historical evidence is intentionally not repaired or guessed on replay.
        }
        return new(operation.Id, requestId, operation.Status, name, lsn, capturedAt, duration, operation.SafeError);
    }

    internal static string IdempotencyKey(Guid requestId) => $"cluster-restore-point:{requestId:N}";

    private async Task<CitusRecoveryPointCapture> RecoverStaleAsync(
        ClusterOperation existing, Guid requestId, Guid actorId, CancellationToken cancellationToken)
    {
        var safetySeconds = Math.Clamp(configured.Value.CrashRecoverySafetySeconds, 30, 3600);
        var commandSeconds = Math.Clamp(configured.Value.CommandTimeoutSeconds, 1, 120);
        var now = timeProvider.GetUtcNow();
        var staleBefore = now.Subtract(TimeSpan.FromSeconds(commandSeconds + safetySeconds));
        if (!IsStaleRunning(existing, staleBefore)) return ToCapture(existing, requestId);

        await using var transaction = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken);
        var updated = await db.Operations
            .Where(x => x.Id == existing.Id && x.Kind == OperationKind.CreateClusterRestorePoint &&
                        x.Status == OperationStatus.Running && x.StartedAt <= staleBefore)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, OperationStatus.RecoveryRequired)
                .SetProperty(x => x.CompletedAt, now)
                .SetProperty(x => x.SafeError, CitusRecoveryPointService.GenericUncertainError),
                cancellationToken);
        if (updated == 1)
        {
            db.AuditEvents.Add(ClusterService.Audit(actorId,
                "backup.cluster-restore-point.recovery-required", "operation", existing.Id,
                new { requestId, severity = "Critical", staleRunning = true,
                    safeError = CitusRecoveryPointService.GenericUncertainError }));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        var current = await db.Operations.AsNoTracking().SingleAsync(x => x.Id == existing.Id, cancellationToken);
        return ToCapture(current, requestId);
    }

    internal static bool IsStaleRunning(ClusterOperation operation, DateTimeOffset staleBefore) =>
        operation.Kind == OperationKind.CreateClusterRestorePoint &&
        operation.Status == OperationStatus.Running &&
        operation.StartedAt is not null && operation.StartedAt <= staleBefore;
}

public sealed partial class CitusRecoveryPointService(
    ICitusRecoveryPointStore store,
    ICitusCapabilityService capabilities,
    IHighImpactRestorePointExecutor executor,
    IPhysicalBackupLeaseService leases) : ICitusRecoveryPointService
{
    private const int PostgreSqlIdentifierMaxBytes = 63;
    internal const string RequiredSignature = "citus_create_restore_point(text)";
    internal const string GenericCapabilityError = "The exact extension-owned Citus restore-point capability is unavailable.";
    internal const string GenericCredentialError = "High-impact restore-point credentials are disabled or unconfigured.";
    internal const string GenericExecutionError = "The cluster restore-point operation failed. Check privileged database and Citus logs.";
    internal const string GenericTimeoutError = "The cluster restore-point operation exceeded its bounded timeout.";
    internal const string GenericLeaseUnavailableError = "Another physical cluster operation currently owns the exclusive cluster lease.";
    internal const string GenericUncertainError = "Restore-point outcome is uncertain; operator reconciliation is required.";

    public async Task<CitusRecoveryPointCapture> CreateAsync(
        Guid clusterId, Guid requestId, string typedConfirmation, Guid actorId,
        CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("RequestId is required.", nameof(requestId));
        RequireConfirmation(clusterId, typedConfirmation);
        var cluster = await store.GetClusterAsync(clusterId, cancellationToken);
        var name = GenerateName(DateTimeOffset.UtcNow, requestId);
        var claim = await store.ClaimAsync(cluster, requestId, name, actorId, cancellationToken);
        if (!claim.Acquired) return claim.Capture;

        var watch = Stopwatch.StartNew();
        IPhysicalBackupLeaseHandle? lease = null;
        var dispatched = false;
        try
        {
            var snapshot = await capabilities.ScanAsync(cluster, cancellationToken);
            var supportedCitus14Semantics = CitusCapabilityService.TryParseMajor(snapshot.CitusVersion, out var citusMajor) &&
                                            citusMajor >= 14;
            var capability = snapshot.ExactFunctions.SingleOrDefault(x =>
                x.Signature == RequiredSignature && x.Available &&
                string.Equals(x.ResultType, "pg_lsn", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(x.Schema));
            if (!supportedCitus14Semantics || capability is null)
                return await store.FailAsync(claim.Capture.OperationId, requestId, name,
                    GenericCapabilityError, watch.ElapsedMilliseconds, actorId, CancellationToken.None);
            if (!executor.IsConfiguredFor(cluster))
                return await store.FailAsync(claim.Capture.OperationId, requestId, name,
                    GenericCredentialError, watch.ElapsedMilliseconds, actorId, CancellationToken.None);

            var owner = $"restore-point-{Guid.NewGuid():N}";
            lease = await leases.TryAcquireAsync($"cluster:{cluster.Id:N}", claim.Capture.OperationId,
                owner, cancellationToken);
            if (lease is null)
                return await store.FailAsync(claim.Capture.OperationId, requestId, name,
                    GenericLeaseUnavailableError, watch.ElapsedMilliseconds, actorId, CancellationToken.None);
            using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, lease.LeaseLost);
            operationCancellation.Token.ThrowIfCancellationRequested();
            dispatched = true;
            var coordinatorLsn = await executor.ExecuteAsync(
                cluster, capability.Schema!, name, operationCancellation.Token);
            var capturedAt = DateTimeOffset.UtcNow;
            operationCancellation.Token.ThrowIfCancellationRequested();
            if (!IsValidLsn(coordinatorLsn))
                return await store.MarkUncertainAsync(claim.Capture.OperationId, requestId, name,
                    watch.ElapsedMilliseconds, actorId, CancellationToken.None);
            return await store.CompleteAsync(claim.Capture.OperationId, requestId, name,
                coordinatorLsn!.ToUpperInvariant(), capturedAt, watch.ElapsedMilliseconds, actorId,
                operationCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return dispatched || lease?.LeaseLost.IsCancellationRequested == true
                ? await store.MarkUncertainAsync(claim.Capture.OperationId, requestId, name,
                    watch.ElapsedMilliseconds, actorId, CancellationToken.None)
                : await store.FailAsync(claim.Capture.OperationId, requestId, name,
                    GenericExecutionError, watch.ElapsedMilliseconds, actorId, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            return dispatched
                ? await store.MarkUncertainAsync(claim.Capture.OperationId, requestId, name,
                    watch.ElapsedMilliseconds, actorId, CancellationToken.None)
                : await store.FailAsync(claim.Capture.OperationId, requestId, name,
                    GenericTimeoutError, watch.ElapsedMilliseconds, actorId, CancellationToken.None);
        }
        catch
        {
            return dispatched
                ? await store.MarkUncertainAsync(claim.Capture.OperationId, requestId, name,
                    watch.ElapsedMilliseconds, actorId, CancellationToken.None)
                : await store.FailAsync(claim.Capture.OperationId, requestId, name,
                    GenericExecutionError, watch.ElapsedMilliseconds, actorId, CancellationToken.None);
        }
        finally
        {
            if (lease is not null)
            {
                try { await lease.DisposeAsync(); }
                catch { /* TTL expiry remains the durable fail-safe. */ }
            }
        }
    }

    internal static string ExpectedConfirmation(Guid clusterId) =>
        $"CREATE RESTORE POINT {clusterId:D}";

    internal static void RequireConfirmation(Guid clusterId, string actual)
    {
        if (!string.Equals(actual, ExpectedConfirmation(clusterId), StringComparison.Ordinal))
            throw new InvalidOperationException("Typed confirmation does not match the cluster restore-point operation.");
    }

    internal static string GenerateName(DateTimeOffset timestamp, Guid requestId)
    {
        var value = $"cmrp_{timestamp.UtcDateTime:yyyyMMddHHmmssfff}_{requestId:N}";
        if (Encoding.UTF8.GetByteCount(value) > PostgreSqlIdentifierMaxBytes ||
            !RestorePointNameRegex().IsMatch(value))
            throw new InvalidOperationException("Generated restore-point name is invalid.");
        return value;
    }

    internal static bool IsValidLsn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !LsnRegex().IsMatch(value)) return false;
        var parts = value.Split('/');
        return !(ulong.Parse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture) == 0 &&
                 ulong.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture) == 0);
    }

    [GeneratedRegex("^[a-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RestorePointNameRegex();

    [GeneratedRegex("^[0-9A-Fa-f]{1,16}/[0-9A-Fa-f]{1,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex LsnRegex();
}
