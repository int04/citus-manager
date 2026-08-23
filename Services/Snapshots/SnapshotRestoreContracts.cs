using System.Security.Cryptography;
using System.Text;
using CitusManager.Services.Manifests;

namespace CitusManager.Services.Snapshots;

public enum SnapshotRestorePhase
{
    Planned, Cloning, Attaching, ValidatingStorage, AllNodesReady,
    ReconcilingAddresses, ValidatingCluster, Succeeded, Failed, Cancelled, RecoveryRequired
}

public enum SnapshotRestoreVolumePhase { Planned, CloneFenced, Cloned, AttachFenced, Attached, Validated }

public sealed record SnapshotRestoreTarget(
    int CitusGroupId, long SourceNodeId, string TargetInstanceId, string AvailabilityZone,
    Guid TargetAgentId, string TargetAgentInstanceId, string ExpectedTargetIdentityHash,
    IReadOnlyList<SnapshotRestoreVolumeTarget> Volumes,
    string ExpectedPgDataLocationHash, string ExpectedWalLocationHash,
    string SourceHost, int SourcePort, string TargetEndpointHost, int TargetEndpointPort,
    string ExpectedSystemIdentifier, int ExpectedPostgresMajor, string ExpectedCitusVersion);

public sealed record SnapshotRestoreVolumeTarget(
    string SourceVolumeId, string SnapshotId, string TargetDeviceName,
    IReadOnlyList<SnapshotVolumeRole> Roles,
    IReadOnlyList<SnapshotTablespaceBinding> Tablespaces);

public sealed record SnapshotRestorePlan(
    int SchemaVersion, Guid RequestId, Guid RestoreRunId, Guid BackupRunId,
    Guid SourceClusterId, Guid TargetClusterId, Guid ProviderProfileId,
    string Provider, string ProviderAccountId, string ProviderRegion,
    string ManifestSha256, string TopologyFingerprint, bool NetworkIsolated,
    IReadOnlyList<SnapshotRestoreTarget> Targets);

public sealed record SnapshotCloneRequest(
    Guid ProviderProfileId, Guid RestoreRunId, Guid SourceClusterId, Guid TargetClusterId,
    string ProviderAccountId, string ProviderRegion, int CitusGroupId, long SourceNodeId,
    string TargetInstanceId, string AvailabilityZone, string SourceVolumeId, string SnapshotId,
    string TargetDeviceName, IReadOnlyList<SnapshotVolumeRole> Roles,
    IReadOnlyList<SnapshotTablespaceBinding> Tablespaces, string ClientToken, string InputHash);

public sealed record SnapshotCloneVolume(
    string VolumeId, string SnapshotId, string AvailabilityZone, string State,
    IReadOnlyDictionary<string, string> Tags);

public sealed record SnapshotAttachment(string VolumeId, string InstanceId, string DeviceName, string State);

public interface ISnapshotRestoreProvider
{
    string Provider { get; }
    int MaxParallelRequests { get; }
    Task<SnapshotCloneVolume?> FindCloneAsync(SnapshotCloneRequest request, CancellationToken cancellationToken);
    Task<SnapshotCloneVolume> CreateCloneAsync(SnapshotCloneRequest request, CancellationToken cancellationToken);
    Task<SnapshotCloneVolume> GetCloneAsync(SnapshotCloneRequest request, string volumeId, CancellationToken cancellationToken);
    Task<SnapshotAttachment?> GetAttachmentAsync(string volumeId, CancellationToken cancellationToken);
    Task<SnapshotAttachment> AttachAsync(SnapshotCloneRequest request, string volumeId, CancellationToken cancellationToken);
    Task<bool> CleanupCloneAsync(SnapshotCloneRequest request, string? volumeId, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new InvalidOperationException("Snapshot clone cleanup is not installed."));
}

public interface ISnapshotRestoreProviderFactory
{
    ISnapshotRestoreProvider GetRequired(string provider);
}

public sealed class SnapshotRestoreProviderFactory(IEnumerable<ISnapshotRestoreProvider> providers)
    : ISnapshotRestoreProviderFactory
{
    private readonly IReadOnlyDictionary<string, ISnapshotRestoreProvider> values = providers.ToDictionary(
        x => x.Provider, StringComparer.OrdinalIgnoreCase);
    public ISnapshotRestoreProvider GetRequired(string provider) =>
        values.TryGetValue(provider?.Trim() ?? string.Empty, out var value) ? value :
            throw new InvalidOperationException("The requested snapshot restore provider is not configured.");
}

public sealed record SnapshotRestoreVolumeState(
    int CitusGroupId, string SnapshotId, string SourceVolumeId, string TargetDeviceName,
    SnapshotRestoreVolumePhase Phase, string? CloneVolumeId, string? SafeError);

