using Amazon.EC2;
using Amazon.EC2.Model;
using Microsoft.Extensions.Options;

namespace CitusManager.Services.Snapshots;

public sealed record AwsRestoreTarget(string InstanceId, string OwnerAccountId, string AvailabilityZone);
public sealed record AwsRestoreVolume(string VolumeId, string SnapshotId, string AvailabilityZone, string State,
    IReadOnlyDictionary<string, string> Tags, IReadOnlyList<SnapshotAttachment> Attachments);

public interface IAwsEc2SnapshotRestoreApi
{
    Task<AwsRestoreTarget?> DescribeTargetAsync(string instanceId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AwsRestoreVolume>> FindVolumesByInputHashAsync(string inputHash, CancellationToken cancellationToken);
    Task<AwsRestoreVolume?> DescribeVolumeAsync(string volumeId, CancellationToken cancellationToken);
    Task<AwsRestoreVolume> CreateVolumeAsync(string snapshotId, string availabilityZone, string clientToken,
        IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken);
    Task<SnapshotAttachment> AttachVolumeAsync(string volumeId, string instanceId, string deviceName,
        CancellationToken cancellationToken);
    Task DetachVolumeAsync(string volumeId, string instanceId, string deviceName, CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException("AWS detach API is not installed."));
    Task DeleteVolumeAsync(string volumeId, CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException("AWS delete API is not installed."));
}

public sealed class AwsEc2SnapshotRestoreApi : IAwsEc2SnapshotRestoreApi, IDisposable
{
    private readonly AwsEbsSnapshotOptions options;
    private readonly Lazy<IAmazonEC2> client;
    public AwsEc2SnapshotRestoreApi(IOptions<AwsEbsSnapshotOptions> configured)
    {
        options = configured.Value;
        client = new(() => AwsEc2SnapshotApi.CreateClient(configured.Value), LazyThreadSafetyMode.ExecutionAndPublication);
    }
    internal AwsEc2SnapshotRestoreApi(IAmazonEC2 value, IOptions<AwsEbsSnapshotOptions> configured)
    { options = configured.Value; client = new(() => value); }

