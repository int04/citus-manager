using System.Security.Cryptography;
using System.Text;

namespace CitusManager.Services.Snapshots;

public enum SnapshotVolumeRole { PgData, Wal, Tablespace, Root }
public enum SnapshotSetStatus { Pending, Completed, Error }

public sealed record SnapshotTablespaceBinding(uint Oid, string LocationHash);

public sealed record SnapshotProviderCapabilities(
    string Provider,
    bool AtomicPerNodeMultiVolumeGroup,
    bool SupportsTags,
    bool SupportsDelete,
    bool RequiresCreateAcknowledgement,
    bool NativeCreateIdempotency,
    bool RequiresDurableCreateAttemptFence,
    int MaxParallelRequests,
    int MaxNodesPerOperation,
    int MaxVolumesPerNode);

public sealed record SnapshotRequiredVolume(
    string VolumeId,
    IReadOnlyList<SnapshotVolumeRole> Roles)
{
    public IReadOnlyList<SnapshotTablespaceBinding> Tablespaces { get; init; } = [];
}

public sealed record SnapshotNodeTarget(
    Guid ClusterId,
    int CitusGroupId,
    long NodeId,
    bool IsActivePrimary,
    string ProviderInstanceId,
    IReadOnlyList<SnapshotRequiredVolume> RequiredVolumes);

public sealed record SnapshotConfiguredNodeTarget(
    Guid ProfileId,
    Guid ClusterId,
    int CitusGroupId,
    long CitusNodeId,
    string ProviderInstanceId,
    IReadOnlyList<SnapshotRequiredVolume> RequiredVolumes);

/// <summary>
/// Read-only typed target inventory. Implementations must return only exact, allow-listed profiles;
/// the orchestrator never derives cloud volume identities from PostgreSQL paths or request input.
/// </summary>
public interface ISnapshotTargetProfileSource
{
    string Provider { get; }
    IReadOnlyList<SnapshotConfiguredNodeTarget> GetTargets(Guid profileId, Guid clusterId);
}

public interface ISnapshotTargetProfileSourceFactory
{
    ISnapshotTargetProfileSource GetRequired(string provider);
}

public sealed class SnapshotTargetProfileSourceFactory(IEnumerable<ISnapshotTargetProfileSource> sources)
    : ISnapshotTargetProfileSourceFactory
{
    private readonly IReadOnlyDictionary<string, ISnapshotTargetProfileSource> _sources = sources.ToDictionary(
        x => x.Provider, StringComparer.OrdinalIgnoreCase);

    public ISnapshotTargetProfileSource GetRequired(string provider) =>
        _sources.TryGetValue(provider?.Trim() ?? string.Empty, out var source)
            ? source
            : throw new InvalidOperationException("The requested snapshot target profile source is not configured.");
}

public sealed record SnapshotPrepareRequest(
    Guid ProfileId,
    Guid RunId,
    Guid RequestId,
    string ConsistencyGroupId,
    SnapshotNodeTarget Node);

public sealed record SnapshotPreparedVolume(
    string VolumeId,
    string DeviceName,
    bool IsRoot,
    IReadOnlyList<SnapshotVolumeRole> Roles)
{
    public IReadOnlyList<SnapshotTablespaceBinding> Tablespaces { get; init; } = [];
}

public sealed record SnapshotPrepareResult(
    string Provider,
    string Region,
    string OwnerAccountId,
    string RequestToken,
    string InputHash,
    SnapshotPrepareRequest Request,
    IReadOnlyList<SnapshotPreparedVolume> RequiredVolumes,
    IReadOnlyList<string> ExcludedDataVolumeIds,
    bool ExcludeBootVolume);

public sealed record SnapshotVolumeAcknowledgement(
    string VolumeId,
    string SnapshotId,
    SnapshotSetStatus Status);

