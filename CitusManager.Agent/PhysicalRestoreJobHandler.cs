using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CitusManager.Agent;

public enum PhysicalRestoreAgentOperation
{
    StopInstance,
    PrepareDataDirectory,
    RestoreBackupSet,
    ConfigureRecovery,
    StartIsolated,
    ObserveRecoveryTarget,
    Promote,
    Resume
}

public sealed record PhysicalRestoreAuthorizationV1(
    int SchemaVersion, string TokenId, string Purpose, string Operation, string BindingDigest,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string SignatureBase64);

public sealed record PhysicalRestoreJobPayloadV1(
    int SchemaVersion, Guid RestoreRunId, Guid NodeId, Guid RecoveryPointId, int GroupId,
    string PlanHash, Guid TargetAgentId, string InstanceId, string ServiceId, string DataDirectoryHash,
    string PreRestoreSystemIdentifier, int PreRestoreTimelineId, int PreRestorePostgresMajor,
    string RestoredSystemIdentifier, int RestoredTimelineId, int RestoredPostgresMajor,
    string RepositoryId, string Stanza, string BackupSet, string RecoveryTargetName,
    IReadOnlyList<string> TablespaceMappingIds, PhysicalRestoreAuthorizationV1 Authorization);

public sealed record PhysicalRestoreResultV1(
    int SchemaVersion, PhysicalRestoreAgentOperation Operation, string InstanceId, string DataDirectoryHash,
    string PlanHash, Guid RestoreRunId, Guid NodeId, bool MutationCommitted, bool RecoveryRequired,
    string BindingDigest, string RecoveryTargetName, string PreRestoreSystemIdentifier, int PreRestoreTimelineId,
    int PreRestorePostgresMajor,
    string RestoredSystemIdentifier, int RestoredTimelineId, int RestoredPostgresMajor,
    string EvidenceCode, DateTimeOffset ObservedAt, bool? TargetReached = null, bool? Paused = null,
    string? SystemIdentifier = null, int? TimelineId = null, int? PostgresMajor = null);

public sealed class PhysicalRestoreRecoveryRequiredException(string message) : AgentJobValidationException(message);

public interface IPhysicalRestoreMutationExecutor
{
    Task ExecuteAsync(PhysicalRestoreAgentOperation operation, AgentPhysicalRestoreTarget target,
        PhysicalRestoreJobPayloadV1 payload, CancellationToken cancellationToken);
    Task<PhysicalRestoreObservation> ObserveAsync(AgentPhysicalRestoreTarget target,
        PhysicalRestoreJobPayloadV1 payload, CancellationToken cancellationToken);
}

public sealed record PhysicalRestoreObservation(bool TargetReached, bool Paused, string SystemIdentifier,
    int TimelineId, int PostgresMajor);

