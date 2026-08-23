using System.Collections.Concurrent;
using System.Text.Json;
using CitusManager.Agent;
using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.Manifests;
using CitusManager.Services.Snapshots;
using Xunit;

namespace CitusManager.Tests;

public sealed record RecoveryControlPlaneScaleMeasurement(
    int Workers, int Groups, int BackupDispatches, int WalValidations, int SnapshotDispatches,
    int RestoreTypedCalls, int RestoreCompletedBarriers, int TopologyNodeChecks, int DeepPairChecks,
    int MaxBackupGlobal, int MaxBackupPerHost, int MaxRestoreGlobal, int MaxRestorePerHost,
    int ManifestBytes, int RestoreApiBytes);

internal sealed class RecoveryControlPlaneScaleHarness
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-08-23T00:00:00Z");
    private static readonly string[] RestorePhases =
    [
        "StopInstance", "PrepareDataDirectory", "RestoreBackupSet", "ConfigureRecovery",
        "StartIsolated", "ObserveRecoveryTarget", "Promote"
    ];

    internal async Task<RecoveryControlPlaneScaleMeasurement> RunAsync(int workers)
    {
        if (workers is not (10 or 20 or 50)) throw new ArgumentOutOfRangeException(nameof(workers));
        var groups = workers + 1;
        var bindings = Enumerable.Range(0, groups)
            .Select(group => Binding(group, $"host-{group / 2:D2}"))
            .ToArray();
        var backup = await MeasureBackupDispatchAsync(bindings);
        var walValidations = 0;
        foreach (var binding in bindings)
        {
            var payload = new CaptureWalCoverageProbePayloadV1(binding.InstanceId, binding.RepositoryId,
                binding.Stanza, binding.SystemIdentifier, binding.TimelineId, binding.PostgresMajor,
                "0/1EA2808", binding.GroupId + 1, false, 60, 250);
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.CaptureWalCoverageProbe, 1,
                JsonSerializer.SerializeToElement(payload));
            Assert.True(PhysicalRecoveryPointReconciliationService.WalEvidenceCovered(
                "000000010000000000000001", "000000010000000000000000", "000000010000000000000002"));
            walValidations++;
        }

        var snapshotDispatches = 0;
        await SnapshotProviderRules.ExecuteBoundedAsync(bindings, 3, (binding, _) =>
        {
            Interlocked.Increment(ref snapshotDispatches);
            return Task.FromResult(binding.GroupId);
        }, default);
        var restoreNodes = bindings.Select(x => new RestoreRunNode
        {
            CitusGroupId = x.GroupId,
            TargetHost = x.Host,
            TargetPort = x.Port,
            TargetInstanceId = x.InstanceId,
            TargetAgentId = x.AgentId
        }).ToArray();
        var restore = await MeasureRestorePhasesAsync(restoreNodes);
        var inspection = await RecoveryScaleGuards.InspectTopologyAsync(restoreNodes, false,
            (_, _) => Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Default path invoked deep pairwise inspection."), default);
        var manifestBytes = WriteManifest(groups);
        var api = new PhysicalRestoreProgressV1(Guid.Parse("80400000-0000-0000-0000-000000000010"),
            RestoreRunStatus.Succeeded.ToString(), "RestoredIsolated", true,
            restoreNodes.OrderBy(x => x.CitusGroupId).Select(x => new PhysicalRestoreNodeProgressV1(
                x.CitusGroupId, NodeOperationStatus.Succeeded.ToString(), "Promote", true, true, null)).ToArray(), null);
        return new(workers, groups, backup.Calls, walValidations, snapshotDispatches,
            restore.Calls, restore.Barriers, inspection.NodeChecks, inspection.PairChecks,
            backup.MaxGlobal, backup.MaxPerHost, restore.MaxGlobal, restore.MaxPerHost,
            manifestBytes.Length, JsonSerializer.SerializeToUtf8Bytes(api).Length);
    }

    internal static Task<RecoveryTopologyInspectionResult> RunExplicitDeepCheckAsync(int workers, Action pairObserved)
    {
        var nodes = Enumerable.Range(0, workers + 1).ToArray();
        return RecoveryScaleGuards.InspectTopologyAsync(nodes, true, (_, _) => Task.CompletedTask,
            (_, _, _) => { pairObserved(); return Task.CompletedTask; }, default);
    }

    private static async Task<(int Calls, int MaxGlobal, int MaxPerHost)> MeasureBackupDispatchAsync(
        PhysicalBackupAgentBinding[] bindings)
    {
        var active = 0; var maxGlobal = 0; var calls = 0;
        var perHost = new ConcurrentDictionary<string, int>();
        var maxPerHost = new ConcurrentDictionary<string, int>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = PhysicalPitrBackupEngine.RunBoundedAsync(bindings, 4, 2, async binding =>
        {
            Interlocked.Increment(ref calls);
            var global = Interlocked.Increment(ref active); ObserveMaximum(ref maxGlobal, global);
            var host = perHost.AddOrUpdate(binding.Host, 1, (_, value) => value + 1);
            maxPerHost.AddOrUpdate(binding.Host, host, (_, value) => Math.Max(value, host));
            if (global == 4) reached.TrySetResult();
            await release.Task;
            perHost.AddOrUpdate(binding.Host, 0, (_, value) => value - 1);
            Interlocked.Decrement(ref active);
            return binding.GroupId;
        }, default);
        await reached.Task; release.TrySetResult(); await task;
        return (calls, maxGlobal, maxPerHost.Values.Max());
    }

    private static async Task<(int Calls, int Barriers, int MaxGlobal, int MaxPerHost)> MeasureRestorePhasesAsync(
        RestoreRunNode[] nodes)
    {
        var calls = 0; var barriers = 0; var maxGlobal = 0; var maxHost = 0;
        foreach (var phase in RestorePhases)
        {
            var active = 0;
            var hosts = new ConcurrentDictionary<string, int>();
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = PhysicalRestoreOrchestrator.RunNodePhaseBoundedAsync(nodes, 4, 2, async node =>
            {
                Interlocked.Increment(ref calls);
                var global = Interlocked.Increment(ref active); ObserveMaximum(ref maxGlobal, global);
                var host = hosts.AddOrUpdate(node.TargetHost, 1, (_, value) => value + 1);
                ObserveMaximum(ref maxHost, host);
                if (global == 4) reached.TrySetResult();
                await release.Task;
                hosts.AddOrUpdate(node.TargetHost, 0, (_, value) => value - 1);
                Interlocked.Decrement(ref active);
                return new RestorePhaseCall(node.CitusGroupId, phase);
            }, default);
            await reached.Task; release.TrySetResult(); var results = await task;
            Assert.Equal(nodes.Select(x => x.CitusGroupId).Order(), results.Select(x => x.GroupId).Order());
            Assert.All(results, result => Assert.Equal(phase, result.Phase));
            barriers++;
        }
        return (calls, barriers, maxGlobal, maxHost);
    }

    private static byte[] WriteManifest(int groups)
    {
        var empty = JsonDocument.Parse("{}").RootElement.Clone();
        var nodes = Enumerable.Range(0, groups).Select(i => new ManifestNodeBackup
        {
            CitusGroupId = i,
            LogicalRole = i == 0 ? "coordinator" : "worker",
            SourceRole = "primary",
            SourceNodeId = i + 1,
            SystemIdentifier = (7450000000000000000UL + (ulong)i).ToString(),
            TimelineId = 1,
            PostgresMajor = 18,
            Provider = "pgBackRest",
            RepositoryId = "repo",
            Stanza = $"group-{i}",
            BackupSetId = $"set-{i}",
            BackupType = "Full",
            BackupStartLsn = "0/1000000",
            BackupStopLsn = "0/1800000",
            WalCoverageProbeLsn = "0/1F00000",
            WalCoverageSegment = "000000010000000000000001",
            Tablespaces = [],
            ProviderMetadataSha256 = new string('a', 64)
        }).ToArray();
        var manifest = new ManifestV2
        {
            Format = "citus-manager-backup",
            FormatVersion = 2,
            BackupId = Guid.Parse("80400000-0000-0000-0000-000000000001"),
            OperationKind = "ClusterRecoveryPoint",
            Engine = "PhysicalPitr",
            ConsistencyClass = "ClusterRestorePoint",
            CreatedAt = Epoch,
            Cluster = new ManifestCluster
            {
                ClusterId = Guid.Parse("80400000-0000-0000-0000-000000000002"),
                Name = "scale-harness",
                PostgresMajor = 18,
                CitusVersion = "unknown-simulated",
                DatabaseName = "app",
                TopologyFingerprint = "sha256:" + new string('b', 64),
                TopologySnapshot = new ManifestTopologySnapshot
                { Coordinator = empty, Nodes = [], DistributedTables = [], ReferenceTables = [], ColocationGroups = [] }
            },
            RecoveryPoint = new ManifestRecoveryPoint { Name = "cm_scale", CoordinatorLsn = "0/1EA2808", CreatedAt = Epoch },
            RecoverySet = new ManifestRecoverySet { MandatoryGroupCount = groups, CoveredGroupCount = groups, Complete = true, Nodes = nodes },
            Artifacts = [new ManifestArtifact { Kind = "ProviderInfo", Path = "provider/info.json", SizeBytes = 1,
                Sha256 = new string('c', 64), RequiredForRestore = false }],
            Validation = new ManifestValidation { PreflightPassed = true, WalCoveragePassed = true, ArtifactValidationPassed = true },
            Compatibility = new ManifestCompatibility
            {
                PhysicalRestoreRequiresSamePostgresMajor = true,
                RequiredPostgresMajor = 18,
                RequiredCitusVersion = "unknown-simulated",
                RequiredAgentMinimumVersion = "1.0.0"
            },
            Security = new ManifestSecurity { ManifestKeyId = "scale", ManifestKeyVersion = 1, ContainsSecrets = false },
            Signature = new ManifestSignature { Algorithm = "HMAC-SHA256", Value = string.Empty }
        };
        return new ManifestV2Writer(new FixedKeyResolver()).Write(manifest).CanonicalBytes;
    }

    private static PhysicalBackupAgentBinding Binding(int group, string host) => new(group, group + 1, "primary",
        host, 5432, Guid.Parse("80400000-0000-0000-0000-000000000003"), group + 1, $"instance-{group}",
        $"host-hash-{group}", $"7450000000000000{group:D3}", 1, 18, null, "repo", $"group-{group}");

    private static void ObserveMaximum(ref int target, int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (value <= current || Interlocked.CompareExchange(ref target, value, current) == current) return;
        }
    }

    private sealed record RestorePhaseCall(int GroupId, string Phase);
    private sealed class FixedKeyResolver : IManifestKeyResolver
    {
        public bool TryResolve(string keyId, int keyVersion, out byte[] key)
        {
            key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
            return keyId == "scale" && keyVersion == 1;
        }
    }
}

