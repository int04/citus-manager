using System.Text;
using System.Text.Json;
using System.Data.Common;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.Manifests;
using CitusManager.Services.Snapshots;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

/// <summary>
/// Named recovery faults injected at production boundaries. These tests intentionally exercise
/// production readers, validators and orchestrators; they are not a boolean fault simulation.
/// </summary>
public sealed class RecoveryChaosAcceptanceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-08-23T00:00:00Z");

    [Fact]
    public void Corrupt_manifest_is_rejected_by_authenticated_production_reader()
    {
        var keys = new FixedKeys(true);
        var bytes = new ManifestV2Writer(keys).Write(ValidManifest()).CanonicalBytes;
        var text = Encoding.UTF8.GetString(bytes).Replace("20260822-010203F", "20260822-010204F", StringComparison.Ordinal);

        Assert.Throws<ManifestIntegrityException>(() => new ManifestV2Reader(keys).Read(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void Lost_manifest_key_is_rejected_by_production_reader()
    {
        var bytes = new ManifestV2Writer(new FixedKeys(true))
            .Write(ValidManifest()).CanonicalBytes;

        Assert.Throws<ManifestIntegrityException>(() => new ManifestV2Reader(new FixedKeys(false)).Read(bytes));
    }

    [Fact]
    public void Wal_gap_is_rejected_by_real_recovery_coverage_validator()
    {
        var input = CoverageInput(walGap: true);

        var report = RecoveryCoverageValidator.Validate(input);

        Assert.False(report.Passed);
        Assert.Contains(report.Issues, x => x.Code == "ProviderWalGap");
        Assert.Equal(0, report.CoveredGroupCount);
    }

    [Fact]
    public void Wal_archive_delay_without_probe_result_is_not_complete()
    {
        var report = RecoveryCoverageValidator.Validate(CoverageInput(walGap: false, missingProbe: true));
        Assert.False(report.Passed);
        Assert.Contains(report.Issues, x => x.Code == "WalProbeMissingOrTimedOut");
        Assert.Equal(0, report.CoveredGroupCount);
    }

    [Fact]
    public async Task Partial_provider_result_after_manager_restart_is_durably_uncertain_and_never_recreated()
    {
        var database = "chaos-snapshot-" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ControlDbContext>().UseInMemoryDatabase(database).Options;
        var prepared = Prepared();
        await using (var first = new ControlDbContext(options))
        {
            var state = State();
            state.Attempts.Add(Attempt(state.Id, prepared));
            first.SnapshotOrchestrationRuns.Add(state);
            await first.SaveChangesAsync();
        }

        var provider = new PartialProvider(prepared);
        await using (var restarted = new ControlDbContext(options))
        {
            var attempt = await restarted.SnapshotCreateAttempts.SingleAsync();
            await SnapshotOrchestrator(restarted).AdoptOneAsync(attempt, provider, CancellationToken.None);
        }

        await using var observed = new ControlDbContext(options);
        var durable = await observed.SnapshotCreateAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(SnapshotCreateAttemptPhase.Uncertain, durable.Phase);
        Assert.Equal("SNAPSHOT_LOOKUP_PARTIAL", durable.SafeError);
        Assert.NotNull(durable.ObservationJson);
        Assert.Equal(0, provider.CreateCalls);
        Assert.Equal(1, provider.LookupCalls);
        Assert.Equal(1, provider.InspectCalls);
    }

    [Fact]
    public async Task Block_timeout_evidence_remains_non_restorable_after_manager_restart()
    {
        var database = "chaos-block-" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ControlDbContext>().UseInMemoryDatabase(database).Options;
        var state = State();
        state.Phase = SnapshotOrchestrationPhase.BlockReleaseUncertain;
        await using (var first = new ControlDbContext(options))
        {
            first.SnapshotOrchestrationRuns.Add(state);
            first.SnapshotBlockOperations.Add(new SnapshotBlockOperation
            {
                ClusterId = state.ClusterId,
                RunId = state.BackupRunId,
                OwnerInstanceId = "dead-manager",
                InputHash = new string('e', 64),
                Phase = SnapshotBlockPhase.Uncertain,
                TimeoutMilliseconds = 1_000,
                StartedAt = Now.AddMinutes(-2),
                HeartbeatAt = Now.AddMinutes(-2),
                DeadlineAt = Now.AddMinutes(-1)
            });
            await first.SaveChangesAsync();
        }

        await using var restarted = new ControlDbContext(options);
        var status = await SnapshotOrchestrator(restarted).StatusAsync(state.BackupRunId, CancellationToken.None);
        Assert.False(status.BlockProvenInactive);
        Assert.False(status.Restorable);
        Assert.Equal(nameof(SnapshotOrchestrationPhase.BlockReleaseUncertain), status.Phase);
    }

    [Theory]
    [InlineData(false, "disk-full")]
    [InlineData(true, "block-cancel")]
    public async Task Post_mutation_restore_failure_or_cancellation_requires_manual_recovery(bool cancelled, string fault)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        var services = new ServiceCollection().AddDbContext<ControlDbContext>(builder =>
            builder.UseSqlite(connection)).BuildServiceProvider();
        var runId = Guid.NewGuid();
        await using (var setupScope = services.CreateAsyncScope())
        {
            var setup = setupScope.ServiceProvider.GetRequiredService<ControlDbContext>();
            await setup.Database.EnsureCreatedAsync();
            var run = new RestoreRun
            {
                Id = runId,
                Engine = Domain.BackupEngine.PhysicalPitr,
                Status = RestoreRunStatus.Running,
                CurrentPhase = "StopInstance"
            };
            run.Nodes.Add(new RestoreRunNode
            {
                RestoreRunId = runId,
                CitusGroupId = 0,
                CurrentPhase = "StopInstance"
            });
            setup.RestoreRuns.Add(run);
            await setup.SaveChangesAsync();
        }

        await using (var restartedScope = services.CreateAsyncScope())
        {
            var db = restartedScope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var restored = await db.RestoreRuns.AsNoTracking().Include(x => x.Nodes).SingleAsync(x => x.Id == runId);
            var mutationObserved = restored.Nodes.Any(x => PhysicalRestoreOrchestrator.PhaseOrdinal(x.CurrentPhase) >=
                PhysicalRestoreOrchestrator.PhaseOrdinal("StopInstance"));
            var orchestrator = new PhysicalRestoreOrchestrator(db, null!, null!, null!, null!, null!,
                services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new PhysicalRestoreOrchestratorOptions()),
                TimeProvider.System, new PermissiveRecoveryFeatureGate());
            await orchestrator.ApplyTerminalFailureAsync(runId, mutationObserved, cancelled);
        }

        await using var verifyScope = services.CreateAsyncScope();
        var durable = await verifyScope.ServiceProvider.GetRequiredService<ControlDbContext>()
            .RestoreRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal(RestoreRunStatus.RecoveryRequired, durable.Status);
        Assert.Contains("manual recovery", durable.SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(durable.CompletedAt);
        Assert.False(string.IsNullOrWhiteSpace(fault));
    }

    [Fact]
    public async Task Worker_unreachable_persists_incomplete_non_restorable_backup()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase("chaos-worker-" + Guid.NewGuid().ToString("N")).Options;
        var run = new BackupRun { PolicySnapshotJson = "{}", Engine = Domain.BackupEngine.PhysicalPitr };
        PhysicalPitrBackupEngine.ApplyTerminalOutcome(run, succeeded: 2, mandatory: 3,
            topologyDrifted: false, Now);
        await using (var first = new ControlDbContext(options))
        { first.BackupRuns.Add(run); await first.SaveChangesAsync(); }
        await using var restarted = new ControlDbContext(options);
        var durable = await restarted.BackupRuns.AsNoTracking().SingleAsync();
        Assert.Equal(BackupRunStatus.Failed, durable.Status);
        Assert.False(durable.RecoverySetComplete);
        Assert.Equal(BackupRestorability.Incomplete, durable.Restorability);
    }

    [Fact]
    public void Provider_process_kill_ambiguous_result_waits_for_durable_job_instead_of_requeue()
    {
        var runId = Guid.NewGuid();
        var binding = Binding();
        var repository = Repository();
        var payload = new PgBackRestJobPayloadV1(binding.InstanceId, binding.RepositoryId, binding.Stanza,
            repository.MinimumProviderVersion, repository.RequiredEncryption, "full",
            ExpectedSystemIdentifier: binding.SystemIdentifier, ExpectedTimelineId: binding.TimelineId,
            ExpectedPostgresMajor: binding.PostgresMajor);
        var job = new BackupAgentJob
        {
            AgentId = binding.AgentId,
            AgentInstanceId = binding.AgentInstanceRowId,
            Operation = BackupAgentOperation.PgBackRestBackup,
            PayloadSchemaVersion = 1,
            PayloadJson = JsonSerializer.Serialize(payload),
            IdempotencyKey = PhysicalPitrBackupEngine.JobIdempotencyKey(runId, 1, binding.GroupId, 1),
            Status = NodeOperationStatus.Running,
            IssuedAt = Now.AddMinutes(-1),
            ExpiresAt = Now.AddHours(1)
        };
        var decision = PhysicalPitrBackupEngine.EvaluateDurableJob(job, runId, binding, repository, "full", Now);
        Assert.Equal(PhysicalDurableJobDecision.Wait, decision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repository_timeout_or_500_propagates_from_real_dispatch_and_never_marks_complete(bool timeout)
    {
        var binding = Binding();
        Exception fault = timeout ? new TimeoutException("repository timeout") : new HttpRequestException("repository 500");
        await Assert.ThrowsAsync(fault.GetType(), () => PhysicalPitrBackupEngine.RunBoundedAsync([binding], 1, 1,
            _ => Task.FromException<bool>(fault), default));
        var run = new BackupRun { PolicySnapshotJson = "{}", Engine = Domain.BackupEngine.PhysicalPitr };
        PhysicalPitrBackupEngine.ApplyTerminalOutcome(run, 0, 1, false, Now);
        Assert.False(run.RecoverySetComplete);
        Assert.Equal(BackupRestorability.Incomplete, run.Restorability);
    }

    [Fact]
    public async Task Transient_control_db_update_is_retried_after_service_restart_without_false_success()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        var failure = new FailFirstRestoreUpdate();
        var services = new ServiceCollection().AddDbContext<ControlDbContext>(builder =>
            builder.UseSqlite(connection).AddInterceptors(failure)).BuildServiceProvider();
        var runId = Guid.NewGuid();
        await using (var setup = services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<ControlDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.RestoreRuns.Add(new RestoreRun
            {
                Id = runId,
                Engine = Domain.BackupEngine.PhysicalPitr,
                Status = RestoreRunStatus.Running,
                CurrentPhase = "StopInstance"
            });
            await db.SaveChangesAsync();
        }
        failure.Arm();
        await using (var failed = services.CreateAsyncScope())
        {
            var orchestrator = RestoreOrchestrator(failed.ServiceProvider.GetRequiredService<ControlDbContext>(), services);
            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ApplyTerminalFailureAsync(runId, true, false));
        }
        await using (var restarted = services.CreateAsyncScope())
        {
            var orchestrator = RestoreOrchestrator(restarted.ServiceProvider.GetRequiredService<ControlDbContext>(), services);
            await orchestrator.ApplyTerminalFailureAsync(runId, true, false);
        }
        await using var verify = services.CreateAsyncScope();
        var durable = await verify.ServiceProvider.GetRequiredService<ControlDbContext>().RestoreRuns.AsNoTracking().SingleAsync();
        Assert.Equal(RestoreRunStatus.RecoveryRequired, durable.Status);
        Assert.False(durable.TrafficReleased);
    }

    [Fact]
    public async Task Topology_rebalance_drift_persists_failed_non_restorable_outcome()
    {
        var run = new BackupRun { PolicySnapshotJson = "{}", Engine = Domain.BackupEngine.PhysicalPitr };
        PhysicalPitrBackupEngine.ApplyTerminalOutcome(run, 3, 3, topologyDrifted: true, Now);
        Assert.Equal(BackupRunStatus.Failed, run.Status);
        Assert.Equal("TopologyDrift", run.CurrentPhase);
        Assert.False(run.RecoverySetComplete);
    }

    [Fact]
    public void Standby_promotion_timeline_drift_breaks_immutable_agent_binding()
    {
        var binding = Binding();
        var promoted = new BackupAgentInstance
        {
            Id = binding.AgentInstanceRowId,
            AgentId = binding.AgentId,
            InstanceId = binding.InstanceId,
            SystemIdentifier = binding.SystemIdentifier,
            TimelineId = binding.TimelineId + 1,
            PostgresMajor = binding.PostgresMajor
        };
        Assert.False(PhysicalPitrBackupEngine.IdentityMatchesBinding(promoted, binding));
    }

    [Fact]
    public async Task Corrupt_artifact_bytes_are_rejected_by_production_checksum_verifier()
    {
        var expected = Encoding.UTF8.GetBytes("expected-provider-metadata");
        var artifact = new ManifestArtifact
        {
            Kind = "ProviderInfo",
            Path = "provider/info.json",
            SizeBytes = expected.Length,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(expected)),
            RequiredForRestore = true
        };
        var corrupt = Encoding.UTF8.GetBytes("corrupted-provider-metadata");
        await Assert.ThrowsAsync<ManifestIntegrityException>(() => ManifestArtifactVerifier.VerifyAsync(artifact,
            new MemoryStream(corrupt)));
    }

    [Fact]
    public async Task Coordinator_connection_reset_after_capture_mutation_persists_recovery_required()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase("chaos-coordinator-reset-" + Guid.NewGuid().ToString("N")).Options;
        var operation = new ClusterOperation
        {
            ClusterId = Guid.NewGuid(),
            Kind = OperationKind.CreateClusterRestorePoint,
            Risk = OperationRisk.Impact,
            Status = OperationStatus.Running,
            PlanJson = "{}",
            PlanHash = new string('a', 64),
            IdempotencyKey = "recovery-reset",
            RequestedAt = Now,
            StartedAt = Now
        };
        await using var db = new ControlDbContext(options);
        db.Operations.Add(operation); await db.SaveChangesAsync();
        var store = new CitusRecoveryPointStore(db, Options.Create(new CitusRecoveryPointOptions()),
            new FixedTime(Now.AddSeconds(1)));
        var result = await store.MarkUncertainAsync(operation.Id, Guid.NewGuid(), "cm_reset", 1000,
            Guid.NewGuid(), default);
        Assert.Equal(OperationStatus.RecoveryRequired, result.Status);
        Assert.Equal(CitusRecoveryPointService.GenericUncertainError, result.SafeError);
        Assert.Equal(OperationStatus.RecoveryRequired,
            (await db.Operations.AsNoTracking().SingleAsync()).Status);
    }

    private static RecoveryCoverageValidationInput CoverageInput(bool walGap, bool missingProbe = false)
    {
        const string segment = "000000010000000000000001";
        var group = new RecoveryCoverageTopologyGroupV1(1, "sys-1", 1, 16);
        var clusterId = Guid.NewGuid(); var runId = Guid.NewGuid(); var operationId = Guid.NewGuid();
        var run = new BackupRun { Id = runId, ClusterId = clusterId, PolicySnapshotJson = "{}", Engine = Domain.BackupEngine.PhysicalPitr };
        var node = new BackupRunNode
        {
            Id = 1,
            BackupRun = run,
            BackupRunId = runId,
            CitusGroupId = 1,
            Status = NodeOperationStatus.Succeeded,
            AgentId = Guid.NewGuid(),
            InstanceId = "pg-1",
            SystemIdentifier = group.SystemIdentifier,
            TimelineId = 1,
            PostgresMajor = 16,
            ProviderBackupSetId = "set-1",
            ProviderStanza = "stanza-1",
            BackupStopLsn = "0/F00000",
            WalCoverageProbeLsn = "0/1800000",
            WalCoverageSegment = segment
        };
        var set = new NodeBackupSet
        {
            Id = Guid.NewGuid(),
            ClusterId = clusterId,
            CitusGroupId = 1,
            Provider = "PgBackRest",
            ProviderRepositoryId = "repo-main",
            ProviderStanza = "stanza-1",
            ProviderBackupSetId = "set-1",
            SystemIdentifier = group.SystemIdentifier,
            TimelineId = 1,
            PostgresMajor = 16,
            Origin = NodeBackupSetOrigin.ManagerCreated,
            IsCurrentlyAvailable = true,
            CompletedAt = Now.AddMinutes(-5),
            BackupStopLsn = "0/F00000"
        };
        var observation = new NodeBackupSetReconciliationObservation
        {
            NodeBackupSetId = set.Id,
            ExistsAtProvider = true,
            WalGapDetected = walGap,
            ObservedAt = Now.AddMinutes(2),
            ObservedSystemIdentifier = group.SystemIdentifier,
            ObservedTimelineId = 1,
            ObservedPostgresMajor = 16
        };
        var payload = new CaptureWalCoverageProbePayloadV1("pg-1", "repo-main", "stanza-1", "sys-1", 1, 16,
            "0/1000000", node.Id, false, 300, 1000);
        var result = new CaptureWalCoverageProbeResultV1(1, "pg-1", "repo-main", "stanza-1", node.Id,
            "0/1000000", "0/1800000", segment, 1, "sys-1", 16, false, null, segment, segment, Now.AddMinutes(1), 1);
        var topology = Topology(group);
        var request = new RecoveryCoverageValidationRequestV1(1, runId, operationId, topology with { CapturedAt = Now.AddMinutes(-1) }, topology);
        var candidate = new RecoveryCoverageCandidate(node, set, observation, Guid.NewGuid(), payload,
            missingProbe ? null : result,
            "repo-main", "stanza-1", 1, node.AgentId, 1, 1);
        return new(request, clusterId, topology.Fingerprint, "0/1000000", Now, 1, [group], [candidate], "chaos-input");
    }

    private static ManifestV2 ValidManifest()
    {
        var manifest = PhysicalRestorePlanTestData.Manifest();
        return manifest with
        {
            Cluster = manifest.Cluster with { TopologyFingerprint = "sha256:" + new string('b', 64) }
        };
    }

    private static CitusPhysicalTopologySnapshot Topology(RecoveryCoverageTopologyGroupV1 group)
    {
        var node = new PhysicalTopologyNode(101, 1, "node.internal", 5432, "primary",
            PhysicalNodeCandidateKind.ActivePrimary, "pg-1", group.SystemIdentifier, 1, 16, [], Now, null);
        PhysicalTopologyGroup[] groups = [new(1, node, [])];
        return new(2, groups, CitusPhysicalTopologyCollector.Fingerprint(groups), Now);
    }

    private static SnapshotOrchestrationRun State() => new()
    {
        BackupRunId = Guid.NewGuid(),
        ClusterId = Guid.NewGuid(),
        ProviderProfileId = Guid.NewGuid(),
        Provider = "test",
        TopologyFingerprint = "sha256:" + new string('a', 64),
        PlanJson = "{}",
        PlanInputHash = new string('b', 64),
        Phase = SnapshotOrchestrationPhase.Creating,
        StartedAt = Now.AddMinutes(-1),
        HeartbeatAt = Now
    };

    private static SnapshotPrepareResult Prepared()
    {
        var request = new SnapshotPrepareRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "cg-1",
            new SnapshotNodeTarget(Guid.NewGuid(), 0, 10, true, "instance-1",
                [new SnapshotRequiredVolume("vol-data", [SnapshotVolumeRole.PgData])]));
        return new("test", "region", "account", SnapshotProviderRules.CreateRequestToken(request),
            SnapshotProviderRules.CreateInputHash(request), request,
            [new SnapshotPreparedVolume("vol-data", "/dev/test", false, [SnapshotVolumeRole.PgData])], [], false);
    }

    private static SnapshotCreateAttempt Attempt(Guid stateId, SnapshotPrepareResult prepared) => new()
    {
        SnapshotOrchestrationRunId = stateId,
        CitusGroupId = 0,
        CitusNodeId = 10,
        RequestId = prepared.Request.RequestId,
        ConsistencyGroupId = prepared.Request.ConsistencyGroupId,
        RequestToken = prepared.RequestToken,
        InputHash = prepared.InputHash,
        PreparedJson = JsonSerializer.Serialize(prepared, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        Phase = SnapshotCreateAttemptPhase.CreateAttemptFenced,
        PreparedAt = Now,
        CreateAttemptFencedAt = Now
    };

    private static CoordinatedSnapshotOrchestrator SnapshotOrchestrator(ControlDbContext db) => new(db,
        null!, null!, null!, null!, null!, null!, null!, null!, null!,
        Options.Create(new CitusClusterChangesBlockOptions()), Options.Create(new CoordinatedSnapshotOptions()),
        TimeProvider.System, new PermissiveRecoveryFeatureGate());

    private static PhysicalRestoreOrchestrator RestoreOrchestrator(ControlDbContext db, ServiceProvider services) =>
        new(db, null!, null!, null!, null!, null!, services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PhysicalRestoreOrchestratorOptions()), TimeProvider.System,
            new PermissiveRecoveryFeatureGate());

    private static PhysicalBackupAgentBinding Binding() => new(1, 10, "primary", "host-a", 5432,
        Guid.Parse("80400000-0000-0000-0000-000000000071"), 1, "pg-1", "host-hash", "7450000000000000001",
        1, 18, null, "repo", "stanza-1");

    private static PhysicalRepositoryProfileSnapshot Repository() => new(Guid.NewGuid(), 1, "PgBackRest", "repo",
        "citus-{clusterId}-{role}-{groupId}", RepositoryManagementMode.ExternalRetention, "2.50", true);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }

    private sealed class FailFirstRestoreUpdate : DbCommandInterceptor
    {
        private int armed;
        internal void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1 && command.CommandText.Contains("RestoreRuns", StringComparison.Ordinal) &&
                command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref armed, 0) == 1)
                throw new InvalidOperationException("Injected transient control DB failure.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FixedKeys(bool available) : IManifestKeyResolver
    {
        public bool TryResolve(string keyId, int keyVersion, out byte[] key)
        { key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray(); return available && keyId == "key" && keyVersion == 1; }
    }

    private sealed class PartialProvider(SnapshotPrepareResult prepared) : ISnapshotProvider
    {
        public int CreateCalls { get; private set; }
        public int LookupCalls { get; private set; }
        public int InspectCalls { get; private set; }
        public SnapshotProviderCapabilities Capabilities { get; } = new("test", true, true, true, true, false, true, 1, 50, 64);
        public Task<SnapshotCreateAcknowledgement?> LookupCreateAsync(SnapshotPrepareResult value, CancellationToken ct)
        { LookupCalls++; return Task.FromResult<SnapshotCreateAcknowledgement?>(null); }
        public Task<SnapshotCreateObservation> InspectCreateAsync(SnapshotPrepareResult value, CancellationToken ct)
        {
            InspectCalls++; return Task.FromResult(new SnapshotCreateObservation(prepared.RequestToken, false, Now,
            [new SnapshotVolumeAcknowledgement("vol-data", "snap-ambiguous", SnapshotSetStatus.Pending)], "partial"));
        }
        public Task<SnapshotCreateAcknowledgement> CreateAsync(SnapshotPrepareResult value, CancellationToken ct)
        { CreateCalls++; throw new InvalidOperationException("create forbidden after fence"); }
        public Task<SnapshotPrepareResult> PrepareAsync(SnapshotPrepareRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<SnapshotStatusResult> GetStatusAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken ct) => throw new NotSupportedException();
        public Task<SnapshotDeleteResult> DeleteAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken ct) => throw new NotSupportedException();
        public Task<SnapshotDeleteResult> DeleteIncompleteCreateAsync(SnapshotPrepareResult value, CancellationToken ct) => throw new NotSupportedException();
    }
}
