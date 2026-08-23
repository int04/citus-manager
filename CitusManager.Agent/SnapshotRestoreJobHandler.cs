using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CitusManager.Agent;

public sealed record SnapshotAgentTablespaceBindingV1(uint Oid, string LocationHash);
public sealed record SnapshotAgentStorageBindingV1(string DeviceName, string CloneVolumeId,
    IReadOnlyList<string> Roles, IReadOnlyList<SnapshotAgentTablespaceBindingV1> Tablespaces);
public sealed record SnapshotAgentRestorePayloadV1(int SchemaVersion, Guid RestoreRunId, string PlanHash,
    Guid TargetAgentId, string AgentInstanceId, string ProviderInstanceId, string ExpectedTargetIdentityHash,
    string ExpectedPgDataLocationHash, string ExpectedWalLocationHash,
    IReadOnlyList<SnapshotAgentStorageBindingV1> Bindings);
public sealed record SnapshotHostStorageEvidenceV1(bool Valid, string TargetIdentityHash,
    string PgDataLocationHash, string WalLocationHash, IReadOnlyList<SnapshotAgentTablespaceBindingV1> Tablespaces);
public sealed record SnapshotAgentRestoreResultV1(int SchemaVersion, Guid RestoreRunId, string PlanHash,
    Guid TargetAgentId, string AgentInstanceId, string ProviderInstanceId, bool Valid,
    string TargetIdentityHash, string PgDataLocationHash, string WalLocationHash,
    IReadOnlyList<SnapshotAgentTablespaceBindingV1> Tablespaces, string EvidenceCode);

public interface ISnapshotRestoreHostExecutor
{
    Task<SnapshotHostStorageEvidenceV1> ValidateStartAsync(AgentPhysicalRestoreTarget target,
        SnapshotAgentRestorePayloadV1 payload, CancellationToken cancellationToken);
    Task<SnapshotHostStorageEvidenceV1> ObserveAsync(AgentPhysicalRestoreTarget target,
        SnapshotAgentRestorePayloadV1 payload, CancellationToken cancellationToken);
}

public sealed class SnapshotRestoreHostExecutor(SafeAgentProcessRunner runner) : ISnapshotRestoreHostExecutor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public Task<SnapshotHostStorageEvidenceV1> ValidateStartAsync(AgentPhysicalRestoreTarget target,
        SnapshotAgentRestorePayloadV1 payload, CancellationToken ct) => ExecuteAsync(
            AgentProcessOperation.SnapshotValidateAndStartIsolated, target, payload, ct);
    public Task<SnapshotHostStorageEvidenceV1> ObserveAsync(AgentPhysicalRestoreTarget target,
        SnapshotAgentRestorePayloadV1 payload, CancellationToken ct) => ExecuteAsync(
            AgentProcessOperation.SnapshotObserveStorage, target, payload, ct);
    private async Task<SnapshotHostStorageEvidenceV1> ExecuteAsync(AgentProcessOperation operation,
        AgentPhysicalRestoreTarget target, SnapshotAgentRestorePayloadV1 payload, CancellationToken ct)
    {
        var bindings = payload.Bindings.OrderBy(x => x.DeviceName, StringComparer.Ordinal)
            .Select(x => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(x, Json))).ToArray();
        var execution = await runner.RunCapturedAsync(new AgentProcessRequest(operation, target.InstanceId,
            ServiceId: target.ServiceId, DataDirectory: target.DataDirectory, TablespaceMappingIds: bindings), ct);
        if (execution.Diagnostic.ExitCode != 0 || execution.Diagnostic.TimedOut || execution.Diagnostic.OutputLimitExceeded)
            throw new AgentProcessException("Allowlisted snapshot storage validation failed.");
        try
        {
            return JsonSerializer.Deserialize<SnapshotHostStorageEvidenceV1>(execution.StandardOutput, Json)
            ?? throw new JsonException();
        }
        catch (JsonException) { throw new AgentProcessException("Allowlisted snapshot storage evidence is invalid."); }
    }
}

