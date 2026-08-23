using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CitusManager.Agent;

public sealed record RestoreDrillCleanupAgentPayloadV1(int SchemaVersion, Guid DrillRunId, Guid RestoreRunId,
    string PlanHash, Guid TargetAgentId, string AgentInstanceId, string ServiceId,
    string ExpectedDataDirectoryHash, bool ResetDataDirectory, bool UnmountSnapshotStorage,
    PhysicalRestoreAuthorizationV1 Authorization);
public sealed record RestoreDrillCleanupHostEvidenceV1(string DataDirectoryHash, bool ServiceStopped,
    bool StorageUnmounted, bool DataReset);
public sealed record RestoreDrillCleanupAgentResultV1(int SchemaVersion, Guid DrillRunId, Guid RestoreRunId,
    string PlanHash, Guid TargetAgentId, string AgentInstanceId, string ServiceId,
    string DataDirectoryHash, bool ServiceStopped, bool StorageUnmounted, bool DataReset,
    string EvidenceCode, DateTimeOffset ObservedAt);

public interface IRestoreDrillCleanupHostExecutor
{
    Task<RestoreDrillCleanupHostEvidenceV1> CleanupAsync(AgentPhysicalRestoreTarget target, CancellationToken ct);
}

public sealed class RestoreDrillCleanupHostExecutor(SafeAgentProcessRunner runner) : IRestoreDrillCleanupHostExecutor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public async Task<RestoreDrillCleanupHostEvidenceV1> CleanupAsync(AgentPhysicalRestoreTarget target, CancellationToken ct)
    {
        var execution = await runner.RunCapturedAsync(new(AgentProcessOperation.RestoreDrillCleanup, target.InstanceId,
            ServiceId: target.ServiceId, DataDirectory: target.DataDirectory), ct);
        if (execution.Diagnostic.ExitCode != 0 || execution.Diagnostic.TimedOut || execution.Diagnostic.OutputLimitExceeded)
            throw new AgentProcessException("Allowlisted restore drill cleanup failed.");
        try { return JsonSerializer.Deserialize<RestoreDrillCleanupHostEvidenceV1>(execution.StandardOutput, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new AgentProcessException("Allowlisted restore drill cleanup evidence is invalid."); }
    }
}