public sealed class RecoveryScaleChaosTests
{
    [Fact]
    public async Task Production_control_plane_seams_scale_linearly_for_10_20_50_workers()
    {
        var harness = new RecoveryControlPlaneScaleHarness();
        var rows = new List<RecoveryControlPlaneScaleMeasurement>();
        foreach (var workers in new[] { 10, 20, 50 }) rows.Add(await harness.RunAsync(workers));
        Console.WriteLine(JsonSerializer.Serialize(rows));
        Assert.All(rows, row =>
        {
            Assert.Equal(row.Groups, row.BackupDispatches);
            Assert.Equal(row.Groups, row.WalValidations);
            Assert.Equal(row.Groups, row.SnapshotDispatches);
            Assert.Equal(row.Groups * 7, row.RestoreTypedCalls);
            Assert.Equal(7, row.RestoreCompletedBarriers);
            Assert.Equal(row.Groups, row.TopologyNodeChecks);
            Assert.Equal(0, row.DeepPairChecks);
            Assert.Equal(4, row.MaxBackupGlobal);
            Assert.Equal(2, row.MaxBackupPerHost);
            Assert.Equal(4, row.MaxRestoreGlobal);
            Assert.Equal(2, row.MaxRestorePerHost);
            Assert.InRange(row.ManifestBytes, 1, RecoveryScaleGuards.MaximumManifestBytes);
            Assert.InRange(row.RestoreApiBytes, 1, 128 * 1024);
        });
        Assert.True(rows[2].ManifestBytes < rows[0].ManifestBytes * 6);
        Assert.True(rows[2].RestoreApiBytes < rows[0].RestoreApiBytes * 6);
    }