public sealed class PhysicalRestoreMutationExecutor(
    SafeAgentProcessRunner runner) : IPhysicalRestoreMutationExecutor
{
    public async Task ExecuteAsync(PhysicalRestoreAgentOperation operation, AgentPhysicalRestoreTarget target,
        PhysicalRestoreJobPayloadV1 payload, CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case PhysicalRestoreAgentOperation.PrepareDataDirectory:
                PhysicalRestorePathSafety.Prepare(target, payload.RestoreRunId);
                return;
            case PhysicalRestoreAgentOperation.ConfigureRecovery:
                PhysicalRestorePathSafety.WriteRecoveryConfiguration(target, payload.RecoveryTargetName, payload.RestoredPostgresMajor);
                return;
        }
        var processOperation = operation switch
        {
            PhysicalRestoreAgentOperation.StopInstance => AgentProcessOperation.PhysicalStopInstance,
            PhysicalRestoreAgentOperation.RestoreBackupSet => AgentProcessOperation.PhysicalPgBackRestRestore,
            PhysicalRestoreAgentOperation.StartIsolated => AgentProcessOperation.PhysicalStartIsolated,
            PhysicalRestoreAgentOperation.Promote => AgentProcessOperation.PhysicalPromote,
            PhysicalRestoreAgentOperation.Resume => AgentProcessOperation.PhysicalResume,
            _ => throw new AgentProcessException("Agent physical restore mutation is not installed.")
        };
        var diagnostic = await runner.RunAsync(Request(processOperation, target, payload), cancellationToken);
        if (diagnostic.ExitCode != 0 || diagnostic.TimedOut || diagnostic.Cancelled || diagnostic.OutputLimitExceeded)
            throw new AgentProcessException("Agent physical restore wrapper failed safely.");
    }

    public async Task<PhysicalRestoreObservation> ObserveAsync(AgentPhysicalRestoreTarget target,
        PhysicalRestoreJobPayloadV1 payload, CancellationToken cancellationToken)
    {
        var execution = await runner.RunCapturedAsync(Request(AgentProcessOperation.PhysicalObserveRecovery, target, payload), cancellationToken);
        if (execution.Diagnostic.ExitCode != 0 || execution.Diagnostic.TimedOut || execution.Diagnostic.Cancelled ||
            execution.Diagnostic.OutputLimitExceeded || execution.StandardOutput.Length is 0 or > 65_536)
            throw new AgentProcessException("Agent physical restore observation failed safely.");
        try
        {
            var result = JsonSerializer.Deserialize<PhysicalRestoreObservation>(execution.StandardOutput,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
            return result ?? throw new AgentProcessException("Agent physical restore observation is invalid.");
        }
        catch (JsonException) { throw new AgentProcessException("Agent physical restore observation is invalid."); }
    }

    private static AgentProcessRequest Request(AgentProcessOperation operation, AgentPhysicalRestoreTarget target,
        PhysicalRestoreJobPayloadV1 payload) => new(operation, target.InstanceId, payload.RepositoryId, payload.Stanza,
        payload.BackupSet, ServiceId: target.ServiceId, DataDirectory: target.DataDirectory,
        RecoveryTargetName: payload.RecoveryTargetName, TablespaceMappingIds: payload.TablespaceMappingIds);
}