    public async Task<AwsRestoreTarget?> DescribeTargetAsync(string instanceId, CancellationToken ct)
    {
        try
        {
            var response = await client.Value.DescribeInstancesAsync(new() { InstanceIds = [instanceId] }, ct);
            var rows = response.Reservations.SelectMany(r => r.Instances.Select(i => (r.OwnerId, Instance: i)))
                .Where(x => x.Instance.InstanceId == instanceId).ToArray();
            if (rows.Length == 0) return null;
            if (rows.Length != 1) throw new AwsEc2ApiException("EC2 returned duplicate target instance identities.", false);
            return new(instanceId, rows[0].OwnerId ?? string.Empty, rows[0].Instance.Placement?.AvailabilityZone ?? string.Empty);
        }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    public async Task<IReadOnlyList<AwsRestoreVolume>> FindVolumesByInputHashAsync(string inputHash, CancellationToken ct)
    {
        try
        {
            var response = await client.Value.DescribeVolumesAsync(new DescribeVolumesRequest
            {
                Filters = [new Filter("tag:citus-manager:restore-input-hash", [inputHash])],
                MaxResults = 100
            }, ct);
            if (!string.IsNullOrEmpty(response.NextToken))
                throw new AwsEc2ApiException("EC2 restore volume lookup exceeded its bounded result set.", false);
            return response.Volumes.Select(Map).ToArray();
        }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    public async Task<AwsRestoreVolume?> DescribeVolumeAsync(string volumeId, CancellationToken ct)
    {
        try
        {
            var response = await client.Value.DescribeVolumesAsync(new() { VolumeIds = [volumeId] }, ct);
            var rows = response.Volumes.Where(x => x.VolumeId == volumeId).ToArray();
            if (rows.Length == 0) return null;
            if (rows.Length != 1) throw new AwsEc2ApiException("EC2 returned duplicate restore volume identities.", false);
            return Map(rows[0]);
        }
        catch (AmazonEC2Exception ex) when (ex.ErrorCode is "InvalidVolume.NotFound") { return null; }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    public async Task<AwsRestoreVolume> CreateVolumeAsync(string snapshotId, string az, string token,
        IReadOnlyDictionary<string, string> tags, CancellationToken ct)
    {
        try
        {
            var response = await client.Value.CreateVolumeAsync(new CreateVolumeRequest
            {
                SnapshotId = snapshotId,
                AvailabilityZone = az,
                ClientToken = token,
                TagSpecifications = [new TagSpecification { ResourceType = ResourceType.Volume,
                    Tags = tags.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new Tag(x.Key, x.Value)).ToList() }]
            }, ct);
            return Map(response.Volume);
        }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    public async Task<SnapshotAttachment> AttachVolumeAsync(string volumeId, string instanceId, string device, CancellationToken ct)
    {
        try
        {
            var value = await client.Value.AttachVolumeAsync(new AttachVolumeRequest
            { VolumeId = volumeId, InstanceId = instanceId, Device = device }, ct);
            var attachment = value.Attachment;
            return new(attachment.VolumeId, attachment.InstanceId, attachment.Device, attachment.State?.Value ?? string.Empty);
        }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    public async Task DetachVolumeAsync(string volumeId, string instanceId, string deviceName, CancellationToken ct)
    {
        try { await client.Value.DetachVolumeAsync(new() { VolumeId = volumeId, InstanceId = instanceId, Device = deviceName, Force = false }, ct); }
        catch (AmazonEC2Exception ex) when (ex.ErrorCode is "InvalidAttachment.NotFound" or "InvalidVolume.NotFound") { }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    public async Task DeleteVolumeAsync(string volumeId, CancellationToken ct)
    {
        try { await client.Value.DeleteVolumeAsync(new() { VolumeId = volumeId }, ct); }
        catch (AmazonEC2Exception ex) when (ex.ErrorCode == "InvalidVolume.NotFound") { }
        catch (AmazonEC2Exception ex) { throw AwsEc2SnapshotApi.Convert(ex); }
    }

    private static AwsRestoreVolume Map(Volume value) => new(value.VolumeId ?? string.Empty,
        value.SnapshotId ?? string.Empty, value.AvailabilityZone ?? string.Empty, value.State?.Value ?? string.Empty,
        (value.Tags ?? []).Where(x => x.Key is not null).ToDictionary(x => x.Key, x => x.Value ?? string.Empty, StringComparer.Ordinal),
        (value.Attachments ?? []).Select(x => new SnapshotAttachment(x.VolumeId ?? value.VolumeId ?? string.Empty,
            x.InstanceId ?? string.Empty, x.Device ?? string.Empty, x.State?.Value ?? string.Empty)).ToArray());
    public void Dispose() { if (client.IsValueCreated) client.Value.Dispose(); }
}

public sealed class AwsEbsSnapshotRestoreProvider(
    IAwsEc2SnapshotRestoreApi api, IOptions<AwsEbsSnapshotOptions> configured) : ISnapshotRestoreProvider
{
    private readonly AwsEbsSnapshotOptions options = configured.Value;
    public string Provider => "AwsEbs";
    public int MaxParallelRequests => Math.Clamp(options.MaxParallelRequests, 1, 50);

    public async Task<SnapshotCloneVolume?> FindCloneAsync(SnapshotCloneRequest request, CancellationToken ct)
    {
        ValidateRequest(request);
        var rows = await ReadAsync(token => api.FindVolumesByInputHashAsync(request.InputHash, token), ct);
        if (rows.Count == 0) return null;
        if (rows.Count != 1) throw new InvalidOperationException("AWS restore clone identity is ambiguous.");
        return Validate(request, rows[0]);
    }

    public async Task<SnapshotCloneVolume> CreateCloneAsync(SnapshotCloneRequest request, CancellationToken ct)
    {
        ValidateRequest(request);
        var tags = Tags(request);
        var value = await api.CreateVolumeAsync(request.SnapshotId, request.AvailabilityZone,
            request.ClientToken, tags, ct);
        return Validate(request, value);
    }

    public async Task<SnapshotCloneVolume> GetCloneAsync(SnapshotCloneRequest request, string volumeId, CancellationToken ct)
    {
        ValidateRequest(request);
        var attempts = Math.Clamp(options.RestorePollAttempts, 1, 600);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var value = await ReadAsync(token => api.DescribeVolumeAsync(volumeId, token), ct)
                ?? throw new InvalidOperationException("The exact AWS restore clone is absent.");
            var validated = Validate(request, value);
            if (validated.State is "available" or "in-use") return validated;
            if (validated.State is "error" or "deleting" or "deleted")
                throw new InvalidOperationException("The exact AWS restore clone entered a terminal provider state.");
            if (attempt + 1 < attempts) await Task.Delay(PollDelay, ct);
        }
        throw new TimeoutException("The exact AWS restore clone did not become ready within the bounded wait.");
    }

    public async Task<SnapshotAttachment?> GetAttachmentAsync(string volumeId, CancellationToken ct)
    {
        var value = await ReadAsync(token => api.DescribeVolumeAsync(volumeId, token), ct)
            ?? throw new InvalidOperationException("The exact AWS restore clone is absent.");
        if (value.Attachments.Count > 1) throw new InvalidOperationException("AWS restore clone has foreign attachments.");
        return value.Attachments.SingleOrDefault();
    }

    public async Task<SnapshotAttachment> AttachAsync(SnapshotCloneRequest request, string volumeId, CancellationToken ct)
    {
        ValidateRequest(request);
        var target = await ReadAsync(token => api.DescribeTargetAsync(request.TargetInstanceId, token), ct)
            ?? throw new InvalidOperationException("The exact AWS restore target is absent.");
        if (target.OwnerAccountId != request.ProviderAccountId || target.AvailabilityZone != request.AvailabilityZone)
            throw new InvalidOperationException("AWS restore target owner or availability zone differs from the immutable plan.");
        try { _ = await api.AttachVolumeAsync(volumeId, request.TargetInstanceId, request.TargetDeviceName, ct); }
        catch (AwsEc2ApiException)
        {
            // AttachVolume has no client token. The durable caller fenced the attempt; exact readback below
            // is the only safe adoption path for an uncertain response.
        }
        var attempts = Math.Clamp(options.RestorePollAttempts, 1, 600);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var attachment = await GetAttachmentAsync(volumeId, ct);
            if (attachment is not null && attachment.InstanceId == request.TargetInstanceId &&
                attachment.DeviceName == request.TargetDeviceName && attachment.State == "attached") return attachment;
            if (attachment is not null && (attachment.InstanceId != request.TargetInstanceId ||
                attachment.DeviceName != request.TargetDeviceName || attachment.State is "detaching" or "busy"))
                throw new InvalidOperationException("AWS restore clone has a foreign or unsafe attachment.");
            if (attempt + 1 < attempts) await Task.Delay(PollDelay, ct);
        }
        throw new TimeoutException("The exact AWS restore attachment did not become ready within the bounded wait.");
    }

    public async Task<bool> CleanupCloneAsync(SnapshotCloneRequest request, string? volumeId, CancellationToken ct)
    {
        ValidateRequest(request);
        var value = volumeId is null ? null : await ReadAsync(token => api.DescribeVolumeAsync(volumeId, token), ct);
        if (value is null)
        {
            var matches = await ReadAsync(token => api.FindVolumesByInputHashAsync(request.InputHash, token), ct);
            if (matches.Count == 0) return true;
            if (matches.Count != 1) throw new InvalidOperationException("AWS restore clone cleanup identity is ambiguous.");
            value = matches[0];
        }
        _ = Validate(request, value); // ownership/account/region/source/input tags + exact attachment binding
        if (value.Attachments.SingleOrDefault() is { } attachment)
            await api.DetachVolumeAsync(value.VolumeId, request.TargetInstanceId, request.TargetDeviceName, ct);
        var attempts = Math.Clamp(options.RestorePollAttempts, 1, 600);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            value = await ReadAsync(token => api.DescribeVolumeAsync(value.VolumeId, token), ct);
            if (value is null) return true;
            _ = Validate(request, value);
            if (value.Attachments.Count == 0) break;
            if (attempt + 1 == attempts) throw new TimeoutException("AWS restore clone did not detach within the bounded wait.");
            await Task.Delay(PollDelay, ct);
        }
        await api.DeleteVolumeAsync(value.VolumeId, ct);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (await ReadAsync(token => api.DescribeVolumeAsync(value.VolumeId, token), ct) is null) return true;
            if (attempt + 1 < attempts) await Task.Delay(PollDelay, ct);
        }
        throw new TimeoutException("AWS restore clone absence was not confirmed within the bounded wait.");
    }

    private void ValidateRequest(SnapshotCloneRequest request)
    {
        if (!options.Enabled || options.Region != request.ProviderRegion || options.ExpectedOwnerAccountId != request.ProviderAccountId ||
            !options.AllowedProfileIds.Contains(request.ProviderProfileId.ToString("D"), StringComparer.OrdinalIgnoreCase) ||
            !options.AllowedInstanceIds.Contains(request.TargetInstanceId, StringComparer.Ordinal) ||
            request.ClientToken.Length > 64 || request.InputHash.Length != 64)
            throw new InvalidOperationException("AWS snapshot restore request is outside the configured allow-list.");
    }

    private static SnapshotCloneVolume Validate(SnapshotCloneRequest request, AwsRestoreVolume value)
    {
        var tags = Tags(request);
        if (value.SnapshotId != request.SnapshotId || value.AvailabilityZone != request.AvailabilityZone ||
            tags.Any(x => !value.Tags.TryGetValue(x.Key, out var actual) || actual != x.Value) ||
            value.Attachments.Any(x => x.InstanceId != request.TargetInstanceId || x.DeviceName != request.TargetDeviceName))
            throw new InvalidOperationException("AWS restore volume is foreign or differs from the immutable plan.");
        return new(value.VolumeId, value.SnapshotId, value.AvailabilityZone, value.State, value.Tags);
    }

    internal static IReadOnlyDictionary<string, string> Tags(SnapshotCloneRequest request) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["citus-manager:managed"] = "true",
            ["citus-manager:restore-run-id"] = request.RestoreRunId.ToString("D"),
            ["citus-manager:source-cluster-id"] = request.SourceClusterId.ToString("D"),
            ["citus-manager:target-cluster-id"] = request.TargetClusterId.ToString("D"),
            ["citus-manager:restore-input-hash"] = request.InputHash,
            ["citus-manager:source-snapshot-id"] = request.SnapshotId,
            ["citus-manager:citus-group-id"] = request.CitusGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

    private async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var attempts = Math.Clamp(options.ReadThrottleRetries + 1, 1, 10);
        for (var attempt = 0; ; attempt++)
        {
            try { return await operation(ct); }
            catch (AwsEc2ApiException ex) when (ex.IsThrottling && attempt + 1 < attempts)
            { await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, 50 * (1 << attempt))), ct); }
        }
    }

    private TimeSpan PollDelay => TimeSpan.FromMilliseconds(Math.Clamp(options.RestorePollDelayMilliseconds, 50, 30_000));
}
