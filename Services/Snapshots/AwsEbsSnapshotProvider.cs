using System.Net;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.EC2;
using Amazon.EC2.Model;
using Microsoft.Extensions.Options;

namespace CitusManager.Services.Snapshots;

public sealed class AwsEbsSnapshotOptions
{
    public const string SectionName = "Backup:Snapshots:AwsEbs";
    public bool Enabled { get; set; }
    public string Region { get; set; } = string.Empty;
    public string ExpectedOwnerAccountId { get; set; } = string.Empty;
    public string? TestServiceUrl { get; set; }
    public bool AllowTestServiceUrl { get; set; }
    public int MaxParallelRequests { get; set; } = 4;
    public int MaxNodesPerOperation { get; set; } = 1_000;
    public int ReadThrottleRetries { get; set; } = 3;
    public int UncertainLookupAttempts { get; set; } = 4;
    public int RestorePollAttempts { get; set; } = 60;
    public int RestorePollDelayMilliseconds { get; set; } = 2000;
    public string[] AllowedProfileIds { get; set; } = [];
    public string[] AllowedInstanceIds { get; set; } = [];
    public string[] AllowedVolumeIds { get; set; } = [];
    public AwsEbsSnapshotTargetProfile[] TargetProfiles { get; set; } = [];
}

public sealed class AwsEbsSnapshotTargetProfile
{
    public Guid ProfileId { get; set; }
    public Guid ClusterId { get; set; }
    public int CitusGroupId { get; set; }
    public long NodeId { get; set; }
    public string InstanceId { get; set; } = string.Empty;
    public AwsEbsSnapshotVolumeProfile[] RequiredVolumes { get; set; } = [];
}

public sealed class AwsEbsSnapshotVolumeProfile
{
    public string VolumeId { get; set; } = string.Empty;
    public SnapshotVolumeRole[] Roles { get; set; } = [];
    public AwsEbsSnapshotTablespaceProfile[] Tablespaces { get; set; } = [];
}

public sealed class AwsEbsSnapshotTablespaceProfile
{
    public uint Oid { get; set; }
    public string LocationHash { get; set; } = string.Empty;
}

public sealed record AwsAttachedVolume(string VolumeId, string DeviceName, bool IsRoot);
public sealed record AwsInstanceInventory(string InstanceId, string OwnerAccountId, string Region,
    IReadOnlyList<AwsAttachedVolume> Volumes);
public sealed record AwsSnapshotRecord(string SnapshotId, string VolumeId, string OwnerAccountId,
    string State, IReadOnlyDictionary<string, string> Tags);
public sealed record AwsCreateSnapshotsCommand(string InstanceId, bool ExcludeBootVolume,
    IReadOnlyList<string> ExcludeDataVolumeIds, string Description,
    IReadOnlyDictionary<string, string> Tags);
public sealed record AwsCreateSnapshotsResponse(string ProviderRequestId,
    IReadOnlyList<AwsSnapshotRecord> Snapshots);
public sealed record AwsDescribeSnapshotsResult(IReadOnlyList<AwsSnapshotRecord> Snapshots,
    IReadOnlyList<string> MissingSnapshotIds);

public interface IAwsEc2SnapshotApi
{
    Task<AwsInstanceInventory?> DescribeInstanceAsync(string instanceId, CancellationToken cancellationToken);
    Task<AwsCreateSnapshotsResponse> CreateSnapshotsAsync(AwsCreateSnapshotsCommand command,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<AwsSnapshotRecord>> FindSnapshotsByRequestTokenAsync(string requestToken,
        CancellationToken cancellationToken);
    Task<AwsDescribeSnapshotsResult> DescribeSnapshotsAsync(IReadOnlyList<string> snapshotIds,
        CancellationToken cancellationToken);
    Task DeleteSnapshotAsync(string snapshotId, CancellationToken cancellationToken);
}

public sealed class AwsEc2ApiException(string safeMessage, bool isThrottling, Exception? inner = null)
    : InvalidOperationException(safeMessage, inner)
{
    public bool IsThrottling { get; } = isThrottling;
}

public sealed class AwsSnapshotNotFoundException(string snapshotId, Exception? inner = null)
    : InvalidOperationException("The exact AWS snapshot is already absent.", inner)
{
    public string SnapshotId { get; } = snapshotId;
}

public sealed class AwsEc2SnapshotApi : IAwsEc2SnapshotApi, IDisposable
{
    private readonly AwsEbsSnapshotOptions _options;
    private readonly Lazy<IAmazonEC2> _client;