public sealed class PhysicalRestoreJobHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly Guid _agentId;
    private readonly AgentProcessSafetyOptions _options;
    private readonly AgentDurableIdempotencyStore _store;
    private readonly IPhysicalRestoreMutationExecutor _executor;
    private readonly TimeProvider _time;
    private readonly byte[] _authorizationSpki;

    public PhysicalRestoreJobHandler(Guid agentId, AgentProcessSafetyOptions options,
        AgentDurableIdempotencyStore store, IPhysicalRestoreMutationExecutor executor, TimeProvider? timeProvider = null)
    {
        _agentId = agentId;
        _options = options;
        _store = store;
        _executor = executor;
        _time = timeProvider ?? TimeProvider.System;
        if (agentId == Guid.Empty || string.IsNullOrWhiteSpace(options.RestoreAuthorizationPublicKeyPem))
            throw new AgentJobValidationException("Agent physical restore authorization configuration is invalid.");
        _authorizationSpki = RestoreAuthorizationKey.ParseSubjectPublicKeyInfo(options.RestoreAuthorizationPublicKeyPem);
    }

    public async Task<PhysicalRestoreResultV1> HandleAsync(Guid authenticatedAgentId, string acquiredInstanceId,
        AgentJobEnvelopeV1 job, CancellationToken cancellationToken)
    {
        var (operation, payload, target) = Validate(authenticatedAgentId, acquiredInstanceId, job);
        var fingerprint = Hash(CanonicalJob(job));
        if (operation == PhysicalRestoreAgentOperation.ObserveRecoveryTarget)
        {
            return await _store.ExecuteAsync(job.IdempotencyKey, fingerprint, payload.Authorization.TokenId, async ct =>
            {
                var observed = await _executor.ObserveAsync(target, payload, ct);
                if (observed.SystemIdentifier != payload.RestoredSystemIdentifier || observed.TimelineId != payload.RestoredTimelineId ||
                    observed.PostgresMajor != payload.RestoredPostgresMajor)
                    throw new AgentJobValidationException("Agent physical restore observation identity is invalid.");
                return Result(operation, payload, false, "observed", observed);
            }, cancellationToken);
        }

        try
        {
            return await _store.ExecuteWithDurableProgressAsync(job.IdempotencyKey, fingerprint, payload.Authorization.TokenId, async (progress, ct) =>
            {
                if (progress.Stage is not null)
                    throw new PhysicalRestoreRecoveryRequiredException("Physical restore mutation has uncertain prior progress; operator recovery is required.");
                await progress.PersistAsync("mutation-intent", CancellationToken.None);
                try { await _executor.ExecuteAsync(operation, target, payload, ct); }
                catch (Exception exception) when (exception is OperationCanceledException or AgentProcessException or IOException or UnauthorizedAccessException)
                { throw new PhysicalRestoreRecoveryRequiredException("Physical restore mutation outcome is uncertain; operator recovery is required."); }
                return Result(operation, payload, true, "completed", null);
            }, cancellationToken);
        }
        catch (PhysicalRestoreRecoveryRequiredException) { throw; }
        catch (AgentDurableProgressConflictException)
        { throw new PhysicalRestoreRecoveryRequiredException("Physical restore mutation has uncertain prior progress; operator recovery is required."); }
    }

    private (PhysicalRestoreAgentOperation Operation, PhysicalRestoreJobPayloadV1 Payload, AgentPhysicalRestoreTarget Target)
        Validate(Guid authenticatedAgentId, string acquiredInstanceId, AgentJobEnvelopeV1 job)
    {
        var now = _time.GetUtcNow();
        if (authenticatedAgentId != _agentId || job.SchemaVersion != 1 || job.JobId == Guid.Empty ||
            !Enum.TryParse<PhysicalRestoreAgentOperation>(job.Operation, false, out var operation) ||
            !SafeName(job.Nonce) || !SafeName(job.IdempotencyKey) ||
            job.ExpiresAt <= now || job.LeaseExpiresAt <= now || job.IssuedAt > now.AddMinutes(2) ||
            job.ExpiresAt < job.IssuedAt || job.ExpiresAt > job.IssuedAt.AddMinutes(30) ||
            job.LeaseExpiresAt > job.ExpiresAt || job.LeaseExpiresAt > now.AddMinutes(5))
            throw new AgentJobValidationException("Agent physical restore envelope is invalid or expired.");
        RequireExactPayload(job.Payload);
        PhysicalRestoreJobPayloadV1 payload;
        try { payload = job.Payload.Deserialize<PhysicalRestoreJobPayloadV1>(JsonOptions)!; }
        catch (JsonException) { throw new AgentJobValidationException("Agent physical restore payload is invalid."); }
        if (payload is null || payload.Authorization is null || payload.TablespaceMappingIds is null ||
            payload.SchemaVersion != 1 || payload.RestoreRunId == Guid.Empty || payload.NodeId == Guid.Empty ||
            payload.RecoveryPointId == Guid.Empty || payload.GroupId < 0 || payload.TargetAgentId != _agentId ||
            payload.InstanceId != acquiredInstanceId || payload.PlanHash.Length != 64 || !payload.PlanHash.All(Uri.IsHexDigit) ||
            payload.DataDirectoryHash.Length != 64 || !payload.DataDirectoryHash.All(Uri.IsHexDigit) ||
            !ulong.TryParse(payload.PreRestoreSystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var preSysid) || preSysid == 0 ||
            !ulong.TryParse(payload.RestoredSystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var restoredSysid) || restoredSysid == 0 ||
            payload.PreRestoreTimelineId <= 0 || payload.RestoredTimelineId <= 0 ||
            payload.PreRestorePostgresMajor is < 14 or > 18 || payload.RestoredPostgresMajor is < 14 or > 18 ||
            !ValidRecoveryTargetName(payload.RecoveryTargetName) ||
            !SafeName(payload.RepositoryId) || !SafeName(payload.Stanza) || !BackupLabel(payload.BackupSet) ||
            payload.TablespaceMappingIds.Count > 64 || payload.TablespaceMappingIds.Any(x => !SafeName(x)) ||
            payload.TablespaceMappingIds.Distinct(StringComparer.Ordinal).Count() != payload.TablespaceMappingIds.Count)
            throw new AgentJobValidationException("Agent physical restore binding is invalid.");
        var target = _options.PhysicalRestoreTargets.SingleOrDefault(x => x.InstanceId == payload.InstanceId)
            ?? throw new AgentJobValidationException("Agent physical restore target is not allowlisted.");
        if (target.ServiceId != payload.ServiceId || target.SystemIdentifier != payload.PreRestoreSystemIdentifier ||
            target.TimelineId != payload.PreRestoreTimelineId || target.PostgresMajor != payload.PreRestorePostgresMajor ||
            !FixedEquals(target.DataDirectoryHash, payload.DataDirectoryHash) ||
            !FixedEquals(PostgresIdentityJobHandler.HashPath(target.DataDirectory), payload.DataDirectoryHash) ||
            payload.TablespaceMappingIds.Any(id => target.Tablespaces.All(x => x.MappingId != id)))
            throw new AgentJobValidationException("Agent physical restore target binding is invalid.");
        EnsureCapability(operation);
        ValidateAuthorization(operation, payload, now, job);
        return (operation, payload, target);
    }

    private void ValidateAuthorization(PhysicalRestoreAgentOperation operation, PhysicalRestoreJobPayloadV1 payload,
        DateTimeOffset now, AgentJobEnvelopeV1 job)
    {
        var auth = payload.Authorization;
        var purpose = operation is PhysicalRestoreAgentOperation.Promote or PhysicalRestoreAgentOperation.Resume ? "barrier" : "confirmation";
        var binding = BindingDigest(operation, payload);
        if (auth.SchemaVersion != 1 || auth.Purpose != purpose || auth.Operation != operation.ToString() ||
            auth.ExpiresAt <= now || auth.IssuedAt > now.AddMinutes(2) || auth.ExpiresAt < auth.IssuedAt ||
            auth.ExpiresAt > auth.IssuedAt.AddMinutes(15) || auth.IssuedAt < job.IssuedAt.AddMinutes(-2) ||
            auth.ExpiresAt > job.ExpiresAt || !SafeName(auth.TokenId) || auth.BindingDigest.Length != 64 ||
            !auth.BindingDigest.All(Uri.IsHexDigit) || auth.SignatureBase64.Length is 0 or > 1024 ||
            job.IdempotencyKey != ActionKey(operation, payload) || !FixedEquals(binding, auth.BindingDigest))
            throw new AgentJobValidationException("Agent physical restore authorization binding is invalid.");
        byte[] signature;
        try { signature = Convert.FromBase64String(auth.SignatureBase64); }
        catch (FormatException) { throw new AgentJobValidationException("Agent physical restore authorization signature is invalid."); }
        using var key = ECDsa.Create();
        try { key.ImportSubjectPublicKeyInfo(_authorizationSpki, out var read); if (read != _authorizationSpki.Length) throw new CryptographicException(); }
        catch (CryptographicException) { throw new AgentJobValidationException("Agent physical restore authorization key is invalid."); }
        var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation,
            auth.BindingDigest, auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        if (!key.VerifyData(Encoding.UTF8.GetBytes(canonical), signature, HashAlgorithmName.SHA256))
            throw new AgentJobValidationException("Agent physical restore authorization signature is invalid.");
    }

    public static string BindingDigest(PhysicalRestoreAgentOperation operation, PhysicalRestoreJobPayloadV1 payload) => Hash(string.Join('|',
        1, operation, payload.RestoreRunId.ToString("D"), payload.NodeId.ToString("D"), payload.RecoveryPointId.ToString("D"),
        payload.GroupId, payload.PlanHash, payload.TargetAgentId.ToString("D"), payload.InstanceId, payload.ServiceId,
        payload.DataDirectoryHash, payload.PreRestoreSystemIdentifier, payload.PreRestoreTimelineId, payload.PreRestorePostgresMajor,
        payload.RestoredSystemIdentifier, payload.RestoredTimelineId, payload.RestoredPostgresMajor,
        payload.RepositoryId, payload.Stanza, payload.BackupSet, payload.RecoveryTargetName,
        string.Join(',', payload.TablespaceMappingIds.Order(StringComparer.Ordinal))));

    public static string ActionKey(PhysicalRestoreAgentOperation operation, PhysicalRestoreJobPayloadV1 payload) =>
        $"restore:{payload.RestoreRunId:N}:{payload.NodeId:N}:{operation}";

    private void EnsureCapability(PhysicalRestoreAgentOperation operation)
    {
        var enabled = operation switch
        {
            PhysicalRestoreAgentOperation.StopInstance => _options.AllowPhysicalStop,
            PhysicalRestoreAgentOperation.PrepareDataDirectory => _options.AllowPhysicalPrepare,
            PhysicalRestoreAgentOperation.RestoreBackupSet => _options.AllowPhysicalRestore,
            PhysicalRestoreAgentOperation.ConfigureRecovery => _options.AllowPhysicalConfigureRecovery,
            PhysicalRestoreAgentOperation.StartIsolated => _options.AllowPhysicalStartIsolated,
            PhysicalRestoreAgentOperation.ObserveRecoveryTarget => _options.AllowPhysicalObserve,
            PhysicalRestoreAgentOperation.Promote or PhysicalRestoreAgentOperation.Resume => _options.AllowPhysicalPromoteResume,
            _ => false
        };
        if (!enabled) throw new AgentJobValidationException("Agent physical restore capability is disabled.");
    }

    private PhysicalRestoreResultV1 Result(PhysicalRestoreAgentOperation operation, PhysicalRestoreJobPayloadV1 payload,
        bool mutation, string evidence, PhysicalRestoreObservation? observed) => new(1, operation, payload.InstanceId,
        payload.DataDirectoryHash, payload.PlanHash, payload.RestoreRunId, payload.NodeId, mutation, false,
        BindingDigest(operation, payload),
        payload.RecoveryTargetName, payload.PreRestoreSystemIdentifier, payload.PreRestoreTimelineId,
        payload.PreRestorePostgresMajor,
        payload.RestoredSystemIdentifier, payload.RestoredTimelineId, payload.RestoredPostgresMajor, evidence,
        _time.GetUtcNow(), observed?.TargetReached, observed?.Paused, observed?.SystemIdentifier,
        observed?.TimelineId, observed?.PostgresMajor);

    private static string CanonicalJob(AgentJobEnvelopeV1 job) => string.Join('|', job.SchemaVersion, job.JobId,
        job.Operation, job.IdempotencyKey, job.Nonce, job.IssuedAt.ToUniversalTime().ToString("O"),
        job.ExpiresAt.ToUniversalTime().ToString("O"), job.Payload.GetRawText());
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool FixedEquals(string left, string right) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    private static bool SafeName(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
    private static bool BackupLabel(string value) => Regex.IsMatch(value, "\\A[0-9]{8}-[0-9]{6}F(?:_[0-9]{8}-[0-9]{6}[DI])?\\z", RegexOptions.CultureInvariant);
    private static bool ValidRecoveryTargetName(string value) => value.Length is > 0 and <= 63 &&
        Encoding.UTF8.GetByteCount(value) <= 63 && Regex.IsMatch(value, "\\A[a-z0-9_]+\\z", RegexOptions.CultureInvariant);
    private static void RequireExactPayload(JsonElement value)
    {
        string[] expected = ["schemaVersion", "restoreRunId", "nodeId", "recoveryPointId", "groupId", "planHash",
            "targetAgentId", "instanceId", "serviceId", "dataDirectoryHash", "preRestoreSystemIdentifier", "preRestoreTimelineId",
            "preRestorePostgresMajor", "restoredSystemIdentifier", "restoredTimelineId", "restoredPostgresMajor",
            "repositoryId", "stanza", "backupSet", "recoveryTargetName", "tablespaceMappingIds", "authorization"];
        if (value.ValueKind != JsonValueKind.Object) throw new AgentJobValidationException("Agent physical restore payload is invalid.");
        var actual = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != expected.Length || actual.Except(expected, StringComparer.Ordinal).Any() || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length)
            throw new AgentJobValidationException("Agent physical restore payload contains unknown or duplicate fields.");
        var authorization = value.GetProperty("authorization");
        string[] authExpected = ["schemaVersion", "tokenId", "purpose", "operation", "bindingDigest", "issuedAt", "expiresAt", "signatureBase64"];
        if (authorization.ValueKind != JsonValueKind.Object) throw new AgentJobValidationException("Agent physical restore authorization is invalid.");
        var authActual = authorization.EnumerateObject().Select(x => x.Name).ToArray();
        if (authActual.Length != authExpected.Length || authActual.Except(authExpected, StringComparer.Ordinal).Any() || authActual.Distinct(StringComparer.Ordinal).Count() != authActual.Length)
            throw new AgentJobValidationException("Agent physical restore authorization contains unknown or duplicate fields.");
    }
}