public sealed record SnapshotRestoreState(
    SnapshotRestorePlan Plan, string PlanHash, SnapshotRestorePhase Phase,
    IReadOnlyList<SnapshotRestoreVolumeState> Volumes, bool MutationStarted,
    bool TrafficReleased, string? SafeError);

public interface ISnapshotRestoreStateStore
{
    Task<SnapshotRestoreState> ReadAsync(Guid restoreRunId, CancellationToken cancellationToken);
    Task FenceAsync(Guid restoreRunId, string planHash, int groupId, string snapshotId,
        SnapshotRestoreVolumePhase expected, SnapshotRestoreVolumePhase next, CancellationToken cancellationToken);
    Task RecordCloneAsync(Guid restoreRunId, string planHash, int groupId, string snapshotId,
        string cloneVolumeId, CancellationToken cancellationToken);
    Task AdvanceVolumeAsync(Guid restoreRunId, string planHash, int groupId, string snapshotId,
        SnapshotRestoreVolumePhase expected, SnapshotRestoreVolumePhase next, CancellationToken cancellationToken);
    Task AdvanceRunAsync(Guid restoreRunId, string planHash, SnapshotRestorePhase next,
        string? safeError, CancellationToken cancellationToken);
}

public sealed record SnapshotStorageBinding(
    string TargetDeviceName, string CloneVolumeId, IReadOnlyList<SnapshotVolumeRole> Roles,
    IReadOnlyList<SnapshotTablespaceBinding> Tablespaces);

public sealed record SnapshotStorageValidationResult(
    bool Valid, string TargetIdentityHash, string PgDataLocationHash, string WalLocationHash,
    IReadOnlyList<SnapshotTablespaceBinding> Tablespaces, string? SafeError);

public sealed record SnapshotAgentStorageBindingV1(string DeviceName, string CloneVolumeId,
    IReadOnlyList<string> Roles, IReadOnlyList<SnapshotTablespaceBinding> Tablespaces);
public sealed record SnapshotAgentRestorePayloadV1(int SchemaVersion, Guid RestoreRunId, string PlanHash,
    Guid TargetAgentId, string AgentInstanceId, string ProviderInstanceId, string ExpectedTargetIdentityHash,
    string ExpectedPgDataLocationHash, string ExpectedWalLocationHash,
    IReadOnlyList<SnapshotAgentStorageBindingV1> Bindings);
public sealed record SnapshotAgentRestoreResultV1(int SchemaVersion, Guid RestoreRunId, string PlanHash,
    Guid TargetAgentId, string AgentInstanceId, string ProviderInstanceId, bool Valid,
    string TargetIdentityHash, string PgDataLocationHash, string WalLocationHash,
    IReadOnlyList<SnapshotTablespaceBinding> Tablespaces, string EvidenceCode);

/// <summary>Typed host boundary. Implementations map these records to versioned agent jobs; no command text exists.</summary>
public interface ISnapshotRestoreNodeAgent
{
    Task<SnapshotStorageValidationResult> ValidateAndStartIsolatedAsync(
        Guid restoreRunId, string planHash, SnapshotRestoreTarget target,
        IReadOnlyList<SnapshotStorageBinding> bindings, CancellationToken cancellationToken);
}

public interface ISnapshotRestorePostAttachWorkflow
{
    Task ReconcileAddressesAsync(Guid restoreRunId, CancellationToken cancellationToken);
    Task ValidateClusterAsync(Guid restoreRunId, CancellationToken cancellationToken);
}