    public AwsEc2SnapshotApi(IOptions<AwsEbsSnapshotOptions> configured)
    {
        _options = configured.Value;
        _client = new(() => CreateClient(configured.Value), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal AwsEc2SnapshotApi(IAmazonEC2 client, IOptions<AwsEbsSnapshotOptions> configured)
    {
        _options = configured.Value;
        _client = new(() => client, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public async Task<AwsInstanceInventory?> DescribeInstanceAsync(string instanceId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Value.DescribeInstancesAsync(new DescribeInstancesRequest
            { InstanceIds = [instanceId] }, ct);
            var matches = response.Reservations.SelectMany(x => x.Instances.Select(instance => (x.OwnerId, instance)))
                .Where(x => string.Equals(x.instance.InstanceId, instanceId, StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0) return null;
            if (matches.Length != 1) throw new AwsEc2ApiException("EC2 returned duplicate instance identities.", false);
            var (owner, item) = matches[0];
            var root = item.RootDeviceName;
            var volumes = item.BlockDeviceMappings
                .Where(x => x.Ebs?.VolumeId is not null)
                .Select(x => new AwsAttachedVolume(x.Ebs.VolumeId, x.DeviceName,
                    string.Equals(x.DeviceName, root, StringComparison.Ordinal)))
                .ToArray();
            return new(instanceId, owner ?? string.Empty, _options.Region, volumes);
        }
        catch (AmazonEC2Exception exception) { throw Convert(exception); }
    }

    public async Task<AwsCreateSnapshotsResponse> CreateSnapshotsAsync(AwsCreateSnapshotsCommand command,
        CancellationToken ct)
    {
        try
        {
            var response = await _client.Value.CreateSnapshotsAsync(new CreateSnapshotsRequest
            {
                Description = command.Description,
                InstanceSpecification = new InstanceSpecification
                {
                    InstanceId = command.InstanceId,
                    ExcludeBootVolume = command.ExcludeBootVolume,
                    ExcludeDataVolumeIds = [.. command.ExcludeDataVolumeIds]
                },
                TagSpecifications =
                [
                    new TagSpecification
                    {
                        ResourceType = ResourceType.Snapshot,
                        Tags = command.Tags.OrderBy(x => x.Key, StringComparer.Ordinal)
                            .Select(x => new Tag(x.Key, x.Value)).ToList()
                    }
                ]
            }, ct);
            return new(response.ResponseMetadata?.RequestId ?? string.Empty,
                response.Snapshots.Select(Map).ToArray());
        }
        catch (AmazonEC2Exception exception) { throw Convert(exception); }
    }

    public async Task<IReadOnlyList<AwsSnapshotRecord>> FindSnapshotsByRequestTokenAsync(string requestToken,
        CancellationToken ct)
    {
        try
        {
            return await DescribeRawAsync(new DescribeSnapshotsRequest
            {
                OwnerIds = ["self"],
                Filters = [new Filter("tag:" + AwsEbsSnapshotProvider.RequestTokenTag, [requestToken])]
            }, ct);
        }
        catch (AmazonEC2Exception exception) { throw Convert(exception); }
    }

    public async Task<AwsDescribeSnapshotsResult> DescribeSnapshotsAsync(IReadOnlyList<string> snapshotIds,
        CancellationToken ct)
    {
        if (snapshotIds.Count == 0) return new([], []);
        if (snapshotIds.Distinct(StringComparer.Ordinal).Count() != snapshotIds.Count)
            throw new ArgumentException("Snapshot identities must be unique.", nameof(snapshotIds));
        try
        {
            var records = await DescribeRawAsync(new DescribeSnapshotsRequest
            { OwnerIds = ["self"], SnapshotIds = [.. snapshotIds] }, ct);
            var found = records.Select(x => x.SnapshotId).ToHashSet(StringComparer.Ordinal);
            return new(records, snapshotIds.Where(x => !found.Contains(x)).ToArray());
        }
        catch (AmazonEC2Exception exception) when (IsNotFound(exception))
        {
            var records = new List<AwsSnapshotRecord>(snapshotIds.Count);
            var missing = new List<string>();
            foreach (var snapshotId in snapshotIds)
            {
                try
                {
                    var itemRecords = await DescribeRawAsync(new DescribeSnapshotsRequest
                    { OwnerIds = ["self"], SnapshotIds = [snapshotId] }, ct);
                    if (itemRecords.Any(x => string.Equals(x.SnapshotId, snapshotId, StringComparison.Ordinal)))
                        records.AddRange(itemRecords);
                    else missing.Add(snapshotId);
                }
                catch (AmazonEC2Exception itemException) when (IsNotFound(itemException))
                { missing.Add(snapshotId); }
                catch (AmazonEC2Exception itemException) { throw Convert(itemException); }
            }
            return new(records, missing);
        }
        catch (AmazonEC2Exception exception) { throw Convert(exception); }
    }

    public async Task DeleteSnapshotAsync(string snapshotId, CancellationToken ct)
    {
        try { await _client.Value.DeleteSnapshotAsync(new DeleteSnapshotRequest { SnapshotId = snapshotId }, ct); }
        catch (AmazonEC2Exception exception) when (IsNotFound(exception))
        { throw new AwsSnapshotNotFoundException(snapshotId, exception); }
        catch (AmazonEC2Exception exception) { throw Convert(exception); }
    }

    private async Task<IReadOnlyList<AwsSnapshotRecord>> DescribeRawAsync(DescribeSnapshotsRequest request,
        CancellationToken ct)
    {
        var results = new List<AwsSnapshotRecord>();
        do
        {
            var response = await _client.Value.DescribeSnapshotsAsync(request, ct);
            results.AddRange(response.Snapshots.Select(Map));
            request.NextToken = response.NextToken;
        } while (!string.IsNullOrEmpty(request.NextToken));
        return results;
    }

    private static AwsSnapshotRecord Map(SnapshotInfo item) => new(item.SnapshotId, item.VolumeId,
        item.OwnerId ?? string.Empty, item.State?.Value ?? string.Empty,
        item.Tags.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal));

    private static AwsSnapshotRecord Map(Snapshot item) => new(item.SnapshotId, item.VolumeId,
        item.OwnerId ?? string.Empty, item.State?.Value ?? string.Empty,
        item.Tags.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal));

    internal static AwsEc2ApiException Convert(AmazonEC2Exception exception)
    {
        var errorCode = exception.ErrorCode ?? string.Empty;
        var throttled = exception.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable ||
            errorCode.Contains("throttl", StringComparison.OrdinalIgnoreCase) ||
            errorCode.Contains("requestlimit", StringComparison.OrdinalIgnoreCase);
        return new(throttled ? "AWS EC2 throttled the snapshot control-plane request."
            : "AWS EC2 rejected the snapshot control-plane request.", throttled, exception);
    }

    private static bool IsNotFound(AmazonEC2Exception exception) =>
        string.Equals(exception.ErrorCode, "InvalidSnapshot.NotFound", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_client.IsValueCreated) _client.Value.Dispose();
    }

    internal static IAmazonEC2 CreateClient(AwsEbsSnapshotOptions options)
    {
        var config = new AmazonEC2Config { MaxErrorRetry = 0 };
        if (!string.IsNullOrWhiteSpace(options.TestServiceUrl))
        {
            if (!options.AllowTestServiceUrl || !Uri.TryCreate(options.TestServiceUrl, UriKind.Absolute, out var endpoint) ||
                (endpoint.Scheme != Uri.UriSchemeHttps &&
                    !(endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback)))
                throw new InvalidOperationException("AWS test service URL must be explicitly enabled and use HTTPS or loopback HTTP.");
            config.ServiceURL = endpoint.AbsoluteUri;
            config.AuthenticationRegion = options.Region;
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        // No credentials are accepted by this configuration model. The SDK default chain/instance role is used.
        return new AmazonEC2Client(config);
    }
}

public sealed class AwsEbsSnapshotProvider(
    IAwsEc2SnapshotApi api,
    IOptions<AwsEbsSnapshotOptions> configured,
    TimeProvider timeProvider) : ISnapshotProvider, ISnapshotTargetProfileSource
{
    public const string ProviderName = "AwsEbs";
    public const string ManagedByTag = "citus-manager/managed-by";
    public const string RequestTokenTag = "citus-manager/request-token";
    public const string InputHashTag = "citus-manager/input-hash";
    private const string ManagedByValue = "citus-manager";
    private static readonly Regex InstancePattern = new("^i-[0-9a-f]{8,17}$", RegexOptions.CultureInvariant);
    private static readonly Regex VolumePattern = new("^vol-[0-9a-f]{8,17}$", RegexOptions.CultureInvariant);
    private static readonly Regex SnapshotPattern = new("^snap-[0-9a-f]{8,17}$", RegexOptions.CultureInvariant);
    private static readonly Regex AccountPattern = new("^[0-9]{12}$", RegexOptions.CultureInvariant);
    private static readonly Regex HashPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private readonly AwsEbsSnapshotOptions _options = configured.Value;
    private readonly SemaphoreSlim _requests = new(ValidateParallel(configured.Value.MaxParallelRequests));
    private readonly ConcurrentDictionary<string, byte> _createAttemptFence = new(StringComparer.Ordinal);

    public SnapshotProviderCapabilities Capabilities { get; } = new(ProviderName,
        AtomicPerNodeMultiVolumeGroup: true, SupportsTags: true, SupportsDelete: true,
        RequiresCreateAcknowledgement: true,
        NativeCreateIdempotency: false,
        RequiresDurableCreateAttemptFence: true,
        MaxParallelRequests: ValidateParallel(configured.Value.MaxParallelRequests),
        MaxNodesPerOperation: Math.Clamp(configured.Value.MaxNodesPerOperation, 1, SnapshotProviderRules.AbsoluteMaxNodes),
        MaxVolumesPerNode: SnapshotProviderRules.AbsoluteMaxVolumesPerNode);

    public string Provider => ProviderName;

    public IReadOnlyList<SnapshotConfiguredNodeTarget> GetTargets(Guid profileId, Guid clusterId)
    {
        if (profileId == Guid.Empty || clusterId == Guid.Empty)
            throw new ArgumentException("Snapshot profile and cluster identities are required.");
        if (!_options.Enabled) throw new InvalidOperationException("AWS EBS snapshots are disabled.");
        var profiles = _options.TargetProfiles.Where(x => x.ProfileId == profileId && x.ClusterId == clusterId)
            .OrderBy(x => x.CitusGroupId).ThenBy(x => x.NodeId).ToArray();
        if (profiles.Length is < 1 or > SnapshotProviderRules.AbsoluteMaxNodes ||
            profiles.GroupBy(x => x.CitusGroupId).Any(x => x.Count() != 1) ||
            profiles.GroupBy(x => x.NodeId).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Configured AWS EBS snapshot targets are incomplete or ambiguous.");
        return profiles.Select(profile =>
        {
            if (profile.RequiredVolumes.Length is < 1 or > SnapshotProviderRules.AbsoluteMaxVolumesPerNode ||
                profile.RequiredVolumes.Select(x => x.VolumeId).Distinct(StringComparer.Ordinal).Count() != profile.RequiredVolumes.Length ||
                profile.RequiredVolumes.Any(x => x.Roles.Length == 0 || x.Roles.Distinct().Count() != x.Roles.Length ||
                    x.Tablespaces.GroupBy(t => t.Oid).Any(t => t.Count() != 1) ||
                    x.Tablespaces.Any(t => t.Oid == 0 || !HashPattern.IsMatch(t.LocationHash.ToLowerInvariant()) ||
                        !x.Roles.Contains(SnapshotVolumeRole.Tablespace) && !x.Roles.Contains(SnapshotVolumeRole.PgData))) ||
                profile.RequiredVolumes.SelectMany(x => x.Tablespaces).GroupBy(x => x.Oid).Any(x => x.Count() != 1) ||
                !profile.RequiredVolumes.Any(x => x.Roles.Contains(SnapshotVolumeRole.PgData)))
                throw new InvalidOperationException("Configured AWS EBS target volume coverage is invalid.");
            return new SnapshotConfiguredNodeTarget(profile.ProfileId, profile.ClusterId, profile.CitusGroupId,
                profile.NodeId, profile.InstanceId, profile.RequiredVolumes.Select(x =>
                    new SnapshotRequiredVolume(x.VolumeId, x.Roles.Order().ToArray())
                    { Tablespaces = x.Tablespaces.OrderBy(t => t.Oid)
                        .Select(t => new SnapshotTablespaceBinding(t.Oid, t.LocationHash.ToLowerInvariant())).ToArray() }).ToArray());
        }).ToArray();
    }

    public async Task<SnapshotPrepareResult> PrepareAsync(SnapshotPrepareRequest request, CancellationToken ct)
    {
        EnsureEnabledAndAllowed(request);
        return await WithPermitAsync(token => PrepareCoreAsync(request, token), ct);
    }

    public async Task<SnapshotCreateAcknowledgement> CreateAsync(SnapshotPrepareResult prepared, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        EnsureEnabledAndAllowed(prepared.Request);
        EnsurePreparedIdentity(prepared);
        return await WithPermitAsync<SnapshotCreateAcknowledgement>(async token =>
        {
            var current = await PrepareCoreAsync(prepared.Request, token);
            if (!Equivalent(prepared, current))
                throw new InvalidOperationException("EC2 instance attachments changed after snapshot preparation.");

            var existing = await ReadWithRetryAsync(
                inner => api.FindSnapshotsByRequestTokenAsync(prepared.RequestToken, inner), token);
            if (existing.Count != 0)
                return CreateAcknowledgement(prepared, ValidateSnapshotSet(prepared, existing), "lookup-replay");
            if (!_createAttemptFence.TryAdd(prepared.RequestToken, 0))
                throw new SnapshotCreateUncertainException(
                    "This process already issued the immutable snapshot request; only identity lookup is allowed.");

            var tags = RequiredTags(prepared.Request, prepared.RequestToken, prepared.InputHash);
            AwsCreateSnapshotsResponse response;
            try
            {
                // EC2 CreateSnapshots has no client-token field. Never retry the mutating call; the deterministic
                // request token is written as a mandatory tag and is the only recovery key after an uncertain result.
                response = await api.CreateSnapshotsAsync(new(prepared.Request.Node.ProviderInstanceId,
                    prepared.ExcludeBootVolume, prepared.ExcludedDataVolumeIds,
                    $"Citus Manager coordinated snapshot {prepared.Request.RequestId:D}", tags), token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                var recovered = await LookupAfterUncertainCreateAsync(prepared, token);
                if (recovered is not null) return CreateAcknowledgement(prepared, recovered, "lookup-uncertain");
                throw new SnapshotCreateUncertainException(
                    "Snapshot create acknowledgement is uncertain; retry must only look up the same request identity.");
            }
            if (string.IsNullOrWhiteSpace(response.ProviderRequestId))
                throw new SnapshotCreateUncertainException("AWS did not return the required create acknowledgement identity.");
            var snapshots = ValidateSnapshotSet(prepared, response.Snapshots);
            return CreateAcknowledgement(prepared, snapshots, response.ProviderRequestId);
        }, ct);
    }

    public async Task<SnapshotCreateAcknowledgement?> LookupCreateAsync(SnapshotPrepareResult prepared,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        EnsureEnabledAndAllowed(prepared.Request);
        EnsurePreparedIdentity(prepared);
        return await WithPermitAsync<SnapshotCreateAcknowledgement?>(async token =>
        {
            var records = await ReadWithRetryAsync(
                inner => api.FindSnapshotsByRequestTokenAsync(prepared.RequestToken, inner), token);
            return records.Count == 0 ? null
                : CreateAcknowledgement(prepared, ValidateSnapshotSet(prepared, records), "lookup-only");
        }, ct);
    }

    public async Task<SnapshotCreateObservation> InspectCreateAsync(SnapshotPrepareResult prepared,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        EnsureEnabledAndAllowed(prepared.Request);
        EnsurePreparedIdentity(prepared);
        return await WithPermitAsync<SnapshotCreateObservation>(async token =>
        {
            var records = await ReadWithRetryAsync(
                inner => api.FindSnapshotsByRequestTokenAsync(prepared.RequestToken, inner), token);
            var snapshots = ValidateObservedSubset(prepared, records);
            var complete = snapshots.Count == prepared.RequiredVolumes.Count;
            return new(prepared.RequestToken, complete, timeProvider.GetUtcNow(), snapshots,
                records.Count == 0 ? "No snapshots are currently visible for the immutable request identity."
                : complete ? null : "Only an incomplete snapshot subset is currently visible.");
        }, ct);
    }

    public async Task<SnapshotStatusResult> GetStatusAsync(SnapshotCreateAcknowledgement acknowledgement,
        CancellationToken ct)
    {
        ValidateAcknowledgement(acknowledgement);
        return await WithPermitAsync<SnapshotStatusResult>(async token =>
        {
            var described = await ReadWithRetryAsync(inner => api.DescribeSnapshotsAsync(
                acknowledgement.Snapshots.Select(x => x.SnapshotId).ToArray(), inner), token);
            ValidateDescribeResult(acknowledgement, described);
            var snapshots = ValidateSnapshotSet(acknowledgement, described.Snapshots, allowMissing: true);
            var status = described.MissingSnapshotIds.Count != 0 ? SnapshotSetStatus.Error
                : snapshots.Any(x => x.Status == SnapshotSetStatus.Error) ? SnapshotSetStatus.Error
                : snapshots.All(x => x.Status == SnapshotSetStatus.Completed) ? SnapshotSetStatus.Completed
                : SnapshotSetStatus.Pending;
            return new(status, timeProvider.GetUtcNow(), snapshots,
                described.MissingSnapshotIds.Count != 0 ? "At least one acknowledged snapshot is already absent."
                : status == SnapshotSetStatus.Error ? "At least one snapshot in the atomic set failed." : null,
                described.MissingSnapshotIds);
        }, ct);
    }

    public async Task<SnapshotDeleteResult> DeleteAsync(SnapshotCreateAcknowledgement acknowledgement,
        CancellationToken ct)
    {
        ValidateAcknowledgement(acknowledgement);
        return await WithPermitAsync<SnapshotDeleteResult>(async token =>
        {
            var expectedIds = acknowledgement.Snapshots.Select(x => x.SnapshotId).Order(StringComparer.Ordinal).ToArray();
            var described = await ReadWithRetryAsync(inner => api.DescribeSnapshotsAsync(expectedIds, inner), token);
            ValidateDescribeResult(acknowledgement, described);
            var records = described.Snapshots;
            if (records.Count != 0) _ = ValidateSnapshotSet(acknowledgement, records, allowMissing: true);
            var deleted = new List<string>();
            var absent = described.MissingSnapshotIds.ToList();
            var uncertain = new List<string>();
            foreach (var snapshot in records.OrderBy(x => x.SnapshotId, StringComparer.Ordinal))
            {
                try
                {
                    await api.DeleteSnapshotAsync(snapshot.SnapshotId, token);
                    deleted.Add(snapshot.SnapshotId);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (AwsSnapshotNotFoundException exception) when (
                    string.Equals(exception.SnapshotId, snapshot.SnapshotId, StringComparison.Ordinal))
                { absent.Add(snapshot.SnapshotId); }
                catch (AwsEc2ApiException exception) when (exception.IsThrottling)
                { uncertain.Add(snapshot.SnapshotId); }
                catch (AwsEc2ApiException) { throw; }
                catch { uncertain.Add(snapshot.SnapshotId); }
            }
            return new(timeProvider.GetUtcNow(), deleted, absent.Order(StringComparer.Ordinal).ToArray(), uncertain);
        }, ct);
    }

    public async Task<SnapshotDeleteResult> DeleteIncompleteCreateAsync(SnapshotPrepareResult prepared,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        EnsureEnabledAndAllowed(prepared.Request);
        EnsurePreparedIdentity(prepared);
        return await WithPermitAsync<SnapshotDeleteResult>(async token =>
        {
            var records = await ReadWithRetryAsync(
                inner => api.FindSnapshotsByRequestTokenAsync(prepared.RequestToken, inner), token);
            _ = ValidateObservedSubset(prepared, records);
            if (records.Count == prepared.RequiredVolumes.Count)
                throw new InvalidOperationException(
                    "A complete snapshot set requires its acknowledged delete workflow.");
            var deleted = new List<string>();
            var absent = new List<string>();
            var uncertain = new List<string>();
            foreach (var snapshot in records.OrderBy(x => x.SnapshotId, StringComparer.Ordinal))
            {
                try
                {
                    await api.DeleteSnapshotAsync(snapshot.SnapshotId, token);
                    deleted.Add(snapshot.SnapshotId);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (AwsSnapshotNotFoundException exception) when (
                    string.Equals(exception.SnapshotId, snapshot.SnapshotId, StringComparison.Ordinal))
                { absent.Add(snapshot.SnapshotId); }
                catch (AwsEc2ApiException exception) when (exception.IsThrottling)
                { uncertain.Add(snapshot.SnapshotId); }
                catch (AwsEc2ApiException) { throw; }
                catch { uncertain.Add(snapshot.SnapshotId); }
            }
            return new(timeProvider.GetUtcNow(), deleted, absent, uncertain);
        }, ct);
    }

    private async Task<SnapshotPrepareResult> PrepareCoreAsync(SnapshotPrepareRequest request, CancellationToken ct)
    {
        var inventory = await ReadWithRetryAsync(inner => api.DescribeInstanceAsync(
            request.Node.ProviderInstanceId, inner), ct)
            ?? throw new InvalidOperationException("The allowlisted EC2 instance was not found in the configured region.");
        if (!string.Equals(inventory.InstanceId, request.Node.ProviderInstanceId, StringComparison.Ordinal) ||
            !string.Equals(inventory.Region, _options.Region, StringComparison.Ordinal) ||
            !string.Equals(inventory.OwnerAccountId, _options.ExpectedOwnerAccountId, StringComparison.Ordinal))
            throw new InvalidOperationException("EC2 instance account or region identity does not match the configured scope.");
        if (inventory.Volumes.Count == 0 || inventory.Volumes.Select(x => x.VolumeId)
            .Distinct(StringComparer.Ordinal).Count() != inventory.Volumes.Count)
            throw new InvalidOperationException("EC2 returned an invalid attachment inventory.");

        var required = request.Node.RequiredVolumes.ToDictionary(x => x.VolumeId, StringComparer.Ordinal);
        var attached = inventory.Volumes.ToDictionary(x => x.VolumeId, StringComparer.Ordinal);
        var missing = required.Keys.Where(x => !attached.ContainsKey(x)).ToArray();
        if (missing.Length != 0) throw new InvalidOperationException("A required PostgreSQL volume is not attached to the active primary.");
        foreach (var pair in required)
        {
            var roleSaysRoot = pair.Value.Roles.Contains(SnapshotVolumeRole.Root);
            if (roleSaysRoot != attached[pair.Key].IsRoot)
                throw new InvalidOperationException("Required volume root-role metadata does not match the EC2 attachment.");
        }
        var extra = inventory.Volumes.Where(x => !required.ContainsKey(x.VolumeId)).ToArray();
        var excludeBoot = extra.Any(x => x.IsRoot);
        var excludedData = extra.Where(x => !x.IsRoot).Select(x => x.VolumeId).Order(StringComparer.Ordinal).ToArray();
        if (excludedData.Length > 40)
            throw new InvalidOperationException("EC2 CreateSnapshots supports at most 40 excluded data volumes.");
        var preparedVolumes = request.Node.RequiredVolumes.OrderBy(x => x.VolumeId, StringComparer.Ordinal)
            .Select(x => new SnapshotPreparedVolume(x.VolumeId, attached[x.VolumeId].DeviceName,
                attached[x.VolumeId].IsRoot, x.Roles.ToArray()) { Tablespaces = x.Tablespaces.ToArray() }).ToArray();
        var hash = SnapshotProviderRules.CreateInputHash(request);
        return new(ProviderName, _options.Region, _options.ExpectedOwnerAccountId,
            "cm-" + hash[..48], hash, request, preparedVolumes, excludedData, excludeBoot);
    }

    private void EnsureEnabledAndAllowed(SnapshotPrepareRequest request)
    {
        SnapshotProviderRules.Validate(request);
        if (!_options.Enabled) throw new InvalidOperationException("AWS EBS snapshots are disabled.");
        if (string.IsNullOrWhiteSpace(_options.Region) || !AccountPattern.IsMatch(_options.ExpectedOwnerAccountId))
            throw new InvalidOperationException("AWS EBS region and expected owner account must be configured.");
        if (!InstancePattern.IsMatch(request.Node.ProviderInstanceId))
            throw new ArgumentException("EC2 instance identity is invalid.");
        _ = ResolveTargetProfile(request);
        if (!Allowed(_options.AllowedProfileIds, request.ProfileId.ToString("D")) ||
            !Allowed(_options.AllowedInstanceIds, request.Node.ProviderInstanceId) ||
            request.Node.RequiredVolumes.Any(x => !VolumePattern.IsMatch(x.VolumeId) ||
                !Allowed(_options.AllowedVolumeIds, x.VolumeId)))
            throw new InvalidOperationException("Snapshot target is outside the configured profile/instance/volume allowlist.");
    }

    private AwsEbsSnapshotTargetProfile ResolveTargetProfile(SnapshotPrepareRequest request)
    {
        if (_options.TargetProfiles.Length == 0)
            throw new InvalidOperationException("No typed AWS EBS snapshot target profiles are configured.");
        var duplicateKeys = _options.TargetProfiles.GroupBy(x =>
            (x.ProfileId, x.ClusterId, x.CitusGroupId, x.NodeId, x.InstanceId)).Any(group => group.Count() != 1);
        if (duplicateKeys) throw new InvalidOperationException("AWS EBS snapshot target profile keys must be unique.");
        if (_options.TargetProfiles.GroupBy(x => new { x.ProfileId, x.ClusterId })
            .Any(group => group.Count() > SnapshotProviderRules.AbsoluteMaxNodes))
            throw new InvalidOperationException("AWS EBS snapshot target profile node limit exceeded.");
        var matches = _options.TargetProfiles.Where(x => x.ProfileId == request.ProfileId &&
            x.ClusterId == request.Node.ClusterId && x.CitusGroupId == request.Node.CitusGroupId &&
            x.NodeId == request.Node.NodeId &&
            string.Equals(x.InstanceId, request.Node.ProviderInstanceId, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("Snapshot request does not match one exact configured topology target profile.");
        var profile = matches[0];
        if (!InstancePattern.IsMatch(profile.InstanceId) || profile.RequiredVolumes.Length is < 1 or > 64 ||
            profile.RequiredVolumes.Select(x => x.VolumeId).Distinct(StringComparer.Ordinal).Count() != profile.RequiredVolumes.Length ||
            profile.RequiredVolumes.Any(x => !VolumePattern.IsMatch(x.VolumeId) || x.Roles.Length == 0 ||
                x.Roles.Distinct().Count() != x.Roles.Length || x.Roles.Any(role => !Enum.IsDefined(role)) ||
                x.Tablespaces.GroupBy(t => t.Oid).Any(t => t.Count() != 1) ||
                x.Tablespaces.Any(t => t.Oid == 0 || !HashPattern.IsMatch(t.LocationHash.ToLowerInvariant()) ||
                    !x.Roles.Contains(SnapshotVolumeRole.Tablespace) && !x.Roles.Contains(SnapshotVolumeRole.PgData))) ||
            profile.RequiredVolumes.SelectMany(x => x.Tablespaces).GroupBy(x => x.Oid).Any(x => x.Count() != 1) ||
            !profile.RequiredVolumes.Any(x => x.Roles.Contains(SnapshotVolumeRole.PgData)))
            throw new InvalidOperationException("Configured AWS EBS target profile volume coverage is invalid.");
        var requested = request.Node.RequiredVolumes.ToDictionary(x => x.VolumeId, x => new
        { Roles = x.Roles.Order().ToArray(), Tablespaces = x.Tablespaces.OrderBy(t => t.Oid).ToArray() }, StringComparer.Ordinal);
        if (requested.Count != profile.RequiredVolumes.Length || profile.RequiredVolumes.Any(configuredVolume =>
                !requested.TryGetValue(configuredVolume.VolumeId, out var requestedVolume) ||
                !requestedVolume.Roles.SequenceEqual(configuredVolume.Roles.Order()) ||
                !requestedVolume.Tablespaces.SequenceEqual(configuredVolume.Tablespaces.OrderBy(t => t.Oid)
                    .Select(t => new SnapshotTablespaceBinding(t.Oid, t.LocationHash.ToLowerInvariant())))))
            throw new InvalidOperationException(
                "Snapshot request volume identities and roles must exactly match configured target coverage.");
        return profile;
    }

    private void EnsurePreparedIdentity(SnapshotPrepareResult prepared)
    {
        var hash = SnapshotProviderRules.CreateInputHash(prepared.Request);
        if (!string.Equals(prepared.Provider, ProviderName, StringComparison.Ordinal) ||
            !string.Equals(prepared.Region, _options.Region, StringComparison.Ordinal) ||
            !string.Equals(prepared.OwnerAccountId, _options.ExpectedOwnerAccountId, StringComparison.Ordinal) ||
            !string.Equals(prepared.InputHash, hash, StringComparison.Ordinal) ||
            !string.Equals(prepared.RequestToken, "cm-" + hash[..48], StringComparison.Ordinal))
            throw new InvalidOperationException("Prepared snapshot identity is not valid for this provider configuration.");
    }

    private void ValidateAcknowledgement(SnapshotCreateAcknowledgement acknowledgement)
    {
        ArgumentNullException.ThrowIfNull(acknowledgement);
        if (!_options.Enabled || !string.Equals(acknowledgement.Provider, ProviderName, StringComparison.Ordinal) ||
            !string.Equals(acknowledgement.Region, _options.Region, StringComparison.Ordinal) ||
            !string.Equals(acknowledgement.OwnerAccountId, _options.ExpectedOwnerAccountId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(acknowledgement.ProviderRequestId) ||
            !HashPattern.IsMatch(acknowledgement.InputHash) ||
            !string.Equals(acknowledgement.RequestToken, "cm-" + acknowledgement.InputHash[..48], StringComparison.Ordinal) ||
            acknowledgement.ProfileId == Guid.Empty || acknowledgement.ClusterId == Guid.Empty || acknowledgement.RunId == Guid.Empty ||
            acknowledgement.RequestId == Guid.Empty || acknowledgement.Snapshots.Count is < 1 or > 64 ||
            acknowledgement.Snapshots.Select(x => x.SnapshotId).Distinct(StringComparer.Ordinal).Count() != acknowledgement.Snapshots.Count ||
            acknowledgement.Snapshots.Select(x => x.VolumeId).Distinct(StringComparer.Ordinal).Count() != acknowledgement.Snapshots.Count)
            throw new InvalidOperationException("Snapshot acknowledgement identity is invalid.");
        if (!InstancePattern.IsMatch(acknowledgement.ProviderInstanceId) ||
            !Allowed(_options.AllowedProfileIds, acknowledgement.ProfileId.ToString("D")) ||
            !Allowed(_options.AllowedInstanceIds, acknowledgement.ProviderInstanceId) ||
            acknowledgement.Snapshots.Any(x => !SnapshotPattern.IsMatch(x.SnapshotId) ||
                !VolumePattern.IsMatch(x.VolumeId) || !Allowed(_options.AllowedVolumeIds, x.VolumeId)))
            throw new InvalidOperationException("Snapshot acknowledgement is outside the configured allowlist.");
        var profiles = _options.TargetProfiles.Where(x => x.ProfileId == acknowledgement.ProfileId &&
            x.ClusterId == acknowledgement.ClusterId && x.CitusGroupId == acknowledgement.CitusGroupId &&
            x.NodeId == acknowledgement.NodeId &&
            string.Equals(x.InstanceId, acknowledgement.ProviderInstanceId, StringComparison.Ordinal)).ToArray();
        if (profiles.Length != 1 || profiles[0].RequiredVolumes.Select(x => x.VolumeId)
            .ToHashSet(StringComparer.Ordinal).SetEquals(acknowledgement.Snapshots.Select(x => x.VolumeId)) is false)
            throw new InvalidOperationException("Snapshot acknowledgement does not match configured target coverage.");
    }

    private static void ValidateDescribeResult(SnapshotCreateAcknowledgement acknowledgement,
        AwsDescribeSnapshotsResult described)
    {
        var expected = acknowledgement.Snapshots.Select(x => x.SnapshotId).ToHashSet(StringComparer.Ordinal);
        var found = described.Snapshots.Select(x => x.SnapshotId).ToArray();
        var missing = described.MissingSnapshotIds.ToArray();
        if (found.Distinct(StringComparer.Ordinal).Count() != found.Length ||
            missing.Distinct(StringComparer.Ordinal).Count() != missing.Length ||
            found.Any(x => !expected.Contains(x)) || missing.Any(x => !expected.Contains(x)) ||
            found.Intersect(missing, StringComparer.Ordinal).Any() ||
            found.Concat(missing).ToHashSet(StringComparer.Ordinal).SetEquals(expected) is false)
            throw new InvalidOperationException("AWS describe response does not exactly account for requested snapshots.");
    }

    private IReadOnlyList<SnapshotVolumeAcknowledgement> ValidateSnapshotSet(
        SnapshotPrepareResult prepared, IReadOnlyList<AwsSnapshotRecord> records)
    {
        var expectedVolumes = prepared.RequiredVolumes.Select(x => x.VolumeId).ToArray();
        ValidateRecords(records, expectedVolumes, prepared.RequestToken, prepared.OwnerAccountId,
            RequiredTags(prepared.Request, prepared.RequestToken, prepared.InputHash), allowMissing: false);
        return records.OrderBy(x => x.VolumeId, StringComparer.Ordinal).Select(MapAcknowledgement).ToArray();
    }

    private IReadOnlyList<SnapshotVolumeAcknowledgement> ValidateObservedSubset(
        SnapshotPrepareResult prepared, IReadOnlyList<AwsSnapshotRecord> records)
    {
        ValidateRecords(records, prepared.RequiredVolumes.Select(x => x.VolumeId).ToArray(),
            prepared.RequestToken, prepared.OwnerAccountId,
            RequiredTags(prepared.Request, prepared.RequestToken, prepared.InputHash),
            allowMissing: true);
        return records.OrderBy(x => x.VolumeId, StringComparer.Ordinal).Select(MapAcknowledgement).ToArray();
    }

    private IReadOnlyList<SnapshotVolumeAcknowledgement> ValidateSnapshotSet(
        SnapshotCreateAcknowledgement acknowledgement, IReadOnlyList<AwsSnapshotRecord> records,
        bool allowMissing = false)
    {
        var tags = RequiredTags(new SnapshotPrepareRequest(acknowledgement.ProfileId,
            acknowledgement.RunId, acknowledgement.RequestId, acknowledgement.ConsistencyGroupId,
            new(acknowledgement.ClusterId, acknowledgement.CitusGroupId, acknowledgement.NodeId, true,
                acknowledgement.ProviderInstanceId, acknowledgement.Snapshots.Select(x =>
                    new SnapshotRequiredVolume(x.VolumeId, [SnapshotVolumeRole.PgData])).ToArray())),
            acknowledgement.RequestToken, acknowledgement.InputHash);
        ValidateRecords(records, acknowledgement.Snapshots.Select(x => x.VolumeId).ToArray(),
            acknowledgement.RequestToken, acknowledgement.OwnerAccountId, tags, allowMissing,
            acknowledgement.Snapshots.ToDictionary(x => x.SnapshotId, x => x.VolumeId, StringComparer.Ordinal));
        return records.OrderBy(x => x.VolumeId, StringComparer.Ordinal).Select(MapAcknowledgement).ToArray();
    }

    private static void ValidateRecords(IReadOnlyList<AwsSnapshotRecord> records,
        IReadOnlyList<string> expectedVolumes, string requestToken, string owner,
        IReadOnlyDictionary<string, string> requiredTags, bool allowMissing,
        IReadOnlyDictionary<string, string>? expectedSnapshotMapping = null)
    {
        if (records.Select(x => x.SnapshotId).Distinct(StringComparer.Ordinal).Count() != records.Count ||
            records.Select(x => x.VolumeId).Distinct(StringComparer.Ordinal).Count() != records.Count)
            throw new InvalidOperationException("AWS returned duplicate snapshot or volume identities.");
        var expected = expectedVolumes.ToHashSet(StringComparer.Ordinal);
        if ((!allowMissing && records.Count != expected.Count) || records.Any(x => !expected.Contains(x.VolumeId)))
            throw new SnapshotCreateUncertainException("AWS returned a partial or foreign snapshot set.");
        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record.SnapshotId) || !string.Equals(record.OwnerAccountId, owner, StringComparison.Ordinal) ||
                !record.Tags.TryGetValue(RequestTokenTag, out var token) || !string.Equals(token, requestToken, StringComparison.Ordinal) ||
                requiredTags.Any(tag => !record.Tags.TryGetValue(tag.Key, out var value) ||
                    !string.Equals(value, tag.Value, StringComparison.Ordinal)) ||
                expectedSnapshotMapping is not null && (!expectedSnapshotMapping.TryGetValue(record.SnapshotId, out var volume) ||
                    !string.Equals(volume, record.VolumeId, StringComparison.Ordinal)))
                throw new InvalidOperationException("AWS returned a snapshot outside the exact owned request set.");
        }
    }

    private async Task<IReadOnlyList<SnapshotVolumeAcknowledgement>?> LookupAfterUncertainCreateAsync(
        SnapshotPrepareResult prepared, CancellationToken ct)
    {
        var attempts = Math.Clamp(_options.UncertainLookupAttempts, 1, 10);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(50 * (1 << Math.Min(attempt, 4))), ct);
            IReadOnlyList<AwsSnapshotRecord> records;
            try { records = await ReadWithRetryAsync(inner => api.FindSnapshotsByRequestTokenAsync(prepared.RequestToken, inner), ct); }
            catch { continue; }
            if (records.Count == 0) continue;
            try { return ValidateSnapshotSet(prepared, records); }
            catch (SnapshotCreateUncertainException) when (attempt + 1 < attempts) { }
        }
        return null;
    }

    private async Task<T> ReadWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var retries = Math.Clamp(_options.ReadThrottleRetries, 0, 5);
        for (var attempt = 0; ; attempt++)
        {
            try { return await action(ct); }
            catch (AwsEc2ApiException exception) when (exception.IsThrottling && attempt < retries)
            { await Task.Delay(TimeSpan.FromMilliseconds(50 * (1 << attempt)), ct); }
        }
    }

    private async Task<T> WithPermitAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await _requests.WaitAsync(ct);
        try { return await action(ct); }
        finally { _requests.Release(); }
    }

    private static SnapshotVolumeAcknowledgement MapAcknowledgement(AwsSnapshotRecord record) =>
        new(record.VolumeId, record.SnapshotId, ParseStatus(record.State));

    private SnapshotCreateAcknowledgement CreateAcknowledgement(SnapshotPrepareResult prepared,
        IReadOnlyList<SnapshotVolumeAcknowledgement> snapshots, string providerRequestId) =>
        new(ProviderName, providerRequestId, prepared.RequestToken, prepared.InputHash, prepared.Request.ProfileId,
            prepared.Request.Node.ClusterId, prepared.Request.RunId, prepared.Request.RequestId,
            prepared.Request.Node.CitusGroupId, prepared.Request.Node.NodeId, prepared.Request.ConsistencyGroupId,
            prepared.Request.Node.ProviderInstanceId, prepared.Region, prepared.OwnerAccountId,
            timeProvider.GetUtcNow(), snapshots);

    private static IReadOnlyDictionary<string, string> RequiredTags(SnapshotPrepareRequest request, string token,
        string inputHash) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ManagedByTag] = ManagedByValue,
            [RequestTokenTag] = token,
            [InputHashTag] = inputHash,
            ["citus-manager/profile-id"] = request.ProfileId.ToString("D"),
            ["citus-manager/cluster-id"] = request.Node.ClusterId.ToString("D"),
            ["citus-manager/run-id"] = request.RunId.ToString("D"),
            ["citus-manager/request-id"] = request.RequestId.ToString("D"),
            ["citus-manager/group-id"] = request.Node.CitusGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["citus-manager/node-id"] = request.Node.NodeId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["citus-manager/consistency-group-id"] = request.ConsistencyGroupId,
            ["citus-manager/instance-id"] = request.Node.ProviderInstanceId
        };


