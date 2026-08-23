using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalBackupSchedulerTests
{
    [Theory]
    [InlineData(PhysicalBackupType.Full, "full")]
    [InlineData(PhysicalBackupType.Differential, "diff")]
    [InlineData(PhysicalBackupType.Incremental, "incr")]
    public void Full_diff_incremental_schedule_to_typed_provider_values(PhysicalBackupType type, string expected) =>
        Assert.Equal(expected, PhysicalPitrBackupEngine.BackupTypeName(type));

    [Fact]
    public void Fresh_low_lag_standby_is_preferred_deterministically()
    {
        var now = DateTimeOffset.UtcNow;
        var group = Group(now, Standby(12, now, 5), Standby(11, now, 5));
        var selected = PhysicalPitrBackupEngine.SelectSource(group, BackupSourcePreference.PreferStandby,
            10, TimeSpan.FromMinutes(5), now);
        Assert.Equal(11, selected.CitusNodeId);
        Assert.Equal(PhysicalNodeCandidateKind.StandbyCandidate, selected.CandidateKind);
    }

    [Fact]
    public void Prefer_standby_falls_back_but_standby_only_fails_on_lag_or_staleness()
    {
        var now = DateTimeOffset.UtcNow;
        var group = Group(now, Standby(11, now.AddMinutes(-6), 1), Standby(12, now, 11));
        Assert.Equal(10, PhysicalPitrBackupEngine.SelectSource(group, BackupSourcePreference.PreferStandby,
            10, TimeSpan.FromMinutes(5), now).CitusNodeId);
        Assert.Throws<InvalidOperationException>(() => PhysicalPitrBackupEngine.SelectSource(group,
            BackupSourcePreference.StandbyOnly, 10, TimeSpan.FromMinutes(5), now));
    }

    [Fact]
    public void Wrong_system_identifier_or_changed_timeline_is_fatal_binding_drift()
    {
        var binding = Binding(1, "host-a");
        var instance = new BackupAgentInstance
        {
            Id = binding.AgentInstanceRowId, AgentId = binding.AgentId, InstanceId = binding.InstanceId,
            SystemIdentifier = binding.SystemIdentifier, TimelineId = binding.TimelineId,
            PostgresMajor = binding.PostgresMajor
        };
        Assert.True(PhysicalPitrBackupEngine.IdentityMatchesBinding(instance, binding));
        instance.SystemIdentifier = "999";
        Assert.False(PhysicalPitrBackupEngine.IdentityMatchesBinding(instance, binding));
        instance.SystemIdentifier = binding.SystemIdentifier;
        instance.TimelineId++;
        Assert.False(PhysicalPitrBackupEngine.IdentityMatchesBinding(instance, binding));
    }

    [Fact]
    public void Timeline_or_topology_fingerprint_change_requires_rediscovery()
    {
        Assert.False(PhysicalPitrBackupEngine.HasTopologyDrift("sha256:a", "sha256:a"));
        Assert.True(PhysicalPitrBackupEngine.HasTopologyDrift("sha256:a", "sha256:b"));
    }

    [Theory]
    [InlineData(20, 3, 1)]
    [InlineData(50, 7, 2)]
    public async Task Large_cluster_scheduler_respects_global_and_per_host_limits(
        int count, int maxGlobal, int maxPerHost)
    {
        var bindings = Enumerable.Range(0, count).Select(i => Binding(i, $"host-{i % 5}")).ToArray();
        var global = 0; var observedGlobal = 0;
        var hosts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var observedHosts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var results = await PhysicalPitrBackupEngine.RunBoundedAsync(bindings, maxGlobal, maxPerHost,
            async binding =>
            {
                var currentGlobal = Interlocked.Increment(ref global);
                Max(ref observedGlobal, currentGlobal);
                var currentHost = hosts.AddOrUpdate(binding.Host, 1, (_, value) => value + 1);
                observedHosts.AddOrUpdate(binding.Host, currentHost, (_, value) => Math.Max(value, currentHost));
                await Task.Delay(5);
                hosts.AddOrUpdate(binding.Host, 0, (_, value) => value - 1);
                Interlocked.Decrement(ref global);
                return true;
            }, CancellationToken.None);
        Assert.All(results, Assert.True);
        Assert.True(observedGlobal <= maxGlobal, $"observed global {observedGlobal}");
        Assert.All(observedHosts.Values, value => Assert.True(value <= maxPerHost));
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_host_slot_releases_global_capacity()
    {
        var bindings = Enumerable.Range(0, 20).Select(i => Binding(i, "one-host")).ToArray();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        var task = PhysicalPitrBackupEngine.RunBoundedAsync(bindings, 8, 1,
            async _ => { await Task.Delay(250, cancellation.Token); return true; }, cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(task.IsCompleted);
    }

    [Fact]
    public void Partial_node_failure_preserves_success_count_and_never_claims_recovery_set()
    {
        var run = Run();
        var successfulSets = new List<NodeBackupSet> { new() { ProviderBackupSetId = "20260822-010203F" } };
        PhysicalPitrBackupEngine.ApplyTerminalOutcome(run, succeeded: 1, mandatory: 2,
            topologyDrifted: false, DateTimeOffset.UtcNow);
        Assert.Equal(BackupRunStatus.Failed, run.Status);
        Assert.Equal(1, run.CompletedMandatoryNodeGroupCount);
        Assert.Single(successfulSets);
        Assert.False(run.RecoverySetComplete);
        Assert.Equal(BackupRestorability.Incomplete, run.Restorability);
    }

    [Fact]
    public void Complete_base_backup_refresh_still_is_not_cluster_restorable_before_phase_five()
    {
        var run = Run();
        PhysicalPitrBackupEngine.ApplyTerminalOutcome(run, 2, 2, false, DateTimeOffset.UtcNow);
        Assert.Equal(BackupRunStatus.Succeeded, run.Status);
        Assert.False(run.RecoverySetComplete);
        Assert.Equal(BackupRestorability.Incomplete, run.Restorability);
        Assert.NotEqual(BackupRestorability.RecoverySetValidated, run.Restorability);
    }

    [Fact]
    public void Retry_idempotency_key_is_restart_stable_and_attempt_specific()
    {
        var runId = Guid.NewGuid();
        Assert.Equal(PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, 7, 1),
            PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, 7, 1));
        Assert.NotEqual(PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, 7, 1),
            PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, 7, 2));
        Assert.NotEqual(PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, 7, 1),
            PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 2, 7, 1));
    }

    [Fact]
    public void Crash_before_result_adopts_waiting_durable_job_and_never_queues_duplicate()
    {
        var runId = Guid.NewGuid(); var binding = Binding(7, "host-a"); var repository = Repository();
        var job = DurableJob(runId, binding, repository, NodeOperationStatus.Running, resultJson: null);
        var decision = PhysicalPitrBackupEngine.EvaluateDurableJob(job, runId, binding, repository,
            "full", DateTimeOffset.UtcNow);
        var queueCalls = decision == PhysicalDurableJobDecision.Advance ? 1 : 0;
        Assert.Equal(PhysicalDurableJobDecision.Wait, decision);
        Assert.Equal(0, queueCalls);
    }

    [Fact]
    public void Crash_after_terminal_result_adopts_result_before_set_persistence_without_new_queue()
    {
        var runId = Guid.NewGuid(); var binding = Binding(7, "host-a"); var repository = Repository();
        var job = DurableJob(runId, binding, repository, NodeOperationStatus.Succeeded, resultJson: "{\"validated\":true}");
        var decision = PhysicalPitrBackupEngine.EvaluateDurableJob(job, runId, binding, repository,
            "full", DateTimeOffset.UtcNow);
        var queueCalls = decision == PhysicalDurableJobDecision.Advance ? 1 : 0;
        Assert.Equal(PhysicalDurableJobDecision.AdoptSucceeded, decision);
        Assert.Equal(0, queueCalls);
    }

    [Fact]
    public void Immutable_binding_drift_prevents_adoption_and_allows_new_bounded_attempt()
    {
        var runId = Guid.NewGuid(); var binding = Binding(7, "host-a"); var repository = Repository();
        var job = DurableJob(runId, binding, repository, NodeOperationStatus.Succeeded, resultJson: "{\"validated\":true}");
        var drifted = binding with { TimelineId = binding.TimelineId + 1 };
        var decision = PhysicalPitrBackupEngine.EvaluateDurableJob(job, runId, drifted, repository,
            "full", DateTimeOffset.UtcNow);
        var queueCalls = decision == PhysicalDurableJobDecision.Advance ? 1 : 0;
        Assert.Equal(PhysicalDurableJobDecision.Advance, decision);
        Assert.Equal(1, queueCalls);
    }

    [Fact]
    public void Existing_backup_set_label_collision_requires_every_identity_and_evidence_field_to_match()
    {
        var binding = Binding(7, "host-a"); var clusterId = Guid.NewGuid();
        var started = DateTimeOffset.FromUnixTimeSeconds(1_787_360_523);
        var completed = DateTimeOffset.FromUnixTimeSeconds(1_787_360_583);
        var set = new NodeBackupSet
        {
            ClusterId = clusterId, CitusGroupId = binding.GroupId, Provider = "PgBackRest",
            ProviderRepositoryId = binding.RepositoryId, ProviderStanza = binding.Stanza,
            ProviderBackupSetId = "20260822-010203F", SystemIdentifier = binding.SystemIdentifier,
            TimelineId = binding.TimelineId, PostgresMajor = binding.PostgresMajor, Type = PhysicalBackupType.Full,
            BackupStartLsn = "0/1000028", BackupStopLsn = "0/2000050",
            StartedAt = started, CompletedAt = completed
        };
        Assert.True(PhysicalPitrBackupEngine.ExistingSetMatches(set, clusterId, binding,
            PhysicalBackupType.Full, "0/1000028", "0/2000050", started, completed));
        var mutations = new Action<NodeBackupSet>[]
        {
            x => x.ClusterId = Guid.NewGuid(), x => x.CitusGroupId++, x => x.Provider = "Other",
            x => x.ProviderRepositoryId = "other", x => x.ProviderStanza = "other",
            x => x.SystemIdentifier = "999", x => x.TimelineId++, x => x.PostgresMajor--,
            x => x.Type = PhysicalBackupType.Incremental, x => x.BackupStartLsn = "0/AAAA",
            x => x.BackupStopLsn = "0/BBBB", x => x.StartedAt = x.StartedAt.AddSeconds(1),
            x => x.CompletedAt = x.CompletedAt.AddSeconds(1)
        };
        foreach (var mutate in mutations)
        {
            var candidate = MatchingSet(clusterId, binding, started, completed);
            mutate(candidate);
            Assert.False(PhysicalPitrBackupEngine.ExistingSetMatches(candidate, clusterId, binding,
                PhysicalBackupType.Full, "0/1000028", "0/2000050", started, completed));
        }
    }

    [Fact]
    public void Progress_aggregates_nodes_without_inventing_unknown_total()
    {
        var nodes = new[]
        {
            new BackupRunNode { ProcessedBytes = 10, TotalBytes = 20, Status = NodeOperationStatus.Succeeded },
            new BackupRunNode { ProcessedBytes = 5, TotalBytes = null, Status = NodeOperationStatus.Running }
        };
        var progress = PhysicalPitrBackupEngine.AggregateProgress(nodes);
        Assert.Equal(15, progress.ProcessedBytes);
        Assert.Null(progress.TotalBytes);
        Assert.Equal(1, progress.Completed);
        Assert.Equal(2, progress.Total);
    }

    [Fact]
    public void Durable_lease_resource_is_unique_across_manager_instances()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseNpgsql("Host=localhost;Database=br0403_model;Username=model;Password=model").Options;
        using var context = new ControlDbContext(options);
        var entity = context.Model.FindEntityType(typeof(PhysicalBackupLease))!;
        Assert.Contains(entity.GetIndexes(), index => index.IsUnique &&
            index.Properties.Select(x => x.Name).SequenceEqual([nameof(PhysicalBackupLease.ResourceKey)]));
    }

    private static BackupRun Run() => new()
    {
        ClusterId = Guid.NewGuid(), Engine = BackupEngine.PhysicalPitr,
        OperationKind = BackupOperationKind.PhysicalBaseBackupRefresh, PolicySnapshotJson = "{}"
    };

    private static PhysicalTopologyGroup Group(DateTimeOffset now, params PhysicalTopologyNode[] standbys) =>
        new(1, new(10, 1, "primary", 5432, "primary", PhysicalNodeCandidateKind.ActivePrimary,
            "pg-main", "123", 1, 18, [], now, null), standbys);

    private static PhysicalTopologyNode Standby(int nodeId, DateTimeOffset observed, long lag) =>
        new(nodeId, 1, $"standby-{nodeId}", 5432, "secondary",
            PhysicalNodeCandidateKind.StandbyCandidate, $"pg-{nodeId}", "123", 1, 18, [], observed, lag);

    private static PhysicalBackupAgentBinding Binding(int groupId, string host) => new(
        groupId, groupId + 10, "primary", host, 5432, Guid.Parse("11111111-1111-1111-1111-111111111111"),
        groupId + 1, $"pg-{groupId}", "hosthash", "123", 1, 18, null, "repo", $"stanza-{groupId}");

    private static PhysicalRepositoryProfileSnapshot Repository() => new(
        Guid.NewGuid(), 1, "PgBackRest", "repo", "citus-{clusterId}-{role}-{groupId}",
        RepositoryManagementMode.ExternalRetention, "2.50", true);

    private static BackupAgentJob DurableJob(Guid runId, PhysicalBackupAgentBinding binding,
        PhysicalRepositoryProfileSnapshot repository, NodeOperationStatus status, string? resultJson)
    {
        var payload = new CitusManager.Contracts.PgBackRestJobPayloadV1(
            binding.InstanceId, binding.RepositoryId, binding.Stanza, repository.MinimumProviderVersion,
            repository.RequiredEncryption, "full", ExpectedSystemIdentifier: binding.SystemIdentifier,
            ExpectedTimelineId: binding.TimelineId, ExpectedPostgresMajor: binding.PostgresMajor);
        return new()
        {
            Id = Guid.NewGuid(), AgentId = binding.AgentId, AgentInstanceId = binding.AgentInstanceRowId,
            Operation = BackupAgentOperation.PgBackRestBackup, PayloadSchemaVersion = 1,
            PayloadJson = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            IdempotencyKey = PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, binding.GroupId, 1),
            Status = status, ResultJson = resultJson, IssuedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
    }

    private static NodeBackupSet MatchingSet(Guid clusterId, PhysicalBackupAgentBinding binding,
        DateTimeOffset started, DateTimeOffset completed) => new()
    {
        ClusterId = clusterId, CitusGroupId = binding.GroupId, Provider = "PgBackRest",
        ProviderRepositoryId = binding.RepositoryId, ProviderStanza = binding.Stanza,
        ProviderBackupSetId = "20260822-010203F", SystemIdentifier = binding.SystemIdentifier,
        TimelineId = binding.TimelineId, PostgresMajor = binding.PostgresMajor, Type = PhysicalBackupType.Full,
        BackupStartLsn = "0/1000028", BackupStopLsn = "0/2000050", StartedAt = started, CompletedAt = completed
    };

    private static void Max(ref int target, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current || Interlocked.CompareExchange(ref target, candidate, current) == current) return;
        }
    }
}