public sealed record SnapshotCreateAcknowledgement(
    string Provider,
    string ProviderRequestId,
    string RequestToken,
    string InputHash,
    Guid ProfileId,
    Guid ClusterId,
    Guid RunId,
    Guid RequestId,
    int CitusGroupId,
    long NodeId,
    string ConsistencyGroupId,
    string ProviderInstanceId,
    string Region,
    string OwnerAccountId,
    DateTimeOffset AcknowledgedAt,
    IReadOnlyList<SnapshotVolumeAcknowledgement> Snapshots);

public sealed record SnapshotStatusResult(
    SnapshotSetStatus Status,
    DateTimeOffset CheckedAt,
    IReadOnlyList<SnapshotVolumeAcknowledgement> Snapshots,
    string? SafeError,
    IReadOnlyList<string>? AlreadyAbsentSnapshotIds = null);

public sealed record SnapshotCreateObservation(
    string RequestToken,
    bool IsCompleteSet,
    DateTimeOffset CheckedAt,
    IReadOnlyList<SnapshotVolumeAcknowledgement> Snapshots,
    string? SafeError);

public sealed record SnapshotDeleteResult(
    DateTimeOffset CheckedAt,
    IReadOnlyList<string> DeletedSnapshotIds,
    IReadOnlyList<string> AlreadyAbsentSnapshotIds,
    IReadOnlyList<string> UncertainSnapshotIds);

public interface ISnapshotProvider
{
    SnapshotProviderCapabilities Capabilities { get; }
    Task<SnapshotPrepareResult> PrepareAsync(SnapshotPrepareRequest request, CancellationToken cancellationToken);
    Task<SnapshotCreateAcknowledgement?> LookupCreateAsync(SnapshotPrepareResult prepared,
        CancellationToken cancellationToken);
    Task<SnapshotCreateObservation> InspectCreateAsync(SnapshotPrepareResult prepared,
        CancellationToken cancellationToken);
    Task<SnapshotCreateAcknowledgement> CreateAsync(SnapshotPrepareResult prepared, CancellationToken cancellationToken);
    Task<SnapshotStatusResult> GetStatusAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken cancellationToken);
    Task<SnapshotDeleteResult> DeleteAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken cancellationToken);
    Task<SnapshotDeleteResult> DeleteIncompleteCreateAsync(SnapshotPrepareResult prepared,
        CancellationToken cancellationToken);
}

public interface ISnapshotProviderFactory
{
    ISnapshotProvider GetRequired(string provider);
}

public sealed class SnapshotProviderFactory(IEnumerable<ISnapshotProvider> providers) : ISnapshotProviderFactory
{
    private readonly IReadOnlyDictionary<string, ISnapshotProvider> _providers = providers.ToDictionary(
        x => x.Capabilities.Provider, StringComparer.OrdinalIgnoreCase);

    public ISnapshotProvider GetRequired(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) throw new ArgumentException("Snapshot provider is required.", nameof(provider));
        return _providers.TryGetValue(provider.Trim(), out var value)
            ? value
            : throw new InvalidOperationException("The requested snapshot provider is not configured.");
    }
}

public static class SnapshotProviderRules
{
    public const int AbsoluteMaxNodes = RecoveryScaleGuards.MaximumMandatoryGroups;
    public const int AbsoluteMaxVolumesPerNode = 64;
    private const int MaximumIdentifierLength = 128;