    private static SnapshotSetStatus ParseStatus(string state) => state.ToLowerInvariant() switch
    {
        "pending" => SnapshotSetStatus.Pending,
        "completed" => SnapshotSetStatus.Completed,
        "error" => SnapshotSetStatus.Error,
        _ => throw new InvalidOperationException("AWS returned an unknown snapshot status.")
    };

    private static bool Equivalent(SnapshotPrepareResult left, SnapshotPrepareResult right) =>
        left == right || (left.Provider == right.Provider && left.Region == right.Region &&
            left.OwnerAccountId == right.OwnerAccountId && left.RequestToken == right.RequestToken &&
            left.InputHash == right.InputHash && left.ExcludeBootVolume == right.ExcludeBootVolume &&
            left.ExcludedDataVolumeIds.SequenceEqual(right.ExcludedDataVolumeIds, StringComparer.Ordinal) &&
            left.RequiredVolumes.Select(x => (x.VolumeId, x.DeviceName, x.IsRoot,
                    Roles: string.Join(',', x.Roles.Order()), Tablespaces: string.Join(',', x.Tablespaces.OrderBy(t => t.Oid)
                        .Select(t => $"{t.Oid}:{t.LocationHash.ToLowerInvariant()}"))))
                .SequenceEqual(right.RequiredVolumes.Select(x => (x.VolumeId, x.DeviceName, x.IsRoot,
                    Roles: string.Join(',', x.Roles.Order()), Tablespaces: string.Join(',', x.Tablespaces.OrderBy(t => t.Oid)
                        .Select(t => $"{t.Oid}:{t.LocationHash.ToLowerInvariant()}"))))));

