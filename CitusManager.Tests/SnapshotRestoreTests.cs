using System.Collections.Concurrent;
using CitusManager.Services.Snapshots;
using CitusManager.Services.Manifests;
using CitusManager.Services;
using CitusManager.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace CitusManager.Tests;

public sealed class SnapshotRestoreTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(50)]
    public async Task Execute_RestoresExactVolumes_ThenRunsSharedPostAttachWorkflow(int nodes)
    {
        var fixture = Fixture.Create(nodes);
        await fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, CancellationToken.None);

        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.Succeeded, state.Phase);
        Assert.All(state.Volumes, x => Assert.Equal(SnapshotRestoreVolumePhase.Validated, x.Phase));
        Assert.Equal(nodes * 2, fixture.Provider.Creates);
        Assert.Equal(nodes * 2, fixture.Provider.Attaches);
        Assert.Equal(nodes, fixture.Agent.Validations);
        Assert.Equal(1, fixture.PostAttach.AddressCalls);
        Assert.Equal(1, fixture.PostAttach.ValidationCalls);
        Assert.False(state.TrafficReleased);
        Assert.InRange(fixture.Provider.MaximumConcurrent, 1, fixture.Provider.MaxParallelRequests);
    }

    [Fact]
    public async Task Execute_CrashAfterCloneFence_AdoptsExactCloneWithoutDuplicateCreate()
    {
        var fixture = Fixture.Create(1);
        var first = fixture.Plan.Targets[0].Volumes[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, fixture.Plan.Targets[0], first);
        await fixture.Store.FenceAsync(fixture.Plan.RestoreRunId, fixture.Hash, 0, first.SnapshotId,
            SnapshotRestoreVolumePhase.Planned, SnapshotRestoreVolumePhase.CloneFenced, default);
        fixture.Provider.Seed(request);

        await fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default);

        Assert.Equal(1, fixture.Provider.Creates); // second volume only
        Assert.Equal(SnapshotRestorePhase.Succeeded,
            (await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default)).Phase);
    }

    [Fact]
    public async Task Execute_CancellationAfterFence_IsRecoveryRequired_AndNeverRunsPostAttach()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = Fixture.Create(1);
        fixture.Provider.OnCreate = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, cancellation.Token));

        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.RecoveryRequired, state.Phase);
        Assert.True(state.MutationStarted);
        Assert.Equal(0, fixture.PostAttach.AddressCalls);
        Assert.False(state.TrafficReleased);
    }

    [Fact]
    public async Task Execute_CancellationBeforeMutation_IsCancelled()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var fixture = Fixture.Create(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, cancellation.Token));
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.Cancelled, state.Phase);
        Assert.False(state.MutationStarted);
        Assert.Equal(0, fixture.Provider.Creates);
    }

    [Fact]
    public async Task Execute_AlreadyCancelledAfterDurableFence_IsRecoveryRequired()
    {
        var fixture = Fixture.Create(1); var volume = fixture.Plan.Targets[0].Volumes[0];
        await fixture.Store.FenceAsync(fixture.Plan.RestoreRunId, fixture.Hash, 0, volume.SnapshotId,
            SnapshotRestoreVolumePhase.Planned, SnapshotRestoreVolumePhase.CloneFenced, default);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, cancellation.Token));
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.RecoveryRequired, state.Phase);
        Assert.Equal(SnapshotRestoreOrchestrator.CancelledAfterMutation, state.SafeError);
    }

    [Fact]
    public async Task Execute_ProviderFactoryFailureBeforeMutation_IsFailed()
    {
        var fixture = Fixture.Create(1);
        var orchestrator = new SnapshotRestoreOrchestrator(fixture.Store,
            new SnapshotRestoreProviderFactory([]), fixture.Agent, fixture.PostAttach,
            new PermissiveRecoveryFeatureGate());
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default));
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.Failed, state.Phase);
        Assert.False(state.MutationStarted);
        Assert.Equal(SnapshotRestoreOrchestrator.FailedBeforeMutation, state.SafeError);
    }

    [Fact]
    public async Task Execute_CrashAtReconcileBoundary_ReplaysDurablePostAttachOnly()
    {
        var fixture = Fixture.Create(1);
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        fixture.Store.Seed(state with
        {
            Phase = SnapshotRestorePhase.ReconcilingAddresses,
            MutationStarted = true,
            Volumes = state.Volumes.Select(x => x with
            {
                Phase = SnapshotRestoreVolumePhase.Validated,
                CloneVolumeId = "clone-" + x.SnapshotId
            }).ToArray()
        });
        await fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(0, fixture.Provider.Creates);
        Assert.Equal(0, fixture.Provider.Attaches);
        Assert.Equal(0, fixture.Agent.Validations);
        Assert.Equal(1, fixture.PostAttach.AddressCalls);
        Assert.Equal(1, fixture.PostAttach.ValidationCalls);
    }

    [Fact]
    public async Task Execute_CrashAtValidationBoundary_ReplaysValidationOnly()
    {
        var fixture = Fixture.Create(1);
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        fixture.Store.Seed(state with
        {
            Phase = SnapshotRestorePhase.ValidatingCluster,
            MutationStarted = true,
            Volumes = state.Volumes.Select(x => x with
            {
                Phase = SnapshotRestoreVolumePhase.Validated,
                CloneVolumeId = "clone-" + x.SnapshotId
            }).ToArray()
        });
        await fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(0, fixture.PostAttach.AddressCalls);
        Assert.Equal(1, fixture.PostAttach.ValidationCalls);
    }

    [Fact]
    public async Task Execute_LostDurableFence_DoesNotOverwriteCurrentOwner()
    {
        var fixture = Fixture.Create(1); fixture.Store.ThrowFenceConflict = true;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default));
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.Cloning, state.Phase);
        Assert.False(state.MutationStarted);
        Assert.Null(state.SafeError);
    }

    [Fact]
    public async Task DurableState_RejectsBackwardAndTerminalOverwrite()
    {
        var fixture = Fixture.Create(1);
        var initial = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        var advanced = initial with { Phase = SnapshotRestorePhase.ValidatingCluster, MutationStarted = true };
        Assert.Throws<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() =>
            ControlDbSnapshotRestoreStateStore.EnsureMonotonic(advanced, advanced with { Phase = SnapshotRestorePhase.Attaching }));
        var terminal = advanced with { Phase = SnapshotRestorePhase.Succeeded };
        Assert.Throws<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() =>
            ControlDbSnapshotRestoreStateStore.EnsureMonotonic(terminal, terminal with { SafeError = "overwrite" }));
    }

    [Fact]
    public async Task Execute_PartialForeignAttachment_FailsBeforeNodeStart()
    {
        var fixture = Fixture.Create(1); fixture.Provider.ReturnForeignAttachment = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default));
        Assert.Equal(SnapshotRestorePhase.RecoveryRequired,
            (await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default)).Phase);
        Assert.Equal(0, fixture.Agent.Validations);
    }

    [Fact]
    public async Task Execute_ForeignCloneEvidence_FailsClosedAndKeepsTrafficBlocked()
    {
        var fixture = Fixture.Create(1);
        fixture.Provider.ReturnForeignClone = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default));
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.RecoveryRequired, state.Phase);
        Assert.False(state.TrafficReleased);
        Assert.Equal(0, fixture.PostAttach.AddressCalls);
    }

    [Fact]
    public async Task Execute_ValidationFailure_KeepsTrafficBlocked()
    {
        var fixture = Fixture.Create(1);
        fixture.PostAttach.FailValidation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Orchestrator.ExecuteAsync(fixture.Plan.RestoreRunId, default));
        var state = await fixture.Store.ReadAsync(fixture.Plan.RestoreRunId, default);
        Assert.Equal(SnapshotRestorePhase.RecoveryRequired, state.Phase);
        Assert.False(state.TrafficReleased);
        Assert.Equal(1, fixture.PostAttach.AddressCalls);
    }

    [Fact]
    public void ValidateStorageResult_RejectsTablespaceDrift()
    {
        var fixture = Fixture.Create(1);
        var target = fixture.Plan.Targets[0];
        var bindings = target.Volumes.Select(x => new SnapshotStorageBinding(x.TargetDeviceName, "clone-" + x.SnapshotId,
            x.Roles, x.Tablespaces)).ToArray();
        var result = new SnapshotStorageValidationResult(true, target.ExpectedTargetIdentityHash,
            Hash('a'), Hash('b'), [new SnapshotTablespaceBinding(999, Hash('c'))], null);
        Assert.Throws<InvalidOperationException>(() => SnapshotRestoreRules.ValidateStorageResult(target, bindings, result));
    }

    [Fact]
    public void CloneRequest_BindsExactSnapshotVolumeRoleDeviceAndTablespace()
    {
        var fixture = Fixture.Create(1);
        var target = fixture.Plan.Targets[0];
        var left = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var changed = target.Volumes[0] with { TargetDeviceName = "/dev/sdz" };
        var right = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, changed);
        Assert.NotEqual(left.InputHash, right.InputHash);
        Assert.StartsWith("cmr-", left.ClientToken, StringComparison.Ordinal);
        Assert.True(left.ClientToken.Length <= 64);
    }

    [Fact]
    public void AwsTags_BindSourceAndTargetWithoutSecrets()
    {
        var fixture = Fixture.Create(1);
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, fixture.Plan.Targets[0], fixture.Plan.Targets[0].Volumes[0]);
        var tags = AwsEbsSnapshotRestoreProvider.Tags(request);
        Assert.Equal(request.InputHash, tags["citus-manager:restore-input-hash"]);
        Assert.Equal(request.TargetClusterId.ToString("D"), tags["citus-manager:target-cluster-id"]);
        Assert.DoesNotContain(tags, x => x.Key.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CreatePlan_RejectsIncompleteSignedSnapshotSet()
    {
        var fixture = Fixture.Create(1);
        var manifest = Manifest(fixture.Plan, complete: false);
        Assert.Throws<InvalidOperationException>(() => SnapshotRestoreRules.CreatePlan(manifest, Hash('a'),
            Guid.NewGuid(), Guid.NewGuid(), fixture.Plan.TargetClusterId, fixture.Plan.ProviderProfileId,
            fixture.Plan.Targets, true));
    }

    [Fact]
    public void CreatePlan_RejectsSourceInstanceAsTarget()
    {
        var fixture = Fixture.Create(1); var manifest = Manifest(fixture.Plan, complete: true);
        var targets = fixture.Plan.Targets.Select(x => x with { TargetInstanceId = "i-source-0" }).ToArray();
        Assert.Throws<InvalidOperationException>(() => SnapshotRestoreRules.CreatePlan(manifest, Hash('a'),
            Guid.NewGuid(), Guid.NewGuid(), fixture.Plan.TargetClusterId, fixture.Plan.ProviderProfileId, targets, true));
    }

    [Fact]
    public void CreatePlan_RejectsUnsignedSourceAddressDrift()
    {
        var fixture = Fixture.Create(1); var manifest = Manifest(fixture.Plan, complete: true);
        var targets = fixture.Plan.Targets.Select(x => x with { SourceHost = "foreign.internal" }).ToArray();
        Assert.Throws<InvalidOperationException>(() => SnapshotRestoreRules.CreatePlan(manifest, Hash('a'),
            Guid.NewGuid(), Guid.NewGuid(), fixture.Plan.TargetClusterId, fixture.Plan.ProviderProfileId, targets, true));
    }

    [Fact]
    public async Task AwsProvider_CreateVolume_UsesExactClientTokenTagsAndSnapshot()
    {
        var fixture = Fixture.Create(1); var target = fixture.Plan.Targets[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var api = new FakeAwsApi(request); var provider = AwsProvider(api, fixture.Plan.ProviderProfileId, target.TargetInstanceId);
        var clone = await provider.CreateCloneAsync(request, default);
        Assert.Equal(request.ClientToken, api.ClientToken);
        Assert.Equal(request.SnapshotId, api.SnapshotId);
        Assert.Equal(request.InputHash, api.Tags!["citus-manager:restore-input-hash"]);
        Assert.Equal("clone-exact", clone.VolumeId);
    }

    [Fact]
    public async Task AwsProvider_AttachUncertainResponse_AdoptsOnlyExactReadback()
    {
        var fixture = Fixture.Create(1); var target = fixture.Plan.Targets[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var api = new FakeAwsApi(request) { ThrowAfterAttach = true };
        var provider = AwsProvider(api, fixture.Plan.ProviderProfileId, target.TargetInstanceId);
        var attached = await provider.AttachAsync(request, "clone-exact", default);
        Assert.Equal("attached", attached.State);
        Assert.Equal(1, api.AttachCalls);
    }

    [Fact]
    public async Task AwsProvider_RejectsForeignTargetOwnerBeforeAttach()
    {
        var fixture = Fixture.Create(1); var target = fixture.Plan.Targets[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var api = new FakeAwsApi(request) { TargetOwner = "999999999999" };
        var provider = AwsProvider(api, fixture.Plan.ProviderProfileId, target.TargetInstanceId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.AttachAsync(request, "clone-exact", default));
        Assert.Equal(0, api.AttachCalls);
    }

    [Fact]
    public async Task AwsProvider_cleanup_detaches_deletes_and_confirms_absence()
    {
        var fixture = Fixture.Create(1); var target = fixture.Plan.Targets[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var api = new FakeAwsApi(request) { StartAttached = true };
        var provider = AwsProvider(api, fixture.Plan.ProviderProfileId, target.TargetInstanceId);
        Assert.True(await provider.CleanupCloneAsync(request, "clone-exact", default));
        Assert.Equal(1, api.DetachCalls); Assert.Equal(1, api.DeleteCalls); Assert.True(api.Deleted);
    }

    [Fact]
    public async Task AwsProvider_cleanup_refuses_foreign_resource_without_delete()
    {
        var fixture = Fixture.Create(1); var target = fixture.Plan.Targets[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var api = new FakeAwsApi(request) { ForeignTags = true };
        var provider = AwsProvider(api, fixture.Plan.ProviderProfileId, target.TargetInstanceId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CleanupCloneAsync(request, "clone-exact", default));
        Assert.Equal(0, api.DetachCalls); Assert.Equal(0, api.DeleteCalls);
    }

    [Fact]
    public async Task AwsProvider_cleanup_partial_delete_never_claims_absence()
    {
        var fixture = Fixture.Create(1); var target = fixture.Plan.Targets[0];
        var request = SnapshotRestoreRules.CloneRequest(fixture.Plan, target, target.Volumes[0]);
        var api = new FakeAwsApi(request) { IgnoreDelete = true };
        var provider = AwsProvider(api, fixture.Plan.ProviderProfileId, target.TargetInstanceId);
        await Assert.ThrowsAsync<TimeoutException>(() => provider.CleanupCloneAsync(request, "clone-exact", default));
        Assert.Equal(1, api.DeleteCalls); Assert.False(api.Deleted);
    }

    [Fact]
    public void ProductionDiGraph_ResolvesRestoreOrchestratorAndProviderFactories()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Backup:Snapshots:RestoreAgent:Enabled"] = "false" }).Build();
        services.AddLogging(); services.AddOptions(); services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddDbContext<ControlDbContext>(x => x.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        services.AddSingleton<BackupAgentJobCompletionSignal>();
        services.AddSingleton<BackupAgentJobCompletionWaiter>();
        services.AddSingleton<IBackupAgentProtocolService>(_ => null!);
        services.AddSingleton<IManifestKeyResolver>(_ => null!);
        services.AddSingleton<ICitusAddressReconciliationDatabase>(_ => null!);
        services.AddSingleton<IPostRestoreValidationDatabase>(_ => null!);
        services.AddSingleton<IPostRestoreSmokeWebhookClient>(_ => null!);
        services.AddSingleton<IPhysicalBackupLeaseService>(_ => null!);
        services.Configure<PostRestoreValidationOptions>(configuration.GetSection(PostRestoreValidationOptions.SectionName));
        services.AddAwsEbsSnapshotProvider(configuration);
        services.AddSnapshotRestore(configuration);
        Assert.Throws<AggregateException>(() => services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        services.AddSingleton<IRecoveryFeatureGate>(new PermissiveRecoveryFeatureGate());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.IsType<SnapshotRestoreOrchestrator>(scope.ServiceProvider.GetRequiredService<ISnapshotRestoreOrchestrator>());
        Assert.IsType<BackupAgentSnapshotRestoreNodeAgent>(scope.ServiceProvider.GetRequiredService<ISnapshotRestoreNodeAgent>());
        Assert.IsType<SnapshotRestorePostAttachWorkflow>(scope.ServiceProvider.GetRequiredService<ISnapshotRestorePostAttachWorkflow>());
        Assert.IsType<AwsEbsSnapshotRestoreProvider>(provider.GetRequiredService<ISnapshotRestoreProviderFactory>().GetRequired("AwsEbs"));
    }

    private static AwsEbsSnapshotRestoreProvider AwsProvider(FakeAwsApi api, Guid profile, string instance) =>
        new(api, Options.Create(new AwsEbsSnapshotOptions
        {
            Enabled = true,
            Region = "us-east-1",
            ExpectedOwnerAccountId = "123456789012",
            AllowedProfileIds = [profile.ToString("D")],
            AllowedInstanceIds = [instance],
            RestorePollAttempts = 2,
            RestorePollDelayMilliseconds = 50
        }));

    private static string Hash(char value) => new(value, 64);

    private static ManifestV2 Manifest(SnapshotRestorePlan plan, bool complete)
    {
        var empty = JsonDocument.Parse("{}").RootElement.Clone();
        var nodes = plan.Targets.Select(target => new ManifestSnapshotNode
        {
            CitusGroupId = target.CitusGroupId,
            LogicalRole = target.CitusGroupId == 0 ? "Coordinator" : "Worker",
            SourceNodeId = (int)target.SourceNodeId,
            SystemIdentifier = "123",
            TimelineId = 1,
            PostgresMajor = 18,
            Provider = plan.Provider,
            ProviderAccountId = plan.ProviderAccountId,
            ProviderRegion = plan.ProviderRegion,
            ProviderInstanceId = $"i-source-{target.CitusGroupId}",
            ProviderRequestId = "request",
            RequestToken = "token",
            InputHash = Hash('f'),
            ConsistencyGroupId = "group",
            Volumes = target.Volumes.Select(volume => new ManifestSnapshotVolume
            {
                VolumeId = volume.SourceVolumeId,
                SnapshotId = volume.SnapshotId,
                DeviceName = volume.TargetDeviceName,
                IsRoot = volume.Roles.Contains(SnapshotVolumeRole.Root),
                Roles = volume.Roles.Select(x => x.ToString()).ToArray(),
                Tablespaces = volume.Tablespaces.Select(x => new ManifestSnapshotTablespace { Oid = x.Oid, LocationHash = x.LocationHash }).ToArray()
            }).ToArray()
        }).ToArray();
        return new ManifestV2
        {
            Format = "citus-manager-manifest",
            FormatVersion = 2,
            BackupId = plan.BackupRunId,
            OperationKind = "CoordinatedSnapshot",
            Engine = "CoordinatedSnapshot",
            ConsistencyClass = "ClusterChangeBlockedSnapshot",
            CreatedAt = DateTimeOffset.UtcNow,
            Cluster = new ManifestCluster
            {
                ClusterId = plan.SourceClusterId,
                Name = "source",
                PostgresMajor = 18,
                CitusVersion = "14.2",
                DatabaseName = "db",
                TopologyFingerprint = plan.TopologyFingerprint,
                TopologySnapshot = new ManifestTopologySnapshot
                {
                    Coordinator = empty,
                    Nodes = plan.Targets.Select(x => JsonSerializer.SerializeToElement(new
                    {
                        groupId = x.CitusGroupId,
                        nodeId = x.SourceNodeId,
                        host = x.SourceHost,
                        port = x.SourcePort
                    })).ToArray(),
                    DistributedTables = [],
                    ReferenceTables = [],
                    ColocationGroups = []
                }
            },
            RecoverySet = new ManifestRecoverySet
            {
                MandatoryGroupCount = nodes.Length,
                CoveredGroupCount = complete ? nodes.Length : nodes.Length - 1,
                Complete = complete,
                Nodes = [],
                SnapshotNodes = nodes
            },
            Artifacts = [],
            Validation = new ManifestValidation
            {
                PreflightPassed = true,
                WalCoveragePassed = false,
                ArtifactValidationPassed = true
            },
            Compatibility = new ManifestCompatibility
            {
                PhysicalRestoreRequiresSamePostgresMajor = true,
                RequiredPostgresMajor = 18,
                RequiredCitusVersion = "14.2",
                RequiredAgentMinimumVersion = "1.0"
            },
            Security = new ManifestSecurity { ManifestKeyId = "key", ManifestKeyVersion = 1, ContainsSecrets = false },
            Signature = new ManifestSignature { Algorithm = "HMAC-SHA256", Value = Hash('9') }
        };
    }

    private sealed class Fixture
    {
        public required SnapshotRestorePlan Plan { get; init; }
        public required string Hash { get; init; }
        public required MemoryStore Store { get; init; }
        public required FakeProvider Provider { get; init; }
        public required FakeAgent Agent { get; init; }
        public required FakePostAttach PostAttach { get; init; }
        public required SnapshotRestoreOrchestrator Orchestrator { get; init; }

        public static Fixture Create(int nodes)
        {
            var targets = Enumerable.Range(0, nodes).Select(group => new SnapshotRestoreTarget(group, group + 1,
                $"i-target-{group}", "us-east-1a", Guid.NewGuid(), $"agent-instance-{group}", Hash('d'),
                [new($"vol-source-data-{group}", $"snap-data-{group}", "/dev/sdf", [SnapshotVolumeRole.PgData, SnapshotVolumeRole.Wal], []),
                 new($"vol-source-ts-{group}", $"snap-ts-{group}", "/dev/sdg", [SnapshotVolumeRole.Tablespace],
                    [new SnapshotTablespaceBinding((uint)(1000 + group), Hash('e'))])], Hash('1'), Hash('2'),
                $"source-{group}.internal", 5432, $"target-{group}.internal", 5432, "123", 18, "14.2")).ToArray();
            var plan = new SnapshotRestorePlan(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), "AwsEbs", "123456789012", "us-east-1", Hash('a'), Hash('b'), true, targets);
            var hash = SnapshotRestoreRules.PlanHash(plan);
            var volumes = targets.SelectMany(t => t.Volumes.Select(v => new SnapshotRestoreVolumeState(t.CitusGroupId,
                v.SnapshotId, v.SourceVolumeId, v.TargetDeviceName, SnapshotRestoreVolumePhase.Planned, null, null))).ToArray();
            var store = new MemoryStore(new(plan, hash, SnapshotRestorePhase.Planned, volumes, false, false, null));
            var provider = new FakeProvider(); var agent = new FakeAgent(); var post = new FakePostAttach();
            return new()
            {
                Plan = plan,
                Hash = hash,
                Store = store,
                Provider = provider,
                Agent = agent,
                PostAttach = post,
                Orchestrator = new(store, new SnapshotRestoreProviderFactory([provider]), agent, post,
                    new PermissiveRecoveryFeatureGate())
            };
        }
    }

    private sealed class MemoryStore(SnapshotRestoreState value) : ISnapshotRestoreStateStore
    {
        private readonly object gate = new(); private SnapshotRestoreState state = value;
        public bool ThrowFenceConflict;
        public void Seed(SnapshotRestoreState value) { lock (gate) state = value; }
        public Task<SnapshotRestoreState> ReadAsync(Guid id, CancellationToken ct) { lock (gate) return Task.FromResult(state); }
        public Task FenceAsync(Guid id, string hash, int group, string snapshot, SnapshotRestoreVolumePhase expected, SnapshotRestoreVolumePhase next, CancellationToken ct)
        { if (ThrowFenceConflict) throw new DbUpdateConcurrencyException("lost fence"); Mutate(group, snapshot, expected, x => x with { Phase = next }); lock (gate) state = state with { MutationStarted = true }; return Task.CompletedTask; }
        public Task RecordCloneAsync(Guid id, string hash, int group, string snapshot, string clone, CancellationToken ct)
        { Mutate(group, snapshot, SnapshotRestoreVolumePhase.CloneFenced, x => x with { Phase = SnapshotRestoreVolumePhase.Cloned, CloneVolumeId = clone }); return Task.CompletedTask; }
        public Task AdvanceVolumeAsync(Guid id, string hash, int group, string snapshot, SnapshotRestoreVolumePhase expected, SnapshotRestoreVolumePhase next, CancellationToken ct)
        { Mutate(group, snapshot, expected, x => x with { Phase = next }); return Task.CompletedTask; }
        public Task AdvanceRunAsync(Guid id, string hash, SnapshotRestorePhase next, string? error, CancellationToken ct)
        { lock (gate) { if (state.PlanHash != hash) throw new InvalidOperationException(); state = state with { Phase = next, SafeError = error }; } return Task.CompletedTask; }
        private void Mutate(int group, string snapshot, SnapshotRestoreVolumePhase expected, Func<SnapshotRestoreVolumeState, SnapshotRestoreVolumeState> update)
        {
            lock (gate)
            {
                var rows = state.Volumes.ToArray(); var index = Array.FindIndex(rows, x => x.CitusGroupId == group && x.SnapshotId == snapshot);
                if (index < 0 || rows[index].Phase != expected) throw new InvalidOperationException("CAS failed"); rows[index] = update(rows[index]); state = state with { Volumes = rows };
            }
        }
    }

    private sealed class FakeProvider : ISnapshotRestoreProvider
    {
        private readonly ConcurrentDictionary<string, SnapshotCloneVolume> clones = new();
        private int active; public string Provider => "AwsEbs"; public int MaxParallelRequests => 4;
        public int Creates; public int Attaches; public int MaximumConcurrent; public bool ReturnForeignClone;
        public bool ReturnForeignAttachment; public Action? OnCreate;
        public void Seed(SnapshotCloneRequest r) => clones[r.InputHash] = Clone(r);
        public Task<SnapshotCloneVolume?> FindCloneAsync(SnapshotCloneRequest r, CancellationToken ct) => Task.FromResult(clones.GetValueOrDefault(r.InputHash));
        public async Task<SnapshotCloneVolume> CreateCloneAsync(SnapshotCloneRequest r, CancellationToken ct)
        { var current = Interlocked.Increment(ref active); MaximumConcurrent = Math.Max(MaximumConcurrent, current); try { Interlocked.Increment(ref Creates); OnCreate?.Invoke(); await Task.Yield(); ct.ThrowIfCancellationRequested(); var clone = Clone(r); clones[r.InputHash] = clone; return ReturnForeignClone ? clone with { SnapshotId = "snap-foreign" } : clone; } finally { Interlocked.Decrement(ref active); } }
        public Task<SnapshotCloneVolume> GetCloneAsync(SnapshotCloneRequest r, string id, CancellationToken ct) => Task.FromResult(clones[r.InputHash]);
        public Task<SnapshotAttachment?> GetAttachmentAsync(string id, CancellationToken ct) => Task.FromResult<SnapshotAttachment?>(
            ReturnForeignAttachment ? new(id, "i-foreign", "/dev/sdz", "attached") : null);
        public Task<SnapshotAttachment> AttachAsync(SnapshotCloneRequest r, string id, CancellationToken ct)
        { Interlocked.Increment(ref Attaches); return Task.FromResult(new SnapshotAttachment(id, r.TargetInstanceId, r.TargetDeviceName, "attached")); }
        private static SnapshotCloneVolume Clone(SnapshotCloneRequest r) => new("clone-" + r.SnapshotId, r.SnapshotId,
            r.AvailabilityZone, "available", new Dictionary<string, string>
            {
                ["citus-manager:restore-input-hash"] = r.InputHash,
                ["citus-manager:restore-run-id"] = r.RestoreRunId.ToString("D")
            });
    }

    private sealed class FakeAgent : ISnapshotRestoreNodeAgent
    {
        public int Validations;
        public Task<SnapshotStorageValidationResult> ValidateAndStartIsolatedAsync(Guid run, string hash,
            SnapshotRestoreTarget target, IReadOnlyList<SnapshotStorageBinding> bindings, CancellationToken ct)
        {
            Interlocked.Increment(ref Validations); return Task.FromResult(new SnapshotStorageValidationResult(true,
            target.ExpectedTargetIdentityHash, Hash('1'), Hash('2'), target.Volumes.SelectMany(x => x.Tablespaces).ToArray(), null));
        }
    }
    private sealed class FakePostAttach : ISnapshotRestorePostAttachWorkflow
    {
        public int AddressCalls; public int ValidationCalls; public bool FailValidation;
        public Task ReconcileAddressesAsync(Guid id, CancellationToken ct) { AddressCalls++; return Task.CompletedTask; }
        public Task ValidateClusterAsync(Guid id, CancellationToken ct) { ValidationCalls++; return FailValidation ? Task.FromException(new InvalidOperationException("validation")) : Task.CompletedTask; }
    }

    private sealed class FakeAwsApi(SnapshotCloneRequest request) : IAwsEc2SnapshotRestoreApi
    {
        private SnapshotAttachment? attachment;
        public string? ClientToken; public string? SnapshotId; public IReadOnlyDictionary<string, string>? Tags;
        public bool ThrowAfterAttach; public int AttachCalls; public string TargetOwner = request.ProviderAccountId;
        public bool StartAttached; public bool ForeignTags; public bool IgnoreDelete; public bool Deleted;
        public int DetachCalls; public int DeleteCalls;
        public Task<AwsRestoreTarget?> DescribeTargetAsync(string id, CancellationToken ct) =>
            Task.FromResult<AwsRestoreTarget?>(new(id, TargetOwner, request.AvailabilityZone));
        public Task<IReadOnlyList<AwsRestoreVolume>> FindVolumesByInputHashAsync(string hash, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AwsRestoreVolume>>([]);
        public Task<AwsRestoreVolume?> DescribeVolumeAsync(string id, CancellationToken ct)
        {
            if (Deleted) return Task.FromResult<AwsRestoreVolume?>(null);
            attachment ??= StartAttached ? new(id, request.TargetInstanceId, request.TargetDeviceName, "attached") : null;
            var tags = AwsEbsSnapshotRestoreProvider.Tags(request).ToDictionary(x => x.Key, x => x.Value);
            if (ForeignTags) tags["citus-manager:restore-run-id"] = Guid.NewGuid().ToString("D");
            return Task.FromResult<AwsRestoreVolume?>(new(id, request.SnapshotId, request.AvailabilityZone,
                attachment is null ? "available" : "in-use", tags, attachment is null ? [] : [attachment]));
        }
        public Task<AwsRestoreVolume> CreateVolumeAsync(string snapshot, string az, string token,
            IReadOnlyDictionary<string, string> tags, CancellationToken ct)
        {
            SnapshotId = snapshot; ClientToken = token; Tags = tags; return Task.FromResult(new AwsRestoreVolume("clone-exact",
            snapshot, az, "available", tags, []));
        }
        public Task<SnapshotAttachment> AttachVolumeAsync(string volume, string instance, string device, CancellationToken ct)
        {
            AttachCalls++; attachment = new(volume, instance, device, "attached"); return ThrowAfterAttach
            ? Task.FromException<SnapshotAttachment>(new AwsEc2ApiException("uncertain", false)) : Task.FromResult(attachment);
        }
        public Task DetachVolumeAsync(string volume, string instance, string device, CancellationToken ct)
        { DetachCalls++; attachment = null; StartAttached = false; return Task.CompletedTask; }
        public Task DeleteVolumeAsync(string volume, CancellationToken ct)
        { DeleteCalls++; if (!IgnoreDelete) Deleted = true; return Task.CompletedTask; }
    }
}