    [Fact]
    public async Task Pairwise_inspection_is_impossible_on_default_path_and_measured_only_when_explicit()
    {
        var pairs = 0;
        var deep = await RecoveryControlPlaneScaleHarness.RunExplicitDeepCheckAsync(20,
            () => Interlocked.Increment(ref pairs));
        Assert.True(deep.DeepCheckExecuted);
        Assert.Equal(pairs, deep.PairChecks);
        Assert.Equal(21 * 20, pairs);
    }

    [Fact]
    public void Progress_contract_is_monotonic_and_agent_interval_exceeds_write_throttle()
    {
        var start = DateTimeOffset.Parse("2026-08-23T00:00:00Z");
        Assert.False(RecoveryScaleGuards.ShouldPersistProgress(start, start.AddMilliseconds(500), 10, 20, "Running", "Running"));
        Assert.True(RecoveryScaleGuards.ShouldPersistProgress(start, start.AddSeconds(2), 10, 20, "Running", "Running"));
        Assert.True(RecoveryScaleGuards.ShouldPersistProgress(start, start.AddMilliseconds(1), 10, 10, "Running", "Succeeded"));
        Assert.Throws<InvalidOperationException>(() => RecoveryScaleGuards.RequireMonotonicProgress(10, 9, 20));
        Assert.Throws<InvalidOperationException>(() => RecoveryScaleGuards.RequireMonotonicProgress(10, 11, 10));
        Assert.True(BackupAgentClient.JobHeartbeatInterval >= RecoveryScaleGuards.MinimumProgressWriteInterval);
    }

    [Fact]
    public async Task Fifty_workers_plus_coordinator_fit_safe_default_but_over_limit_fails_closed()
    {
        await new RecoveryControlPlaneScaleHarness().RunAsync(50);
        var overLimit = Enumerable.Range(0, RecoveryScaleGuards.MaximumMandatoryGroups + 1)
            .Select(x => new RestoreRunNode { CitusGroupId = x, TargetHost = $"host-{x}" }).ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PhysicalRestoreOrchestrator.RunNodePhaseBoundedAsync(
            overLimit, 4, 2, _ => Task.FromResult(true), default));
    }
}