    private static bool Allowed(IEnumerable<string> allowed, string value) =>
        allowed.Any(x => string.Equals(x, value, StringComparison.Ordinal));

    private static int ValidateParallel(int value) => value is >= 1 and <= 16
        ? value : throw new InvalidOperationException("AWS EBS MaxParallelRequests must be between 1 and 16.");
}

public static class AwsEbsSnapshotServiceCollectionExtensions
{
    public static IServiceCollection AddAwsEbsSnapshotProvider(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AwsEbsSnapshotOptions>(configuration.GetSection(AwsEbsSnapshotOptions.SectionName));
        services.AddSingleton<IAwsEc2SnapshotApi, AwsEc2SnapshotApi>();
        services.AddSingleton<IAwsEc2SnapshotRestoreApi, AwsEc2SnapshotRestoreApi>();
        services.AddSingleton<ISnapshotProvider, AwsEbsSnapshotProvider>();
        services.AddSingleton<ISnapshotRestoreProvider, AwsEbsSnapshotRestoreProvider>();
        services.AddSingleton<ISnapshotTargetProfileSource>(sp =>
            (AwsEbsSnapshotProvider)sp.GetServices<ISnapshotProvider>().Single(x => x is AwsEbsSnapshotProvider));
        services.AddSingleton<ISnapshotProviderFactory, SnapshotProviderFactory>();
        services.AddSingleton<ISnapshotRestoreProviderFactory, SnapshotRestoreProviderFactory>();
        services.AddSingleton<ISnapshotTargetProfileSourceFactory, SnapshotTargetProfileSourceFactory>();
        return services;
    }
}
