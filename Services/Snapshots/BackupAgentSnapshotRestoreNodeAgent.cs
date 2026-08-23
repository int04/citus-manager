using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services.Snapshots;

public sealed class SnapshotRestoreAgentOptions
{
    public const string SectionName = "Backup:Snapshots:RestoreAgent";
    public bool Enabled { get; set; }
    public int JobTimeoutMinutes { get; set; } = 15;
}

public sealed class BackupAgentSnapshotRestoreNodeAgent(
    IServiceScopeFactory scopes, IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter completion, IOptions<SnapshotRestoreAgentOptions> configured)
    : ISnapshotRestoreNodeAgent
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SnapshotRestoreAgentOptions options = configured.Value;

    public async Task<SnapshotStorageValidationResult> ValidateAndStartIsolatedAsync(Guid restoreRunId,
        string planHash, SnapshotRestoreTarget target, IReadOnlyList<SnapshotStorageBinding> bindings, CancellationToken ct)
    {
        if (!options.Enabled) throw new InvalidOperationException("Snapshot restore Agent execution is disabled.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var agent = await db.BackupAgentRegistrations.AsNoTracking().Include(x => x.Instances)
            .SingleOrDefaultAsync(x => x.Id == target.TargetAgentId && !x.IsRevoked, ct)
            ?? throw new InvalidOperationException("The exact snapshot restore Agent is unavailable.");
        var instance = agent.Instances.SingleOrDefault(x => x.InstanceId == target.TargetAgentInstanceId)
            ?? throw new InvalidOperationException("The exact snapshot restore Agent instance is unavailable.");
        if (!BackupAgentProtocolRules.CanExecute(agent.CapabilitiesJson, BackupAgentOperation.SnapshotValidateAndStartIsolated) ||
            !BackupAgentProtocolRules.CanExecute(instance.CapabilitiesJson, BackupAgentOperation.SnapshotValidateAndStartIsolated) ||
            !Fixed(instance.DataDirectoryHash, target.ExpectedTargetIdentityHash))
            throw new InvalidOperationException("Snapshot restore Agent capability or target identity binding differs.");
        var payload = new SnapshotAgentRestorePayloadV1(1, restoreRunId, planHash, target.TargetAgentId,
            target.TargetAgentInstanceId, target.TargetInstanceId, target.ExpectedTargetIdentityHash,
            target.ExpectedPgDataLocationHash, target.ExpectedWalLocationHash,
            bindings.OrderBy(x => x.TargetDeviceName, StringComparer.Ordinal).Select(x => new SnapshotAgentStorageBindingV1(
                x.TargetDeviceName, x.CloneVolumeId, x.Roles.Select(r => r.ToString()).Order(StringComparer.Ordinal).ToArray(),
                x.Tablespaces.OrderBy(t => t.Oid).ToArray())).ToArray());
        var key = $"snapshot-restore:{restoreRunId:N}:{target.CitusGroupId}:validate-start";
        var existing = await db.BackupAgentJobs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AgentId == agent.Id && x.IdempotencyKey == key, ct);
        BackupAgentJob job;
        if (existing is not null)
        {
            if (existing.AgentInstanceId != instance.Id || existing.Operation != BackupAgentOperation.SnapshotValidateAndStartIsolated ||
                !Fixed(Hash(existing.PayloadJson), Hash(JsonSerializer.Serialize(payload, Json))))
                throw new InvalidOperationException("Durable snapshot Agent job conflicts with the immutable plan.");
            job = BackupAgentJobCompletionWaiter.IsTerminal(existing.Status) ? existing :
                await completion.WaitAsync(existing.Id, token => ReadJobAsync(existing.Id, token), Timeout, ct);
        }
        else
        {
            var id = await protocol.QueueAsync(new QueueBackupAgentJobRequest(agent.Id, instance.Id,
                BackupAgentOperation.SnapshotValidateAndStartIsolated, 1, JsonSerializer.SerializeToElement(payload, Json),
                key, Math.Clamp(options.JobTimeoutMinutes, 1, 30)), ct);
            job = await completion.WaitAsync(id, token => ReadJobAsync(id, token), Timeout, ct);
        }
        if (job.Status != NodeOperationStatus.Succeeded || string.IsNullOrWhiteSpace(job.ResultJson))
            throw new InvalidOperationException("Snapshot restore Agent validation did not succeed.");
        SnapshotAgentRestoreResultV1 result;
        try { result = JsonSerializer.Deserialize<SnapshotAgentRestoreResultV1>(job.ResultJson, Json)!; }
        catch (JsonException) { throw new InvalidOperationException("Snapshot restore Agent evidence is invalid."); }
        if (result is null || result.SchemaVersion != 1 || result.RestoreRunId != restoreRunId ||
            result.TargetAgentId != target.TargetAgentId || result.AgentInstanceId != target.TargetAgentInstanceId ||
            result.ProviderInstanceId != target.TargetInstanceId || !Fixed(result.PlanHash, planHash) || !result.Valid ||
            result.EvidenceCode != "SNAPSHOT_STORAGE_VALIDATED_AND_STARTED")
            throw new InvalidOperationException("Snapshot restore Agent evidence binding differs from the immutable plan.");
        return new(true, result.TargetIdentityHash, result.PgDataLocationHash, result.WalLocationHash,
            result.Tablespaces, null);
    }

    private TimeSpan Timeout => TimeSpan.FromMinutes(Math.Clamp(options.JobTimeoutMinutes, 1, 30));
    private async Task<BackupAgentJob> ReadJobAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<ControlDbContext>()
        .BackupAgentJobs.AsNoTracking().SingleAsync(x => x.Id == id, ct);
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Fixed(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