internal static class RestoreAuthorizationKey
{
    private static readonly HashSet<string> AllowedCurves = new(StringComparer.Ordinal)
    {
        "1.2.840.10045.3.1.7", // NIST P-256
        "1.3.132.0.34",       // NIST P-384
        "1.3.132.0.35"        // NIST P-521
    };

    internal static byte[] ParseSubjectPublicKeyInfo(string pem)
    {
        try
        {
            var source = pem.AsSpan();
            if (!PemEncoding.TryFind(source, out var fields) ||
                !source[..fields.Location.Start.GetOffset(source.Length)].IsWhiteSpace() ||
                !source[fields.Location.End.GetOffset(source.Length)..].IsWhiteSpace() ||
                !source[fields.Label].SequenceEqual("PUBLIC KEY"))
                throw new AgentJobValidationException("Agent physical restore authorization key must be one public SPKI PEM block.");
            var encoded = source[fields.Base64Data];
            if (encoded.Length is 0 or > 4096) throw new AgentJobValidationException("Agent physical restore authorization key is invalid.");
            var bytes = new byte[encoded.Length];
            if (!Convert.TryFromBase64Chars(encoded, bytes, out var written) || written is 0 or > 1024)
                throw new AgentJobValidationException("Agent physical restore authorization key is invalid.");
            Array.Resize(ref bytes, written);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            var oid = key.ExportParameters(false).Curve.Oid.Value;
            if (read != bytes.Length || key.KeySize < 256 || oid is null || !AllowedCurves.Contains(oid))
                throw new AgentJobValidationException("Agent physical restore authorization key curve is not allowed.");
            return bytes;
        }
        catch (AgentJobValidationException) { throw; }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        { throw new AgentJobValidationException("Agent physical restore authorization key is invalid."); }
    }

