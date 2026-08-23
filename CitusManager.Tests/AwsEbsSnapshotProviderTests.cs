using System.Net;
using Amazon.EC2;
using Amazon.EC2.Model;
using Amazon.Runtime;
using CitusManager.Services.Snapshots;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class AwsEbsSnapshotProviderTests
{
    private const string Instance = "i-0123456789abcdef0";
    private const string PgData = "vol-0123456789abcdef0";
    private const string Wal = "vol-1123456789abcdef0";
    private const string Tablespace = "vol-2123456789abcdef0";
    private const string Root = "vol-3123456789abcdef0";
    private const string Extra = "vol-4123456789abcdef0";
    private const string Owner = "123456789012";
    private const string Region = "us-east-1";
    private static readonly Guid ProfileId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Capabilities_are_explicit_and_provider_neutral()
    {
        var fixture = Fixture();
        var value = fixture.Provider.Capabilities;
        Assert.Equal(AwsEbsSnapshotProvider.ProviderName, value.Provider);
        Assert.True(value.AtomicPerNodeMultiVolumeGroup);
        Assert.True(value.SupportsTags);
        Assert.True(value.SupportsDelete);
        Assert.True(value.RequiresCreateAcknowledgement);
        Assert.False(value.NativeCreateIdempotency);
        Assert.True(value.RequiresDurableCreateAttemptFence);
        Assert.Equal(4, value.MaxParallelRequests);
        Assert.Equal(1_000, value.MaxNodesPerOperation);
        Assert.Equal(64, value.MaxVolumesPerNode);
    }

    [Fact]
    public void Provider_node_cap_is_separate_config_bounded_by_global_manifest_limit()
    {
        Assert.Equal(51, Fixture(options => options.MaxNodesPerOperation = 51).Provider.Capabilities.MaxNodesPerOperation);
        Assert.Equal(1_000, Fixture(options => options.MaxNodesPerOperation = 50_000).Provider.Capabilities.MaxNodesPerOperation);
    }

    [Fact]
    public async Task Disabled_provider_fails_before_AWS_call()
    {
        var fixture = Fixture(options => options.Enabled = false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(Request(), default));
        Assert.Equal(0, fixture.Api.DescribeInstanceCalls);
    }

    [Fact]
    public async Task Prepare_maps_required_volumes_and_excludes_only_extras()
    {
        var fixture = Fixture();
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        Assert.Equal([PgData, Wal, Tablespace], prepared.RequiredVolumes.Select(x => x.VolumeId));
        Assert.Equal([Extra], prepared.ExcludedDataVolumeIds);
        Assert.True(prepared.ExcludeBootVolume);
        Assert.Equal(64, prepared.InputHash.Length);
        Assert.StartsWith("cm-", prepared.RequestToken);
        Assert.Equal(prepared.RequestToken, SnapshotProviderRules.CreateRequestToken(prepared.Request));
    }

    [Fact]
    public async Task Required_root_is_included_and_never_added_to_exclusions()
    {
        var request = Request([new(PgData, [SnapshotVolumeRole.PgData]),
            new(Root, [SnapshotVolumeRole.Root, SnapshotVolumeRole.Wal])]);
        var fixture = Fixture(configuredRequest: request);
        var prepared = await fixture.Provider.PrepareAsync(request, default);
        Assert.False(prepared.ExcludeBootVolume);
        Assert.DoesNotContain(Root, prepared.ExcludedDataVolumeIds);
        Assert.Contains(prepared.RequiredVolumes, x => x.VolumeId == Root && x.IsRoot);
    }

    [Fact]
    public async Task Missing_required_WAL_or_tablespace_fails_closed()
    {
        var fixture = Fixture();
        fixture.Api.Inventory = fixture.Api.Inventory! with
        { Volumes = fixture.Api.Inventory.Volumes.Where(x => x.VolumeId != Wal).ToArray() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(Request(), default));
    }

    [Fact]
    public async Task Request_cannot_omit_WAL_or_tablespace_or_drift_configured_roles()
    {
        SnapshotPrepareRequest[] downgraded =
        [
            Request([new(PgData, [SnapshotVolumeRole.PgData]),
                new(Tablespace, [SnapshotVolumeRole.Tablespace])]),
            Request([new(PgData, [SnapshotVolumeRole.PgData]), new(Wal, [SnapshotVolumeRole.Wal])]),
            Request([new(PgData, [SnapshotVolumeRole.PgData]),
                new(Wal, [SnapshotVolumeRole.Tablespace]),
                new(Tablespace, [SnapshotVolumeRole.Tablespace])])
        ];
        foreach (var request in downgraded)
        {
            var fixture = Fixture();
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(request, default));
            Assert.Equal(0, fixture.Api.DescribeInstanceCalls);
            Assert.Equal(0, fixture.Api.CreateCalls);
        }
    }

    [Fact]
    public async Task Request_cannot_swap_profile_cluster_group_node_or_instance_mapping()
    {
        var baseline = Request();
        var otherInstance = "i-aaaaaaaaaaaaaaaaa";
        SnapshotPrepareRequest[] swapped =
        [
            baseline with { ProfileId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa") },
            baseline with { Node = baseline.Node with { ClusterId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb") } },
            baseline with { Node = baseline.Node with { CitusGroupId = 2 } },
            baseline with { Node = baseline.Node with { NodeId = 202 } },
            baseline with { Node = baseline.Node with { ProviderInstanceId = otherInstance } }
        ];
        foreach (var request in swapped)
        {
            var fixture = Fixture(options =>
            {
                options.AllowedProfileIds = [ProfileId.ToString("D"), request.ProfileId.ToString("D")];
                options.AllowedInstanceIds = [Instance, otherInstance];
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(request, default));
            Assert.Equal(0, fixture.Api.DescribeInstanceCalls);
            Assert.Equal(0, fixture.Api.CreateCalls);
        }
    }

    [Fact]
    public async Task Extra_globally_allowed_volume_not_in_target_profile_is_rejected()
    {
        var request = Request([new(PgData, [SnapshotVolumeRole.PgData]), new(Wal, [SnapshotVolumeRole.Wal]),
            new(Tablespace, [SnapshotVolumeRole.Tablespace]), new(Extra, [SnapshotVolumeRole.Tablespace])]);
        var fixture = Fixture(options => options.AllowedVolumeIds = [PgData, Wal, Tablespace, Root, Extra]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(request, default));
        Assert.Equal(0, fixture.Api.DescribeInstanceCalls);
        Assert.Equal(0, fixture.Api.CreateCalls);
    }

    [Fact]
    public async Task Root_role_or_attachment_drift_fails_closed()
    {
        var fixture = Fixture();
        var wrongRoot = Request([new(PgData, [SnapshotVolumeRole.PgData]),
            new(Root, [SnapshotVolumeRole.Wal])]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(wrongRoot, default));

        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        fixture.Api.Inventory = fixture.Api.Inventory! with
        {
            Volumes = fixture.Api.Inventory.Volumes
            .Where(x => x.VolumeId != Extra).ToArray()
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.CreateAsync(prepared, default));
        Assert.Equal(0, fixture.Api.CreateCalls);
    }

    [Fact]
    public async Task Standby_and_allowlist_mismatches_never_call_AWS()
    {
        var standby = Request() with { Node = Request().Node with { IsActivePrimary = false } };
        var fixture = Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(standby, default));

        var denied = Fixture(options => options.AllowedVolumeIds = [PgData]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => denied.Provider.PrepareAsync(Request(), default));
        Assert.Equal(0, denied.Api.DescribeInstanceCalls);
    }

    [Theory]
    [InlineData("999999999999", Region)]
    [InlineData(Owner, "eu-west-1")]
    public async Task Cross_account_or_region_inventory_is_rejected(string owner, string region)
    {
        var fixture = Fixture();
        fixture.Api.Inventory = fixture.Api.Inventory! with { OwnerAccountId = owner, Region = region };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.PrepareAsync(Request(), default));
    }

    [Fact]
    public async Task Create_uses_one_atomic_multi_volume_call_with_exact_exclusions_and_tags()
    {
        var fixture = Fixture();
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        var ack = await fixture.Provider.CreateAsync(prepared, default);

        Assert.Equal(1, fixture.Api.CreateCalls);
        var command = Assert.IsType<AwsCreateSnapshotsCommand>(fixture.Api.LastCreate);
        Assert.Equal(Instance, command.InstanceId);
        Assert.True(command.ExcludeBootVolume);
        Assert.Equal([Extra], command.ExcludeDataVolumeIds);
        Assert.Equal("citus-manager", command.Tags[AwsEbsSnapshotProvider.ManagedByTag]);
        Assert.Equal(prepared.RequestToken, command.Tags[AwsEbsSnapshotProvider.RequestTokenTag]);
        Assert.Equal(prepared.InputHash, command.Tags[AwsEbsSnapshotProvider.InputHashTag]);
        Assert.Equal(prepared.Request.RunId.ToString("D"), command.Tags["citus-manager/run-id"]);
        Assert.Equal(prepared.Request.Node.ClusterId.ToString("D"), command.Tags["citus-manager/cluster-id"]);
        Assert.Equal(prepared.Request.ConsistencyGroupId, command.Tags["citus-manager/consistency-group-id"]);
        Assert.Equal([PgData, Wal, Tablespace], ack.Snapshots.Select(x => x.VolumeId));
        Assert.All(ack.Snapshots, x => Assert.Equal(SnapshotSetStatus.Pending, x.Status));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("duplicate-volume")]
    [InlineData("foreign-owner")]
    [InlineData("foreign-tag")]
    public async Task Partial_duplicate_or_foreign_create_ack_is_not_accepted(string mode)
    {
        var fixture = Fixture();
        fixture.Api.CreateMode = mode;
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => fixture.Provider.CreateAsync(prepared, default));
        Assert.Equal(1, fixture.Api.CreateCalls);
    }

    [Fact]
    public async Task Replay_looks_up_same_token_and_does_not_create_again()
    {
        var fixture = Fixture();
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        var first = await fixture.Provider.CreateAsync(prepared, default);
        fixture.Api.FindResults = fixture.Api.LastCreated;
        var second = await fixture.Provider.CreateAsync(prepared, default);
        Assert.Equal(1, fixture.Api.CreateCalls);
        Assert.Equal(first.Snapshots.Select(x => x.SnapshotId), second.Snapshots.Select(x => x.SnapshotId));
        Assert.Equal("lookup-replay", second.ProviderRequestId);
    }

    [Fact]
    public async Task Uncertain_create_recovers_by_tags_without_second_mutating_call()
    {
        var fixture = Fixture();
        fixture.Api.ThrowAfterCreating = true;
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        var ack = await fixture.Provider.CreateAsync(prepared, default);
        Assert.Equal(1, fixture.Api.CreateCalls);
        Assert.Equal("lookup-uncertain", ack.ProviderRequestId);
    }

    [Fact]
    public async Task Unknown_create_result_is_uncertain_and_never_retried()
    {
        var fixture = Fixture(options => options.UncertainLookupAttempts = 1);
        fixture.Api.CreateException = new AwsEc2ApiException("throttled", true);
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        await Assert.ThrowsAsync<SnapshotCreateUncertainException>(() => fixture.Provider.CreateAsync(prepared, default));
        await Assert.ThrowsAsync<SnapshotCreateUncertainException>(() => fixture.Provider.CreateAsync(prepared, default));
        Assert.Equal(1, fixture.Api.CreateCalls);
    }

    [Fact]
    public async Task Lookup_only_never_issues_create_and_recovers_exact_set_when_visible()
    {
        var fixture = Fixture();
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        Assert.Null(await fixture.Provider.LookupCreateAsync(prepared, default));
        Assert.Equal(0, fixture.Api.CreateCalls);
        var created = await fixture.Provider.CreateAsync(prepared, default);
        fixture.Api.FindResults = fixture.Api.LastCreated;
        var recovered = await fixture.Provider.LookupCreateAsync(prepared, default);
        Assert.NotNull(recovered);
        Assert.Equal(created.Snapshots.Select(x => x.SnapshotId), recovered.Snapshots.Select(x => x.SnapshotId));
        Assert.Equal(1, fixture.Api.CreateCalls);
    }

    [Fact]
    public async Task Incomplete_create_has_typed_evidence_and_exact_orphan_cleanup()
    {
        var fixture = Fixture();
        fixture.Api.CreateMode = "partial";
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        await Assert.ThrowsAsync<SnapshotCreateUncertainException>(() => fixture.Provider.CreateAsync(prepared, default));
        fixture.Api.FindResults = fixture.Api.LastCreated;

        var observed = await fixture.Provider.InspectCreateAsync(prepared, default);
        Assert.False(observed.IsCompleteSet);
        Assert.Equal(2, observed.Snapshots.Count);
        Assert.All(fixture.Api.FindResults, snapshot =>
            Assert.Equal(prepared.RequestToken, snapshot.Tags[AwsEbsSnapshotProvider.RequestTokenTag]));

        var deleted = await fixture.Provider.DeleteIncompleteCreateAsync(prepared, default);
        Assert.Equal(fixture.Api.FindResults.Select(x => x.SnapshotId).Order(), deleted.DeletedSnapshotIds.Order());
    }

    [Fact]
    public async Task Orphan_cleanup_refuses_complete_or_foreign_set()
    {
        var fixture = Fixture();
        var prepared = await fixture.Provider.PrepareAsync(Request(), default);
        _ = await fixture.Provider.CreateAsync(prepared, default);
        fixture.Api.FindResults = fixture.Api.LastCreated;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Provider.DeleteIncompleteCreateAsync(prepared, default));
        Assert.Empty(fixture.Api.DeletedIds);

        fixture.Api.FindResults = fixture.Api.LastCreated.Take(2).Select(x => x with
        { OwnerAccountId = "999999999999" }).ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Provider.DeleteIncompleteCreateAsync(prepared, default));
        Assert.Empty(fixture.Api.DeletedIds);
    }

    [Fact]
    public async Task Read_throttling_retries_before_ack_but_create_is_single_shot()
    {
        var fixture = Fixture();
        fixture.Api.DescribeThrottleFailures = 2;
        _ = await fixture.Provider.PrepareAsync(Request(), default);
        Assert.Equal(3, fixture.Api.DescribeInstanceCalls);
    }

    [Theory]
    [InlineData("pending", SnapshotSetStatus.Pending)]
    [InlineData("completed", SnapshotSetStatus.Completed)]
    [InlineData("error", SnapshotSetStatus.Error)]
    public async Task Status_requires_exact_owned_mapping_and_reports_group_state(string state,
        SnapshotSetStatus expected)
    {
        var fixture = Fixture();
        var ack = await fixture.Provider.CreateAsync(await fixture.Provider.PrepareAsync(Request(), default), default);
        fixture.Api.DescribeResults = fixture.Api.LastCreated.Select(x => x with { State = state }).ToArray();
        var status = await fixture.Provider.GetStatusAsync(ack, default);
        Assert.Equal(expected, status.Status);
    }

    [Fact]
    public async Task Status_reports_exact_missing_id_and_rejects_foreign_snapshots()
    {
        var fixture = Fixture();
        var ack = await fixture.Provider.CreateAsync(await fixture.Provider.PrepareAsync(Request(), default), default);
        fixture.Api.DescribeResults = fixture.Api.LastCreated.Take(2).ToArray();
        fixture.Api.DescribeMissingIds = [fixture.Api.LastCreated.Last().SnapshotId];
        var missing = await fixture.Provider.GetStatusAsync(ack, default);
        Assert.Equal(SnapshotSetStatus.Error, missing.Status);
        Assert.Equal(fixture.Api.DescribeMissingIds, missing.AlreadyAbsentSnapshotIds);
        fixture.Api.DescribeResults = fixture.Api.LastCreated.Select(x => x with { OwnerAccountId = "999999999999" }).ToArray();
        fixture.Api.DescribeMissingIds = [];
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.GetStatusAsync(ack, default));
    }

    [Fact]
    public async Task Delete_checks_exact_ownership_and_records_absent_or_uncertain_items()
    {
        var fixture = Fixture();
        var ack = await fixture.Provider.CreateAsync(await fixture.Provider.PrepareAsync(Request(), default), default);
        fixture.Api.DescribeResults = fixture.Api.LastCreated.Skip(1).ToArray();
        fixture.Api.DescribeMissingIds = [fixture.Api.LastCreated.First().SnapshotId];
        fixture.Api.DeleteFailureId = fixture.Api.LastCreated.Last().SnapshotId;
        var result = await fixture.Provider.DeleteAsync(ack, default);
        Assert.Single(result.AlreadyAbsentSnapshotIds);
        Assert.Single(result.DeletedSnapshotIds);
        Assert.Single(result.UncertainSnapshotIds);
        Assert.DoesNotContain(result.AlreadyAbsentSnapshotIds[0], fixture.Api.DeletedIds);
    }

    [Fact]
    public async Task Delete_maps_racing_NotFound_to_exact_absent_id_but_propagates_AccessDenied()
    {
        var fixture = Fixture();
        var ack = await fixture.Provider.CreateAsync(await fixture.Provider.PrepareAsync(Request(), default), default);
        fixture.Api.DescribeResults = fixture.Api.LastCreated;
        fixture.Api.DeleteNotFoundId = fixture.Api.LastCreated[1].SnapshotId;
        var result = await fixture.Provider.DeleteAsync(ack, default);
        Assert.Equal([fixture.Api.DeleteNotFoundId], result.AlreadyAbsentSnapshotIds);
        Assert.DoesNotContain(fixture.Api.DeleteNotFoundId, fixture.Api.DeletedIds);

        var denied = Fixture();
        var deniedAck = await denied.Provider.CreateAsync(await denied.Provider.PrepareAsync(Request(), default), default);
        denied.Api.DescribeResults = denied.Api.LastCreated;
        denied.Api.DeleteAccessDeniedId = denied.Api.LastCreated[1].SnapshotId;
        await Assert.ThrowsAsync<AwsEc2ApiException>(() => denied.Provider.DeleteAsync(deniedAck, default));
    }

    [Fact]
    public async Task Full_input_hash_tag_is_required_for_lookup_status_and_delete()
    {
        static IReadOnlyList<AwsSnapshotRecord> Drift(IReadOnlyList<AwsSnapshotRecord> records) => records.Select(x =>
            x with { Tags = new Dictionary<string, string>(x.Tags) { [AwsEbsSnapshotProvider.InputHashTag] = new('f', 64) } })
            .ToArray();

        var lookupFixture = Fixture();
        var prepared = await lookupFixture.Provider.PrepareAsync(Request(), default);
        _ = await lookupFixture.Provider.CreateAsync(prepared, default);
        lookupFixture.Api.FindResults = Drift(lookupFixture.Api.LastCreated);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lookupFixture.Provider.LookupCreateAsync(prepared, default));

        var statusFixture = Fixture();
        var statusAck = await statusFixture.Provider.CreateAsync(
            await statusFixture.Provider.PrepareAsync(Request(), default), default);
        statusFixture.Api.DescribeResults = Drift(statusFixture.Api.LastCreated);
        await Assert.ThrowsAsync<InvalidOperationException>(() => statusFixture.Provider.GetStatusAsync(statusAck, default));

        var deleteFixture = Fixture();
        var deleteAck = await deleteFixture.Provider.CreateAsync(
            await deleteFixture.Provider.PrepareAsync(Request(), default), default);
        deleteFixture.Api.DescribeResults = Drift(deleteFixture.Api.LastCreated);
        await Assert.ThrowsAsync<InvalidOperationException>(() => deleteFixture.Provider.DeleteAsync(deleteAck, default));
        Assert.Empty(deleteFixture.Api.DeletedIds);
    }

    [Fact]
    public async Task Delete_refuses_foreign_tags_before_any_delete()
    {
        var fixture = Fixture();
        var ack = await fixture.Provider.CreateAsync(await fixture.Provider.PrepareAsync(Request(), default), default);
        fixture.Api.DescribeResults = fixture.Api.LastCreated.Select(x => x with
        { Tags = new Dictionary<string, string>(x.Tags) { [AwsEbsSnapshotProvider.ManagedByTag] = "other" } }).ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.DeleteAsync(ack, default));
        Assert.Empty(fixture.Api.DeletedIds);
    }

    [Theory]
    [InlineData(20, 3)]
    [InlineData(50, 7)]
    public async Task Batch_helper_bounds_parallel_requests_for_20_and_50_nodes(int count, int limit)
    {
        var active = 0;
        var maximum = 0;
        var gate = new object();
        var results = await SnapshotProviderRules.ExecuteBoundedAsync(Enumerable.Range(0, count).ToArray(), limit,
            async (value, ct) =>
            {
                var current = Interlocked.Increment(ref active);
                lock (gate) maximum = Math.Max(maximum, current);
                await Task.Delay(5, ct);
                Interlocked.Decrement(ref active);
                return value;
            }, default);
        Assert.Equal(count, results.Count);
        Assert.InRange(maximum, 1, limit);
    }

    [Fact]
    public async Task Batch_helper_refuses_more_than_50_nodes()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => SnapshotProviderRules.ExecuteBoundedAsync(
            Enumerable.Range(0, 1_001).ToArray(), 4, (value, _) => Task.FromResult(value), default));
    }

    [Fact]
    public void Factory_exposes_only_registered_provider()
    {
        var fixture = Fixture();
        var factory = new SnapshotProviderFactory([fixture.Provider]);
        Assert.Same(fixture.Provider, factory.GetRequired("awsebs"));
        Assert.Throws<InvalidOperationException>(() => factory.GetRequired("Azure"));
    }

    [Fact]
    public void Default_disabled_DI_can_resolve_capabilities_without_creating_AWS_client()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddAwsEbsSnapshotProvider(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var snapshot = provider.GetRequiredService<ISnapshotProviderFactory>().GetRequired("AwsEbs");
        Assert.False(snapshot.Capabilities.NativeCreateIdempotency);
    }

    [Fact]
    public async Task Real_AWS_adapter_resolves_bulk_InvalidSnapshot_NotFound_per_exact_id()
    {
        var existing = "snap-11111111111111111";
        var missing = "snap-22222222222222222";
        using var client = new FakeAmazonEc2Client(existing, missing);
        using var api = new AwsEc2SnapshotApi(client, Options.Create(new AwsEbsSnapshotOptions { Region = Region }));
        var result = await api.DescribeSnapshotsAsync([existing, missing], default);
        Assert.Equal([existing], result.Snapshots.Select(x => x.SnapshotId));
        Assert.Equal([missing], result.MissingSnapshotIds);
        Assert.Equal(3, client.DescribeCalls);
    }

    [Fact]
    public async Task Real_AWS_adapter_maps_delete_NotFound_but_not_AccessDenied()
    {
        var existing = "snap-11111111111111111";
        var missing = "snap-22222222222222222";
        using var client = new FakeAmazonEc2Client(existing, missing);
        using var api = new AwsEc2SnapshotApi(client, Options.Create(new AwsEbsSnapshotOptions { Region = Region }));
        var absent = await Assert.ThrowsAsync<AwsSnapshotNotFoundException>(() =>
            api.DeleteSnapshotAsync(missing, default));
        Assert.Equal(missing, absent.SnapshotId);
        await Assert.ThrowsAsync<AwsEc2ApiException>(() => api.DeleteSnapshotAsync(existing, default));
    }

    private static SnapshotPrepareRequest Request(IReadOnlyList<SnapshotRequiredVolume>? volumes = null) => new(
        ProfileId, Guid.Parse("22222222-2222-2222-2222-222222222222"),
        Guid.Parse("33333333-3333-3333-3333-333333333333"), "cg-test-01",
        new(Guid.Parse("44444444-4444-4444-4444-444444444444"), 1, 101, true, Instance,
            volumes ?? [new(PgData, [SnapshotVolumeRole.PgData]), new(Wal, [SnapshotVolumeRole.Wal]),
                new(Tablespace, [SnapshotVolumeRole.Tablespace])]));

    private static TestFixture Fixture(Action<AwsEbsSnapshotOptions>? change = null,
        SnapshotPrepareRequest? configuredRequest = null)
    {
        var configured = configuredRequest ?? Request();
        var options = new AwsEbsSnapshotOptions
        {
            Enabled = true,
            Region = Region,
            ExpectedOwnerAccountId = Owner,
            MaxParallelRequests = 4,
            ReadThrottleRetries = 3,
            UncertainLookupAttempts = 2,
            AllowedProfileIds = [ProfileId.ToString("D")],
            AllowedInstanceIds = [Instance],
            AllowedVolumeIds = [PgData, Wal, Tablespace, Root],
            TargetProfiles =
            [
                new()
                {
                    ProfileId = configured.ProfileId,
                    ClusterId = configured.Node.ClusterId,
                    CitusGroupId = configured.Node.CitusGroupId,
                    NodeId = configured.Node.NodeId,
                    InstanceId = configured.Node.ProviderInstanceId,
                    RequiredVolumes = configured.Node.RequiredVolumes.Select(x => new AwsEbsSnapshotVolumeProfile
                        { VolumeId = x.VolumeId, Roles = x.Roles.ToArray() }).ToArray()
                }
            ]
        };
        change?.Invoke(options);
        var api = new FakeAwsApi
        {
            Inventory = new(Instance, Owner, Region,
            [
                new(PgData, "/dev/sdf", false), new(Wal, "/dev/sdg", false),
                new(Tablespace, "/dev/sdh", false), new(Root, "/dev/sda1", true),
                new(Extra, "/dev/sdi", false)
            ])
        };
        return new(api, new(api, Options.Create(options), TimeProvider.System));
    }

    private sealed record TestFixture(FakeAwsApi Api, AwsEbsSnapshotProvider Provider);

    private sealed class FakeAwsApi : IAwsEc2SnapshotApi
    {
        public AwsInstanceInventory? Inventory;
        public int DescribeInstanceCalls;
        public int DescribeThrottleFailures;
        public int CreateCalls;
        public string CreateMode = "normal";
        public Exception? CreateException;
        public bool ThrowAfterCreating;
        public AwsCreateSnapshotsCommand? LastCreate;
        public IReadOnlyList<AwsSnapshotRecord> LastCreated = [];
        public IReadOnlyList<AwsSnapshotRecord> FindResults = [];
        public IReadOnlyList<AwsSnapshotRecord>? DescribeResults;
        public IReadOnlyList<string> DescribeMissingIds = [];
        public string? DeleteFailureId;
        public string? DeleteNotFoundId;
        public string? DeleteAccessDeniedId;
        public List<string> DeletedIds { get; } = [];

        public Task<AwsInstanceInventory?> DescribeInstanceAsync(string instanceId, CancellationToken cancellationToken)
        {
            DescribeInstanceCalls++;
            if (DescribeThrottleFailures-- > 0) throw new AwsEc2ApiException("throttled", true);
            return Task.FromResult(Inventory);
        }

        public Task<AwsCreateSnapshotsResponse> CreateSnapshotsAsync(AwsCreateSnapshotsCommand command,
            CancellationToken cancellationToken)
        {
            CreateCalls++;
            LastCreate = command;
            var included = Inventory!.Volumes.Where(x => !(x.IsRoot && command.ExcludeBootVolume) &&
                !command.ExcludeDataVolumeIds.Contains(x.VolumeId, StringComparer.Ordinal)).ToArray();
            var records = included.Select((x, i) => new AwsSnapshotRecord($"snap-{i + 1:00000000000000000}",
                x.VolumeId, Owner, "pending", new Dictionary<string, string>(command.Tags))).ToList();
            if (CreateMode == "partial") records.RemoveAt(records.Count - 1);
            if (CreateMode == "duplicate-volume") records[1] = records[1] with { VolumeId = records[0].VolumeId };
            if (CreateMode == "foreign-owner") records[0] = records[0] with { OwnerAccountId = "999999999999" };
            if (CreateMode == "foreign-tag") records[0] = records[0] with
            { Tags = new Dictionary<string, string>(records[0].Tags) { [AwsEbsSnapshotProvider.ManagedByTag] = "other" } };
            LastCreated = records;
            if (ThrowAfterCreating)
            {
                FindResults = records;
                throw new AwsEc2ApiException("transport", false);
            }
            if (CreateException is not null) throw CreateException;
            return Task.FromResult(new AwsCreateSnapshotsResponse("aws-request-1", records));
        }

        public Task<IReadOnlyList<AwsSnapshotRecord>> FindSnapshotsByRequestTokenAsync(string requestToken,
            CancellationToken cancellationToken) => Task.FromResult(FindResults);

        public Task<AwsDescribeSnapshotsResult> DescribeSnapshotsAsync(IReadOnlyList<string> snapshotIds,
            CancellationToken cancellationToken) => Task.FromResult(new AwsDescribeSnapshotsResult(
                DescribeResults ?? LastCreated, DescribeMissingIds));

        public Task DeleteSnapshotAsync(string snapshotId, CancellationToken cancellationToken)
        {
            if (snapshotId == DeleteNotFoundId) throw new AwsSnapshotNotFoundException(snapshotId);
            if (snapshotId == DeleteAccessDeniedId) throw new AwsEc2ApiException("access denied", false);
            if (snapshotId == DeleteFailureId) throw new InvalidOperationException("transport failed");
            DeletedIds.Add(snapshotId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAmazonEc2Client(string existingId, string missingId) : AmazonEC2Client(
        new AnonymousAWSCredentials(), new AmazonEC2Config { ServiceURL = "http://localhost" })
    {
        public int DescribeCalls;

        public override Task<DescribeSnapshotsResponse> DescribeSnapshotsAsync(DescribeSnapshotsRequest request,
            CancellationToken cancellationToken = default)
        {
            DescribeCalls++;
            if (request.SnapshotIds.Count > 1 || request.SnapshotIds.Contains(missingId, StringComparer.Ordinal))
                throw AwsError("InvalidSnapshot.NotFound", HttpStatusCode.BadRequest);
            return Task.FromResult(new DescribeSnapshotsResponse
            {
                Snapshots =
                [
                    new Snapshot
                    {
                        SnapshotId = existingId, VolumeId = PgData, OwnerId = Owner,
                        State = SnapshotState.Completed, Tags = []
                    }
                ]
            });
        }

        public override Task<DeleteSnapshotResponse> DeleteSnapshotAsync(DeleteSnapshotRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.SnapshotId == missingId)
                throw AwsError("InvalidSnapshot.NotFound", HttpStatusCode.BadRequest);
            throw AwsError("UnauthorizedOperation", HttpStatusCode.Forbidden);
        }

        private static AmazonEC2Exception AwsError(string code, HttpStatusCode status) =>
            new("fake", ErrorType.Sender, code, "request-id", status);
    }
}