    public static void Validate(SnapshotPrepareRequest request)
    {
        if (request.ProfileId == Guid.Empty || request.RunId == Guid.Empty || request.RequestId == Guid.Empty ||
            request.Node.ClusterId == Guid.Empty)
            throw new ArgumentException("Snapshot profile, cluster, run, and request identities are required.");
        if (request.Node.CitusGroupId < 0 || request.Node.NodeId <= 0)
            throw new ArgumentException("Citus group and node identities are invalid.");
        if (!request.Node.IsActivePrimary)
            throw new InvalidOperationException("Only the captured active primary may be snapshotted.");
        ValidateProviderId(request.Node.ProviderInstanceId, "provider instance");
        ValidateProviderId(request.ConsistencyGroupId, "consistency group");
        if (request.Node.RequiredVolumes.Count is < 1 or > AbsoluteMaxVolumesPerNode)
            throw new InvalidOperationException($"Each node must contain 1-{AbsoluteMaxVolumesPerNode} required volumes.");
        if (!request.Node.RequiredVolumes.Select(x => x.VolumeId).Distinct(StringComparer.Ordinal).Count()
            .Equals(request.Node.RequiredVolumes.Count))
            throw new InvalidOperationException("Required volume identities must be unique.");
        foreach (var volume in request.Node.RequiredVolumes)
        {
            ValidateProviderId(volume.VolumeId, "volume");
            if (volume.Roles.Count == 0 || volume.Roles.Distinct().Count() != volume.Roles.Count ||
                volume.Roles.Any(role => !Enum.IsDefined(role)))
                throw new InvalidOperationException("Every required volume must have unique, known roles.");
            if (volume.Tablespaces.Count != 0 && !volume.Roles.Contains(SnapshotVolumeRole.Tablespace) &&
                    !volume.Roles.Contains(SnapshotVolumeRole.PgData) ||
                volume.Tablespaces.GroupBy(x => x.Oid).Any(x => x.Count() != 1) ||
                volume.Tablespaces.Any(x => x.Oid == 0 || !IsSha256(x.LocationHash)))
                throw new InvalidOperationException("Snapshot tablespace bindings are invalid.");
        }
        if (request.Node.RequiredVolumes.SelectMany(x => x.Tablespaces).GroupBy(x => x.Oid).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Each tablespace OID must map to exactly one required volume.");
        if (!request.Node.RequiredVolumes.Any(x => x.Roles.Contains(SnapshotVolumeRole.PgData)))
            throw new InvalidOperationException("PGDATA volume coverage is mandatory.");
    }

    public static string CreateInputHash(SnapshotPrepareRequest request)
    {
        Validate(request);
        var volumes = request.Node.RequiredVolumes.OrderBy(x => x.VolumeId, StringComparer.Ordinal)
            .Select(x => $"{x.VolumeId}:{string.Join(',', x.Roles.Order())}:" +
                string.Join(',', x.Tablespaces.OrderBy(t => t.Oid).Select(t => $"{t.Oid}:{t.LocationHash.ToLowerInvariant()}")));
        var canonical = string.Join('|', request.ProfileId.ToString("D"), request.Node.ClusterId.ToString("D"),
            request.RunId.ToString("D"), request.RequestId.ToString("D"), request.Node.CitusGroupId,
            request.Node.NodeId, request.ConsistencyGroupId, request.Node.ProviderInstanceId, string.Join(';', volumes));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string CreateRequestToken(SnapshotPrepareRequest request) => $"cm-{CreateInputHash(request)[..48]}";

    public static async Task<IReadOnlyList<TResult>> ExecuteBoundedAsync<T, TResult>(
        IReadOnlyList<T> items, int maxParallelRequests,
        Func<T, CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(operation);
        if (items.Count > AbsoluteMaxNodes) throw new InvalidOperationException("Snapshot node limit exceeded.");
        if (maxParallelRequests is < 1 or > AbsoluteMaxNodes)
            throw new ArgumentOutOfRangeException(nameof(maxParallelRequests));
        using var gate = new SemaphoreSlim(maxParallelRequests, maxParallelRequests);
        var results = new TResult[items.Count];
        await Task.WhenAll(items.Select(async (item, index) =>
        {
            await gate.WaitAsync(cancellationToken);
            try { results[index] = await operation(item, cancellationToken); }
            finally { gate.Release(); }
        }));
        return results;
    }

    private static void ValidateProviderId(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumIdentifierLength ||
            value.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '/' or '=')))
            throw new ArgumentException($"The {label} identity is invalid.");
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}

public sealed class SnapshotCreateUncertainException(string message) : InvalidOperationException(message);