    private static bool IsWhiteSpace(this ReadOnlySpan<char> value)
    {
        foreach (var character in value) if (!char.IsWhiteSpace(character)) return false;
        return true;
    }
}

public static class PhysicalRestorePathSafety
{
    private static bool ValidRecoveryTargetName(string value) => value.Length is > 0 and <= 63 &&
        Encoding.UTF8.GetByteCount(value) <= 63 && Regex.IsMatch(value, "\\A[a-z0-9_]+\\z", RegexOptions.CultureInvariant);

    public static void Validate(AgentPhysicalRestoreTarget target)
    {
        var path = Path.GetFullPath(target.DataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var storageRoot = Path.GetFullPath(target.StorageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root) || PathEquals(path, root) ||
            path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
            PathEquals(storageRoot, Path.GetPathRoot(storageRoot)!) || !IsWithin(path, storageRoot) ||
            !PathEquals(Path.GetPathRoot(path)!, Path.GetPathRoot(storageRoot)!))
            throw new AgentProcessException("Agent physical restore data directory is unsafe.");
        if (!FixedEquals(PostgresIdentityJobHandler.HashPath(path), target.DataDirectoryHash))
            throw new AgentProcessException("Agent physical restore data-directory hash is invalid.");
        RejectLinksInExistingChain(storageRoot);
        RejectLinksInExistingChain(path);
        foreach (var mapping in target.Tablespaces)
        {
            if (!Path.IsPathFullyQualified(mapping.TargetPath) || IsWithin(mapping.TargetPath, path) || IsWithin(path, mapping.TargetPath))
                throw new AgentProcessException("Agent physical restore tablespace mapping is unsafe.");
            RejectLinksInExistingChain(Path.GetFullPath(mapping.TargetPath));
        }
    }