public sealed class SnapshotRestoreJobHandler(Guid agentId, AgentProcessSafetyOptions options,
    AgentDurableIdempotencyStore receipts, ISnapshotRestoreHostExecutor executor)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public async Task<SnapshotAgentRestoreResultV1> HandleAsync(Guid authenticatedAgentId, string acquiredInstanceId,
        AgentJobEnvelopeV1 job, CancellationToken ct)
    {
        if (authenticatedAgentId != agentId || job.Operation != "SnapshotValidateAndStartIsolated" || job.SchemaVersion != 1)
            throw new AgentJobValidationException("Snapshot restore Agent job binding is invalid.");
        SnapshotAgentRestorePayloadV1 payload;
        try { payload = job.Payload.Deserialize<SnapshotAgentRestorePayloadV1>(Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new AgentJobValidationException("Snapshot restore Agent payload is invalid."); }
        if (payload.TargetAgentId != agentId || payload.AgentInstanceId != acquiredInstanceId ||
            !HashValue(payload.PlanHash) ||
            !HashValue(payload.ExpectedTargetIdentityHash) || !HashValue(payload.ExpectedPgDataLocationHash) ||
            !HashValue(payload.ExpectedWalLocationHash) || payload.Bindings.Count is < 1 or > 64 ||
            payload.Bindings.Select(x => x.CloneVolumeId).Distinct(StringComparer.Ordinal).Count() != payload.Bindings.Count)
            throw new AgentJobValidationException("Snapshot restore Agent payload identity is invalid.");
        var target = options.PhysicalRestoreTargets.SingleOrDefault(x => x.InstanceId == acquiredInstanceId)
            ?? throw new AgentJobValidationException("Snapshot restore Agent target is not allowlisted.");
        if (!options.AllowSnapshotRestore || !Fixed(target.DataDirectoryHash, payload.ExpectedTargetIdentityHash))
            throw new AgentJobValidationException("Snapshot restore Agent capability or target identity is disabled.");
        var fingerprint = Hash(job.Payload.GetRawText());
        return await receipts.ExecuteWithDurableProgressAsync(job.IdempotencyKey, fingerprint, job.Nonce,
            async (progress, token) =>
            {
                SnapshotHostStorageEvidenceV1 evidence;
                if (progress.Stage is null)
                {
                    await progress.PersistAsync("mutation-fenced", CancellationToken.None);
                    evidence = await executor.ValidateStartAsync(target, payload, token);
                }
                else if (progress.Stage == "mutation-fenced")
                    evidence = await executor.ObserveAsync(target, payload, token);
                else throw new AgentDurableProgressConflictException("Snapshot restore Agent progress is invalid.");
                ValidateEvidence(payload, evidence);
                return new SnapshotAgentRestoreResultV1(1, payload.RestoreRunId, payload.PlanHash,
                    payload.TargetAgentId, payload.AgentInstanceId, payload.ProviderInstanceId, true,
                    evidence.TargetIdentityHash, evidence.PgDataLocationHash, evidence.WalLocationHash,
                    evidence.Tablespaces, "SNAPSHOT_STORAGE_VALIDATED_AND_STARTED");
            }, ct);
    }

    private static void ValidateEvidence(SnapshotAgentRestorePayloadV1 payload, SnapshotHostStorageEvidenceV1 evidence)
    {
        var expected = payload.Bindings.SelectMany(x => x.Tablespaces).OrderBy(x => x.Oid).ToArray();
        if (!evidence.Valid || !Fixed(evidence.TargetIdentityHash, payload.ExpectedTargetIdentityHash) ||
            !Fixed(evidence.PgDataLocationHash, payload.ExpectedPgDataLocationHash) ||
            !Fixed(evidence.WalLocationHash, payload.ExpectedWalLocationHash) ||
            !expected.SequenceEqual(evidence.Tablespaces.OrderBy(x => x.Oid)))
            throw new AgentJobValidationException("Snapshot restore host storage evidence differs from the immutable job.");
    }
    private static bool HashValue(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