public sealed class RestoreDrillCleanupJobHandler(Guid agentId, AgentProcessSafetyOptions options,
    AgentDurableIdempotencyStore receipts, IRestoreDrillCleanupHostExecutor executor, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly byte[] authorizationSpki = !string.IsNullOrWhiteSpace(options.RestoreAuthorizationPublicKeyPem)
        ? RestoreAuthorizationKey.ParseSubjectPublicKeyInfo(options.RestoreAuthorizationPublicKeyPem)
        : throw new AgentJobValidationException("Restore drill cleanup authorization configuration is invalid.");
    public async Task<RestoreDrillCleanupAgentResultV1> HandleAsync(Guid authenticatedAgentId, string acquiredInstanceId,
        AgentJobEnvelopeV1 job, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (authenticatedAgentId != agentId || job.Operation != "RestoreDrillCleanup" || job.SchemaVersion != 1 ||
            job.ExpiresAt <= now || job.LeaseExpiresAt <= now || job.IssuedAt > now.AddMinutes(2) ||
            job.ExpiresAt < job.IssuedAt || job.ExpiresAt > job.IssuedAt.AddMinutes(120))
            throw new AgentJobValidationException("Restore drill cleanup Agent job binding is invalid.");
        RestoreDrillCleanupAgentPayloadV1 payload;
        try { payload = job.Payload.Deserialize<RestoreDrillCleanupAgentPayloadV1>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new AgentJobValidationException("Restore drill cleanup Agent payload is invalid."); }
        var target = options.PhysicalRestoreTargets.SingleOrDefault(x => x.InstanceId == acquiredInstanceId)
            ?? throw new AgentJobValidationException("Restore drill cleanup target is not allowlisted.");
        if (!options.AllowRestoreDrillCleanup || payload.Authorization is null || payload.SchemaVersion != 1 || payload.DrillRunId == Guid.Empty ||
            payload.RestoreRunId == Guid.Empty || payload.TargetAgentId != agentId || payload.AgentInstanceId != acquiredInstanceId ||
            payload.ServiceId != target.ServiceId || !payload.ResetDataDirectory || !HashValue(payload.PlanHash) ||
            !Fixed(payload.ExpectedDataDirectoryHash, target.DataDirectoryHash))
            throw new AgentJobValidationException("Restore drill cleanup capability or exact target identity is invalid.");
        ValidateAuthorization(payload, job, now);
        var fingerprint = Hash(job.Payload.GetRawText());
        return await receipts.ExecuteWithDurableProgressAsync<RestoreDrillCleanupAgentResultV1>(job.IdempotencyKey, fingerprint, job.Nonce,
            async (progress, token) =>
            {
                if (progress.Stage is null) await progress.PersistAsync("cleanup-fenced", CancellationToken.None);
                else if (progress.Stage != "cleanup-fenced") throw new AgentDurableProgressConflictException("Cleanup progress is invalid.");
                var evidence = await executor.CleanupAsync(target, token); // fixed wrapper action; safe to replay after crash
                if (!Fixed(evidence.DataDirectoryHash, target.DataDirectoryHash) || !evidence.ServiceStopped ||
                    !evidence.DataReset || payload.UnmountSnapshotStorage && !evidence.StorageUnmounted)
                    throw new AgentJobValidationException("Cleanup readback differs from the immutable target binding.");
                return new(1, payload.DrillRunId, payload.RestoreRunId, payload.PlanHash, payload.TargetAgentId,
                    payload.AgentInstanceId, payload.ServiceId, evidence.DataDirectoryHash, evidence.ServiceStopped,
                    evidence.StorageUnmounted, evidence.DataReset, "RESTORE_DRILL_TARGET_STOPPED_AND_RESET", time.GetUtcNow());
            }, ct);
    }
    private void ValidateAuthorization(RestoreDrillCleanupAgentPayloadV1 payload, AgentJobEnvelopeV1 job, DateTimeOffset now)
    {
        var auth = payload.Authorization; var digest = BindingDigest(payload);
        if (auth.SchemaVersion != 1 || auth.Purpose != "restore-drill-cleanup" || auth.Operation != "RestoreDrillCleanup" ||
            auth.IssuedAt > now.AddMinutes(2) || auth.ExpiresAt <= now || auth.ExpiresAt <= auth.IssuedAt ||
            auth.ExpiresAt > auth.IssuedAt.AddMinutes(15) || auth.IssuedAt < job.IssuedAt.AddMinutes(-2) ||
            auth.ExpiresAt > job.ExpiresAt || auth.TokenId.Length is < 1 or > 255 || !HashValue(auth.BindingDigest) ||
            !Fixed(digest, auth.BindingDigest) || auth.SignatureBase64.Length is < 1 or > 1024)
            throw new AgentJobValidationException("Restore drill cleanup authorization binding is invalid.");
        byte[] signature;
        try { signature = Convert.FromBase64String(auth.SignatureBase64); }
        catch (FormatException) { throw new AgentJobValidationException("Restore drill cleanup authorization signature is invalid."); }
        using var key = ECDsa.Create();
        try { key.ImportSubjectPublicKeyInfo(authorizationSpki, out var read); if (read != authorizationSpki.Length) throw new CryptographicException(); }
        catch (CryptographicException) { throw new AgentJobValidationException("Restore drill cleanup authorization key is invalid."); }
        var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation,
            auth.BindingDigest, auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        if (!key.VerifyData(Encoding.UTF8.GetBytes(canonical), signature, HashAlgorithmName.SHA256))
            throw new AgentJobValidationException("Restore drill cleanup authorization signature is invalid.");
    }
    public static string BindingDigest(RestoreDrillCleanupAgentPayloadV1 p) => Hash(string.Join('|', 1,
        "restore-drill-cleanup", p.DrillRunId.ToString("D"), p.RestoreRunId.ToString("D"), p.PlanHash,
        p.TargetAgentId.ToString("D"), p.AgentInstanceId, p.ServiceId, p.ExpectedDataDirectoryHash,
        p.ResetDataDirectory, p.UnmountSnapshotStorage));
    private static bool HashValue(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