    public static void Prepare(AgentPhysicalRestoreTarget target, Guid restoreRunId)
    {
        Validate(target);
        var path = Path.GetFullPath(target.DataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Directory.GetParent(path) ?? throw new AgentProcessException("Agent physical restore data-directory parent is invalid.");
        RejectLinksInExistingChain(parent.FullName);
        if (Directory.Exists(path))
        {
            RejectLinksInExistingChain(path); // TOCTOU checkpoint immediately before the exact rename.
            var quarantine = path + ".citus-manager-recovery-" + restoreRunId.ToString("N");
            if (Directory.Exists(quarantine) || File.Exists(quarantine))
                throw new AgentProcessException("Agent physical restore recovery quarantine already exists.");
            Directory.Move(path, quarantine);
        }
        Directory.CreateDirectory(path);
        RejectLinksInExistingChain(path);
        foreach (var mapping in target.Tablespaces)
        {
            if (Directory.Exists(mapping.TargetPath) && Directory.EnumerateFileSystemEntries(mapping.TargetPath).Any())
                throw new AgentProcessException("Agent physical restore tablespace target is not empty.");
            Directory.CreateDirectory(mapping.TargetPath);
            RejectLinksInExistingChain(mapping.TargetPath);
        }
    }

    public static void WriteRecoveryConfiguration(AgentPhysicalRestoreTarget target, string targetName, int postgresMajor) =>
        WriteRecoveryConfiguration(target, targetName, postgresMajor, null);

    internal static void WriteRecoveryConfiguration(AgentPhysicalRestoreTarget target, string targetName, int postgresMajor,
        Action<string>? mutationBoundary)
    {
        Validate(target);
        if (postgresMajor is < 14 or > 18 || !ValidRecoveryTargetName(targetName))
            throw new AgentProcessException("Agent physical restore recovery target is invalid.");
        var data = Path.GetFullPath(target.DataDirectory);
        var include = Path.Combine(data, "citus_manager_recovery.conf");
        var signal = Path.Combine(data, "recovery.signal");
        var auto = Path.Combine(data, "postgresql.auto.conf");
        RejectLinksInExistingChain(data);
        if (File.Exists(include) || File.Exists(signal))
            throw new AgentProcessException("Agent physical restore recovery configuration already exists or may be linked.");
        var existing = File.Exists(auto) ? ReadExistingAutoConfiguration(auto) : null;
        WriteNew(include, $"recovery_target_name = '{targetName}'{Environment.NewLine}recovery_target_action = 'pause'{Environment.NewLine}");
        mutationBoundary?.Invoke("include-created");
        using (var signalStream = new FileStream(signal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            signalStream.Flush(true);
        mutationBoundary?.Invoke("signal-created");
        if (existing is null)
        {
            WriteNew(auto, $"include_if_exists = 'citus_manager_recovery.conf'{Environment.NewLine}");
            mutationBoundary?.Invoke("auto-created");
        }
        else
        {
            ReplaceAutoConfiguration(auto, existing, mutationBoundary);
        }
    }

    private static void RejectLinksInExistingChain(string path)
    {
        var full = Path.GetFullPath(path);
        var current = new DirectoryInfo(Path.GetPathRoot(full)!);
        foreach (var part in full[Path.GetPathRoot(full)!.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = new DirectoryInfo(Path.Combine(current.FullName, part));
            if (!current.Exists) break;
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0 || current.LinkTarget is not null)
                throw new AgentProcessException("Agent physical restore path contains a link or reparse point.");
        }
    }
    private static bool IsWithin(string child, string parent)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(child).StartsWith(p, comparison);
    }
    private static bool PathEquals(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
        Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static bool FixedEquals(string left, string right) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    private static void WriteNew(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
        writer.Flush();
        stream.Flush(true);
    }

    private static AutoConfigurationSnapshot ReadExistingAutoConfiguration(string path)
    {
        var info = new FileInfo(path);
        RejectUnsafeRegularFile(info);
        if (info.Length is < 0 or > 1_048_576) throw new AgentProcessException("Agent PostgreSQL auto configuration exceeds the safety bound.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        var identity = WindowsIdentity(stream.SafeFileHandle);
        if (identity?.LinkCount is > 1) throw new AgentProcessException("Agent PostgreSQL auto configuration has multiple hard links.");
        if (stream.Length != info.Length) throw new AgentProcessException("Agent PostgreSQL auto configuration changed during validation.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new AgentProcessException("Agent PostgreSQL auto configuration is not strict UTF-8."); }
        if (text.Contains('\0') || HasRecoveryConflict(text))
            throw new AgentProcessException("Agent PostgreSQL auto configuration conflicts with managed recovery settings.");
        return new(bytes, info.Length, info.LastWriteTimeUtc, info.Attributes,
            !OperatingSystem.IsWindows() ? File.GetUnixFileMode(path) : null, identity);
    }

    private static void ReplaceAutoConfiguration(string path, AutoConfigurationSnapshot snapshot, Action<string>? mutationBoundary)
    {
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, ".citus-manager-auto-" + Guid.NewGuid().ToString("N") + ".tmp");
        var include = Encoding.UTF8.GetBytes("include_if_exists = 'citus_manager_recovery.conf'" + Environment.NewLine);
        var needsNewLine = snapshot.Bytes.Length > 0 && snapshot.Bytes[^1] != (byte)'\n';
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(snapshot.Bytes);
                if (needsNewLine) stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
                stream.Write(include);
                stream.Flush(true);
            }
            if (!OperatingSystem.IsWindows() && snapshot.UnixMode is { } mode) File.SetUnixFileMode(temporary, mode);
            mutationBoundary?.Invoke("auto-temp-flushed");
            EnsureAutoConfigurationUnchanged(path, snapshot);
            mutationBoundary?.Invoke("before-auto-replace");
            File.Move(temporary, path, true); // same-directory rename/replace; never a cross-volume copy.
            RejectUnsafeRegularFile(new FileInfo(path));
            mutationBoundary?.Invoke("auto-replaced");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void EnsureAutoConfigurationUnchanged(string path, AutoConfigurationSnapshot snapshot)
    {
        var info = new FileInfo(path);
        RejectUnsafeRegularFile(info);
        if (info.Length != snapshot.Length || info.LastWriteTimeUtc != snapshot.LastWriteTimeUtc || info.Attributes != snapshot.Attributes)
            throw new AgentProcessException("Agent PostgreSQL auto configuration changed before atomic replacement.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var identity = WindowsIdentity(stream.SafeFileHandle);
        if (identity?.LinkCount is > 1 || snapshot.WindowsIdentity is not null && identity != snapshot.WindowsIdentity)
            throw new AgentProcessException("Agent PostgreSQL auto configuration link identity changed.");
        var digest = SHA256.HashData(stream);
        if (!CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(snapshot.Bytes)))
            throw new AgentProcessException("Agent PostgreSQL auto configuration content changed before atomic replacement.");
    }

    private static bool HasRecoveryConflict(string text)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var value = line.TrimStart().TrimStart('\uFEFF').TrimStart();
            if (value.StartsWith('#')) continue;
            if (value.StartsWith("recovery_target_lsn", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("recovery_target_name", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("recovery_target_action", StringComparison.OrdinalIgnoreCase) ||
                value.Contains("citus_manager_recovery.conf", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void RejectUnsafeRegularFile(FileInfo info)
    {
        info.Refresh();
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            info.LinkTarget is not null)
            throw new AgentProcessException("Agent PostgreSQL auto configuration is not an exact regular non-link file.");
    }

    private static WindowsFileIdentity? WindowsIdentity(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!GetFileInformationByHandle(handle, out var information))
            throw new AgentProcessException("Agent PostgreSQL auto configuration link identity is unavailable.");
        return new(information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow, information.NumberOfLinks);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    private sealed record AutoConfigurationSnapshot(byte[] Bytes, long Length, DateTime LastWriteTimeUtc,
        FileAttributes Attributes, UnixFileMode? UnixMode, WindowsFileIdentity? WindowsIdentity);
    private sealed record WindowsFileIdentity(uint VolumeSerialNumber, ulong FileIndex, uint LinkCount);
}