public static class SnapshotRestoreRules
{
    public static SnapshotRestorePlan CreatePlan(ManifestV2 manifest, string manifestSha256,
        Guid requestId, Guid restoreRunId, Guid targetClusterId, Guid profileId,
        IReadOnlyList<SnapshotRestoreTarget> targets, bool networkIsolated)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Engine != "CoordinatedSnapshot" || manifest.OperationKind != "CoordinatedSnapshot" ||
            manifest.RecoverySet is not { Complete: true } recovery ||
            recovery.CoveredGroupCount != recovery.MandatoryGroupCount ||
            recovery.SnapshotNodes is null || recovery.SnapshotNodes.Count != recovery.MandatoryGroupCount ||
            !manifest.Validation.PreflightPassed || !manifest.Validation.ArtifactValidationPassed)
            throw new InvalidOperationException("The signed snapshot manifest is incomplete or not restore eligible.");
        if (manifest.BackupId == Guid.Empty || targetClusterId == Guid.Empty || targetClusterId == manifest.Cluster.ClusterId ||
            requestId == Guid.Empty || restoreRunId == Guid.Empty || profileId == Guid.Empty || !networkIsolated)
            throw new InvalidOperationException("A fresh isolated target and complete restore identities are required.");
        if (!IsHash(manifestSha256) || !IsHash(manifest.Cluster.TopologyFingerprint) || targets.Count is < 1 or > RecoveryScaleGuards.MaximumMandatoryGroups)
            throw new InvalidOperationException("Snapshot restore plan identity is invalid.");

        var nodes = recovery.SnapshotNodes.OrderBy(x => x.CitusGroupId).ToArray();
        if (nodes.Select(x => x.CitusGroupId).Distinct().Count() != nodes.Length ||
            nodes.Select(x => x.Provider).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
            nodes.Select(x => x.ProviderAccountId).Distinct(StringComparer.Ordinal).Count() != 1 ||
            nodes.Select(x => x.ProviderRegion).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new InvalidOperationException("Snapshot provider or group coverage is not exact.");
        var ordered = targets.OrderBy(x => x.CitusGroupId).ToArray();
        if (!ordered.Select(x => x.CitusGroupId).SequenceEqual(nodes.Select(x => x.CitusGroupId)) ||
            ordered.Select(x => x.TargetInstanceId).Distinct(StringComparer.Ordinal).Count() != ordered.Length ||
            ordered.Any(target => nodes.Any(source => source.ProviderInstanceId == target.TargetInstanceId)))
            throw new InvalidOperationException("Every signed group must map to one unique target instance.");

        foreach (var pair in nodes.Zip(ordered)) ValidateTarget(pair.First, pair.Second);
        ValidateTopologyBindings(manifest, ordered);
        if (ordered.Any(x => !string.Equals(x.ExpectedCitusVersion, manifest.Cluster.CitusVersion,
                StringComparison.Ordinal)))
            throw new InvalidOperationException("Target Citus version expectation differs from the signed manifest.");
        return new(1, requestId, restoreRunId, manifest.BackupId, manifest.Cluster.ClusterId, targetClusterId,
            profileId, nodes[0].Provider, nodes[0].ProviderAccountId, nodes[0].ProviderRegion,
            manifestSha256.ToLowerInvariant(), manifest.Cluster.TopologyFingerprint.ToLowerInvariant(), true, ordered);
    }

    public static string PlanHash(SnapshotRestorePlan plan) => Convert.ToHexStringLower(SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(plan,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))));

    public static SnapshotCloneRequest CloneRequest(SnapshotRestorePlan plan, SnapshotRestoreTarget target,
        SnapshotRestoreVolumeTarget volume)
    {
        var canonical = string.Join('|', plan.ProviderProfileId.ToString("D"), plan.RestoreRunId.ToString("D"),
            plan.SourceClusterId.ToString("D"), plan.TargetClusterId.ToString("D"), target.CitusGroupId,
            target.SourceNodeId, target.TargetInstanceId, target.AvailabilityZone, volume.SourceVolumeId,
            volume.SnapshotId, volume.TargetDeviceName, string.Join(',', volume.Roles.Order()),
            string.Join(',', volume.Tablespaces.OrderBy(x => x.Oid).Select(x => $"{x.Oid}:{x.LocationHash.ToLowerInvariant()}")));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return new(plan.ProviderProfileId, plan.RestoreRunId, plan.SourceClusterId, plan.TargetClusterId,
            plan.ProviderAccountId, plan.ProviderRegion, target.CitusGroupId, target.SourceNodeId,
            target.TargetInstanceId, target.AvailabilityZone, volume.SourceVolumeId, volume.SnapshotId,
            volume.TargetDeviceName, volume.Roles, volume.Tablespaces, $"cmr-{hash[..48]}", hash);
    }

    public static void ValidateStorageResult(SnapshotRestoreTarget target,
        IReadOnlyList<SnapshotStorageBinding> bindings, SnapshotStorageValidationResult result)
    {
        if (!result.Valid || !FixedHash(result.TargetIdentityHash, target.ExpectedTargetIdentityHash))
            throw new InvalidOperationException("Target storage identity validation failed.");
        if (bindings.Count != target.Volumes.Count || bindings.Select(x => x.CloneVolumeId).Distinct().Count() != bindings.Count)
            throw new InvalidOperationException("Target volume coverage is incomplete.");
        var expectedTablespaces = target.Volumes.SelectMany(x => x.Tablespaces).OrderBy(x => x.Oid).ToArray();
        var observedTablespaces = result.Tablespaces.OrderBy(x => x.Oid).ToArray();
        if (!expectedTablespaces.SequenceEqual(observedTablespaces) ||
            !FixedHash(result.PgDataLocationHash, target.ExpectedPgDataLocationHash) ||
            !FixedHash(result.WalLocationHash, target.ExpectedWalLocationHash))
            throw new InvalidOperationException("PGDATA, WAL, or tablespace mapping does not match the immutable plan.");
    }

    private static void ValidateTarget(ManifestSnapshotNode source, SnapshotRestoreTarget target)
    {
        if (target.SourceNodeId != source.SourceNodeId || string.IsNullOrWhiteSpace(target.TargetInstanceId) ||
            target.TargetAgentId == Guid.Empty || string.IsNullOrWhiteSpace(target.TargetAgentInstanceId) ||
            string.IsNullOrWhiteSpace(target.AvailabilityZone) ||
            !IsHash(target.ExpectedTargetIdentityHash) || !IsHash(target.ExpectedPgDataLocationHash) ||
            !IsHash(target.ExpectedWalLocationHash) || target.Volumes.Count != source.Volumes.Count ||
            target.Volumes.Select(x => x.SnapshotId).Distinct(StringComparer.Ordinal).Count() != target.Volumes.Count ||
            target.Volumes.Select(x => x.SourceVolumeId).Distinct(StringComparer.Ordinal).Count() != target.Volumes.Count ||
            target.Volumes.Select(x => x.TargetDeviceName).Distinct(StringComparer.Ordinal).Count() != target.Volumes.Count ||
            string.IsNullOrWhiteSpace(target.SourceHost) || target.SourcePort is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(target.TargetEndpointHost) || target.TargetEndpointPort is < 1 or > 65535 ||
            target.ExpectedSystemIdentifier != source.SystemIdentifier || target.ExpectedPostgresMajor != source.PostgresMajor ||
            target.ExpectedPostgresMajor is < 14 or > 18 || string.IsNullOrWhiteSpace(target.ExpectedCitusVersion))
            throw new InvalidOperationException("Snapshot target identity or volume coverage is invalid.");
        var signed = source.Volumes.OrderBy(x => x.SnapshotId, StringComparer.Ordinal).ToArray();
        var mapped = target.Volumes.OrderBy(x => x.SnapshotId, StringComparer.Ordinal).ToArray();
        for (var index = 0; index < signed.Length; index++)
        {
            var expectedRoles = signed[index].Roles.Select(ParseRole).Order().ToArray();
            var expectedTablespaces = signed[index].Tablespaces.Select(x => new SnapshotTablespaceBinding(x.Oid, x.LocationHash.ToLowerInvariant())).OrderBy(x => x.Oid).ToArray();
            if (signed[index].SnapshotId != mapped[index].SnapshotId || signed[index].VolumeId != mapped[index].SourceVolumeId ||
                signed[index].DeviceName != mapped[index].TargetDeviceName || !expectedRoles.SequenceEqual(mapped[index].Roles.Order()) ||
                !expectedTablespaces.SequenceEqual(mapped[index].Tablespaces.OrderBy(x => x.Oid)))
                throw new InvalidOperationException("Snapshot-to-volume role, device, or tablespace mapping differs from the signed manifest.");
        }
        var roles = mapped.SelectMany(x => x.Roles).ToArray();
        if (!roles.Contains(SnapshotVolumeRole.PgData) || !roles.Contains(SnapshotVolumeRole.Wal))
            throw new InvalidOperationException("Signed PGDATA and WAL coverage is mandatory.");
    }

    private static SnapshotVolumeRole ParseRole(string value) => Enum.TryParse<SnapshotVolumeRole>(value, false, out var role)
        ? role : throw new InvalidOperationException("Signed snapshot role is unknown.");
    private static bool IsHash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool FixedHash(string left, string right) => IsHash(left) && IsHash(right) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left.ToUpperInvariant()), Encoding.ASCII.GetBytes(right.ToUpperInvariant()));

    private static void ValidateTopologyBindings(ManifestV2 manifest, IReadOnlyList<SnapshotRestoreTarget> targets)
    {
        foreach (var target in targets)
        {
            var matches = manifest.Cluster.TopologySnapshot.Nodes.Where(node =>
                node.ValueKind == System.Text.Json.JsonValueKind.Object &&
                node.TryGetProperty("groupId", out var group) && group.TryGetInt32(out var groupId) &&
                groupId == target.CitusGroupId && node.TryGetProperty("nodeId", out var id) &&
                id.TryGetInt64(out var nodeId) && nodeId == target.SourceNodeId).ToArray();
            if (matches.Length != 1 || !matches[0].TryGetProperty("host", out var host) ||
                !matches[0].TryGetProperty("port", out var port) || host.GetString() != target.SourceHost ||
                !port.TryGetInt32(out var sourcePort) || sourcePort != target.SourcePort)
                throw new InvalidOperationException("Source address binding differs from the signed topology.");
        }
    }
}
