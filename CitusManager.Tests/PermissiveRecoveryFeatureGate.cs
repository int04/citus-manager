using CitusManager.Domain;
using CitusManager.Services;

namespace CitusManager.Tests;

internal sealed class PermissiveRecoveryFeatureGate : IRecoveryFeatureGate
{
    public Task<RecoveryFeatureState> GetAsync(string feature, Guid? clusterId, CancellationToken ct) =>
        Task.FromResult(new RecoveryFeatureState(feature, clusterId, true, true, true, null,
            new string('a', 64), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true));
    public async Task<IReadOnlyList<RecoveryFeatureState>> ListAsync(Guid? clusterId, CancellationToken ct) =>
        new[] { await GetAsync(RecoveryFeatures.LogicalPortable, clusterId, ct),
            await GetAsync(RecoveryFeatures.PhysicalPitr, clusterId, ct),
            await GetAsync(RecoveryFeatures.CoordinatedSnapshot, clusterId, ct),
            await GetAsync(RecoveryFeatures.Agents, null, ct) };
    public Task<RecoveryFeatureState> PreflightAsync(string feature, Guid? clusterId, Guid actorId, CancellationToken ct) => GetAsync(feature, clusterId, ct);
    public Task<RecoveryFeatureState> ActivateAsync(string feature, Guid? clusterId, string proofHash, int proofVersion, Guid actorId, CancellationToken ct) => GetAsync(feature, clusterId, ct);
    public Task<RecoveryFeatureState> DeactivateAsync(string feature, Guid? clusterId, Guid actorId, CancellationToken ct) => GetAsync(feature, clusterId, ct);
    public Task EnsureNewWorkAllowedAsync(BackupEngine engine, Guid clusterId, CancellationToken ct) => Task.CompletedTask;
    public Task EnsureAgentsNewWorkAllowedAsync(CancellationToken ct) => Task.CompletedTask;
    public void EnsureDeploymentEnabled(string feature) { }
}
