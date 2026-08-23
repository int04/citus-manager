using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRecoveryPointManifestTests
{
    [Fact]
    public void Commit_identity_is_deterministic_for_exact_same_evidence_and_idempotency_key()
    {
        var fixture = Valid();
        var firstHash = PhysicalRecoveryPointManifestService.CommitInputHash(fixture.Request, fixture.Report);
        var secondHash = PhysicalRecoveryPointManifestService.CommitInputHash(fixture.Request, fixture.Report);

        Assert.Equal(firstHash, secondHash);
        Assert.Equal(PhysicalRecoveryPointManifestService.DeterministicGuid(firstHash),
            PhysicalRecoveryPointManifestService.DeterministicGuid(secondHash));
        Assert.Equal(64, firstHash.Length);
    }

    [Fact]
    public void Different_idempotency_or_validation_evidence_cannot_alias_an_immutable_point()
    {
        var fixture = Valid();
        var original = PhysicalRecoveryPointManifestService.CommitInputHash(fixture.Request, fixture.Report);
        var otherKey = PhysicalRecoveryPointManifestService.CommitInputHash(
            fixture.Request with { IdempotencyKey = "other" }, fixture.Report);
        var otherEvidence = PhysicalRecoveryPointManifestService.CommitInputHash(
            fixture.Request, fixture.Report with { InputSha256 = new string('b', 64) });

        Assert.NotEqual(original, otherKey);
        Assert.NotEqual(original, otherEvidence);
        Assert.NotEqual(PhysicalRecoveryPointManifestService.DeterministicGuid(original),
            PhysicalRecoveryPointManifestService.DeterministicGuid(otherEvidence));
    }

    [Fact]
    public void Manifest_path_is_cluster_scoped_normalized_and_contains_no_user_input()
    {
        var cluster = Guid.NewGuid(); var point = Guid.NewGuid();
        var path = PhysicalRecoveryPointManifestService.ManifestPath(cluster, point);

        Assert.Equal($"clusters/{cluster:N}/recovery-points/{point:N}/manifest.v2.json", path);
        Assert.DoesNotContain("..", path, StringComparison.Ordinal);
        Assert.DoesNotContain('\\', path);
    }

    [Theory]
    [InlineData("../point")]
    [InlineData("point/escape")]
    [InlineData("UPPER")]
    [InlineData("")]
    [InlineData("point with space")]
    public void Capture_name_parser_rejects_adversarial_or_noncanonical_names(string name)
    {
        var json = JsonSerializer.Serialize(new { name });
        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointManifestService.ParseCaptureName(json));
    }

    [Fact]
    public void Capture_name_parser_accepts_manager_generated_safe_name()
    {
        Assert.Equal("cm_restore_20260822_a1b2", PhysicalRecoveryPointManifestService.ParseCaptureName(
            "{\"name\":\"cm_restore_20260822_a1b2\"}"));
    }

    [Fact]
    public void Only_exact_durable_passed_report_is_accepted()
    {
        var fixture = Valid();
        var detail = Detail(fixture.Report);

        var parsed = PhysicalRecoveryPointManifestService.ParsePassedReport(detail, fixture.Request);

        Assert.True(parsed.Passed);
        Assert.Equal(fixture.Report.InputSha256, parsed.InputSha256);
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("wrapper-hash")]
    [InlineData("cross-run")]
    [InlineData("cross-operation")]
    public void Tampered_or_cross_scope_validation_report_fails_closed(string mutation)
    {
        var fixture = Valid();
        var report = fixture.Report;
        object value = mutation switch
        {
            "kind" => new { kind = "Other", inputHash = report.InputSha256, report },
            "wrapper-hash" => new { kind = "RecoveryCoverageValidationReportV1", inputHash = new string('b', 64), report },
            "cross-run" => new { kind = "RecoveryCoverageValidationReportV1", inputHash = report.InputSha256,
                report = report with { BackupRunId = Guid.NewGuid() } },
            "cross-operation" => new { kind = "RecoveryCoverageValidationReportV1", inputHash = report.InputSha256,
                report = report with { RestorePointOperationId = Guid.NewGuid() } },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointManifestService.ParsePassedReport(
            JsonSerializer.Serialize(value, Web), fixture.Request));
    }

    [Fact]
    public void Existing_point_accepts_only_exact_id_hash_and_validated_status()
    {
        var hash = new string('a', 64); var id = PhysicalRecoveryPointManifestService.DeterministicGuid(hash);
        var point = Existing(id, hash);

        PhysicalRecoveryPointManifestService.EnsureExistingMatches(point, id, hash);
        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointManifestService.EnsureExistingMatches(point, Guid.NewGuid(), hash));
        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointManifestService.EnsureExistingMatches(point, id, new string('b', 64)));
        point.Restorability = BackupRestorability.Incomplete;
        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointManifestService.EnsureExistingMatches(point, id, hash));
    }

    [Theory]
    [InlineData(0, "key")]
    [InlineData(2, "key")]
    [InlineData(1, "")]
    [InlineData(1, "bad\nkey")]
    public void Invalid_commit_request_is_rejected_before_storage_work(int schemaVersion, string key)
    {
        var fixture = Valid();
        Assert.Throws<ArgumentException>(() => PhysicalRecoveryPointManifestService.ValidateRequest(
            fixture.Request with { SchemaVersion = schemaVersion, IdempotencyKey = key }));
    }

    [Fact]
    public void Configured_key_resolver_requires_exact_identity_version_and_at_least_256_bits()
    {
        var key = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backup:Manifest:KeyBase64"] = Convert.ToBase64String(key)
        }).Build();
        var resolver = new ConfiguredManifestKeyResolver(configuration);

        Assert.True(resolver.TryResolve(ConfiguredManifestKeyResolver.DefaultKeyId,
            ConfiguredManifestKeyResolver.DefaultKeyVersion, out var resolved));
        Assert.Equal(key, resolved);
        Assert.False(resolver.TryResolve("other", 1, out _));
        Assert.False(resolver.TryResolve(ConfiguredManifestKeyResolver.DefaultKeyId, 2, out _));
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("AQID")]
    public void Invalid_or_short_configured_manifest_key_fails_closed(string encoded)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backup:Manifest:KeyBase64"] = encoded
        }).Build();
        Assert.False(new ConfiguredManifestKeyResolver(configuration).TryResolve(
            ConfiguredManifestKeyResolver.DefaultKeyId, ConfiguredManifestKeyResolver.DefaultKeyVersion, out _));
    }

    [Fact]
    public void Fifty_node_report_has_stable_linear_commit_identity()
    {
        var fixture = Valid();
        var nodes = Enumerable.Range(0, 50).Select(i => fixture.Report.Nodes[0] with
        {
            CitusGroupId = i, BackupRunNodeId = i + 1, NodeBackupSetId = Guid.NewGuid(), WalProbeJobId = Guid.NewGuid(),
            ProviderBackupSetId = $"set-{i}", SystemIdentifier = $"sys-{i}"
        }).ToArray();
        var report = fixture.Report with { MandatoryGroupCount = 50, CoveredGroupCount = 50, Nodes = nodes };

        var hash = PhysicalRecoveryPointManifestService.CommitInputHash(fixture.Request, report);

        Assert.Equal(64, hash.Length);
        Assert.NotEqual(Guid.Empty, PhysicalRecoveryPointManifestService.DeterministicGuid(hash));
    }

    [Fact]
    public async Task Immutable_manifest_storage_reuses_exact_bytes_without_overwrite()
    {
        var path = "clusters/a/recovery-points/b/manifest.v2.json";
        var bytes = "signed-manifest"u8.ToArray();
        var inner = new MemoryStorage();
        await inner.WriteAsync(path, new MemoryStream(bytes), bytes.Length, "application/json", CancellationToken.None);
        var writes = inner.WriteCount;
        var guarded = new PhysicalRecoveryPointManifestService.ImmutableManifestStorage(inner, path, bytes);

        await guarded.WriteAsync(path, new MemoryStream(bytes), bytes.Length, "application/json", CancellationToken.None);

        Assert.Equal(writes, inner.WriteCount);
    }

    [Fact]
    public async Task Immutable_manifest_storage_rejects_tamper_and_wrong_path()
    {
        var path = "clusters/a/recovery-points/b/manifest.v2.json";
        var expected = "expected"u8.ToArray();
        var inner = new MemoryStorage();
        await inner.WriteAsync(path, new MemoryStream("tampered"u8.ToArray()), 8, "application/json", CancellationToken.None);
        var guarded = new PhysicalRecoveryPointManifestService.ImmutableManifestStorage(inner, path, expected);

        await Assert.ThrowsAsync<ManifestIntegrityException>(() => guarded.WriteAsync(
            path, new MemoryStream(expected), expected.Length, "application/json", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guarded.WriteAsync(
            "../escape", new MemoryStream(expected), expected.Length, "application/json", CancellationToken.None));
    }

    [Fact]
    public async Task Equal_coordinator_and_probe_lsn_is_valid_but_tampered_readback_stays_unadvertised_then_retries()
    {
        await using var fixture = await IntegrationFixture.CreateAsync(equalLsns: true);
        fixture.Storage.CorruptAtOpen = 2; // ArtifactCommitter verifies open #1; service readback sees corruption on #2.

        await Assert.ThrowsAsync<ManifestIntegrityException>(() => fixture.Service.CommitAsync(
            fixture.Request, CancellationToken.None));

        fixture.Db.ChangeTracker.Clear();
        var failedRun = await fixture.Db.BackupRuns.SingleAsync(x => x.Id == fixture.Request.BackupRunId);
        var failedCopy = await fixture.Db.BackupDestinationCopies.SingleAsync(x => x.BackupRunId == failedRun.Id);
        Assert.Empty(await fixture.Db.ClusterRecoveryPoints.ToArrayAsync());
        Assert.False(failedRun.RecoverySetComplete);
        Assert.NotEqual(BackupRestorability.RecoverySetValidated, failedRun.Restorability);
        Assert.False(failedCopy.ManifestCommitted);
        Assert.Equal(BackupCopyStatus.Failed, failedCopy.Status);
        Assert.Equal("Required manifest readback validation failed.", failedCopy.SafeError);

        fixture.Storage.CorruptAtOpen = 0;
        var committed = await fixture.Service.CommitAsync(fixture.Request, CancellationToken.None);

        fixture.Db.ChangeTracker.Clear();
        var recoveredRun = await fixture.Db.BackupRuns.SingleAsync(x => x.Id == fixture.Request.BackupRunId);
        var recoveredCopy = await fixture.Db.BackupDestinationCopies.SingleAsync(x => x.BackupRunId == recoveredRun.Id);
        Assert.Equal(BackupRestorability.RecoverySetValidated, recoveredRun.Restorability);
        Assert.True(recoveredRun.RecoverySetComplete);
        Assert.True(recoveredCopy.ManifestCommitted);
        Assert.Equal(BackupCopyStatus.Succeeded, recoveredCopy.Status);
        Assert.Equal("0/1000000", committed.CoordinatorRestorePointLsn);
        Assert.Equal("0/1000000", Assert.Single(committed.Nodes).WalCoverageProbeLsn);
    }

    [Fact]
    public async Task Misbound_coordinator_field_is_rejected_before_destination_write()
    {
        await using var fixture = await IntegrationFixture.CreateAsync(equalLsns: false,
            resultCoordinatorLsn: "0/3000000");

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.CommitAsync(
            fixture.Request, CancellationToken.None));

        Assert.Equal(0, fixture.Storage.WriteCount);
        Assert.Empty(await fixture.Db.ClusterRecoveryPoints.ToArrayAsync());
    }

    [Fact]
    public async Task Cancellation_during_required_readback_keeps_copy_non_success_and_point_unadvertised()
    {
        await using var fixture = await IntegrationFixture.CreateAsync(equalLsns: true);
        fixture.Storage.CancelAtOpen = 2;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.CommitAsync(
            fixture.Request, CancellationToken.None));

        fixture.Db.ChangeTracker.Clear();
        var run = await fixture.Db.BackupRuns.SingleAsync(x => x.Id == fixture.Request.BackupRunId);
        var copy = await fixture.Db.BackupDestinationCopies.SingleAsync(x => x.BackupRunId == run.Id);
        Assert.Empty(await fixture.Db.ClusterRecoveryPoints.ToArrayAsync());
        Assert.False(run.RecoverySetComplete);
        Assert.NotEqual(BackupRestorability.RecoverySetValidated, run.Restorability);
        Assert.False(copy.ManifestCommitted);
        Assert.Equal(BackupCopyStatus.Failed, copy.Status);
        Assert.Equal("Required manifest readback was cancelled before validation.", copy.SafeError);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static Fixture Valid()
    {
        var run = Guid.NewGuid(); var operation = Guid.NewGuid(); var cluster = Guid.NewGuid();
        var inputHash = new string('a', 64);
        var node = new RecoveryCoverageNodeEvidenceV1(1, 1, Guid.NewGuid(), Guid.NewGuid(), "repo", "stanza",
            "set", "sys", 1, 16, DateTimeOffset.Parse("2026-08-22T00:00:00Z"), "0/F00000",
            "0/1800000", "000000010000000000000001", DateTimeOffset.Parse("2026-08-22T01:01:00Z"));
        var report = new RecoveryCoverageValidationReportV1(1, run, operation, cluster,
            "sha256:" + new string('1', 64), "sha256:" + new string('1', 64), "0/1000000",
            DateTimeOffset.Parse("2026-08-22T01:00:00Z"), 1, 1, true, inputHash, [node], [],
            [new(1, 101, "worker.internal", 5432, "primary", "default", "sys", 1, 16)]);
        return new(new(1, run, operation, "idem-1"), report);
    }

    private static string Detail(RecoveryCoverageValidationReportV1 report) => JsonSerializer.Serialize(new
    {
        kind = "RecoveryCoverageValidationReportV1", inputHash = report.InputSha256, report
    }, Web);

    private static ClusterRecoveryPoint Existing(Guid id, string inputHash) => new()
    {
        Id = id, ClusterId = Guid.NewGuid(), BackupRunId = Guid.NewGuid(), Name = "point",
        Restorability = BackupRestorability.RecoverySetValidated,
        ManifestJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["x-commitInputSha256"] = inputHash })
    };

    private sealed record Fixture(CommitPhysicalRecoveryPointRequestV1 Request, RecoveryCoverageValidationReportV1 Report);

    private sealed class IntegrationFixture : IAsyncDisposable
    {
        private IntegrationFixture(ControlDbContext db, MemoryStorage storage,
            PhysicalRecoveryPointManifestService service, CommitPhysicalRecoveryPointRequestV1 request)
        { Db = db; Storage = storage; Service = service; Request = request; }

        public ControlDbContext Db { get; }
        public MemoryStorage Storage { get; }
        public PhysicalRecoveryPointManifestService Service { get; }
        public CommitPhysicalRecoveryPointRequestV1 Request { get; }

        public static async Task<IntegrationFixture> CreateAsync(bool equalLsns, string? resultCoordinatorLsn = null)
        {
            var options = new DbContextOptionsBuilder<ControlDbContext>()
                .UseInMemoryDatabase($"physical-manifest-{Guid.NewGuid():N}")
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
            var db = new ControlDbContext(options);
            var point = DateTimeOffset.Parse("2026-08-22T01:00:00Z");
            var clusterId = Guid.NewGuid(); var runId = Guid.NewGuid(); var operationId = Guid.NewGuid();
            var agentId = Guid.NewGuid(); var jobId = Guid.NewGuid(); var setId = Guid.NewGuid();
            var storageId = Guid.NewGuid(); const long nodeId = 41; const long agentInstanceId = 77;
            const string coordinatorLsn = "0/1000000";
            var probeLsn = equalLsns ? coordinatorLsn : "0/2000000";
            const string segment = "000000010000000000000001";
            var fingerprint = "sha256:" + new string('1', 64);
            var cluster = new ClusterProfile { Id = clusterId, Name = "test-cluster", Host = "coordinator.internal",
                Database = "postgres", CitusVersion = "14.0.0" };
            var repository = new PhysicalRepositoryProfileSnapshot(Guid.NewGuid(), 1, "PgBackRest", "repo-main",
                "citus-{clusterId}-{role}-{groupId}", RepositoryManagementMode.ExternalRetention, "2.55", true);
            var binding = new PhysicalBackupAgentBinding(0, 10, "primary", "coordinator.internal", 5432,
                agentId, agentInstanceId, "pg-main", "host-hash", "sys-1", 1, 16, null,
                "repo-main", "stanza-main");
            var plan = new PhysicalBackupExecutionPlanV1(1, runId, 1, clusterId, fingerprint,
                CitusManager.Domain.PhysicalBackupType.Full, CitusManager.Domain.BackupSourcePreference.PrimaryOnly,
                0, 300, 1, 1, repository, [binding], point.AddMinutes(-10));
            var node = new BackupRunNode { Id = nodeId, BackupRunId = runId, CitusGroupId = 0, CitusNodeId = 10,
                LogicalRole = "coordinator", SourceRole = "primary", AgentId = agentId, InstanceId = "pg-main",
                SystemIdentifier = "sys-1", TimelineId = 1, PostgresMajor = 16, Status = NodeOperationStatus.Succeeded,
                ProviderBackupSetId = "set-main", ProviderStanza = "stanza-main", BackupStartLsn = "0/E00000",
                BackupStopLsn = "0/F00000", WalCoverageProbeLsn = probeLsn, WalCoverageSegment = segment };
            var set = new NodeBackupSet { Id = setId, ClusterId = clusterId, CitusGroupId = 0,
                Provider = "PgBackRest", ProviderRepositoryId = "repo-main", ProviderStanza = "stanza-main",
                ProviderBackupSetId = "set-main", Type = CitusManager.Domain.PhysicalBackupType.Full,
                SystemIdentifier = "sys-1", TimelineId = 1, PostgresMajor = 16, BackupStartLsn = "0/E00000",
                BackupStopLsn = "0/F00000", StartedAt = point.AddHours(-1), CompletedAt = point.AddMinutes(-5),
                ProviderMetadataJson = "{}", Origin = NodeBackupSetOrigin.ManagerCreated, IsCurrentlyAvailable = true,
                LastReconciledAt = point.AddMinutes(2) };
            var payload = new CaptureWalCoverageProbePayloadV1("pg-main", "repo-main", "stanza-main", "sys-1", 1,
                16, coordinatorLsn, nodeId, false, 300, 1000);
            var result = new CaptureWalCoverageProbeResultV1(1, "pg-main", "repo-main", "stanza-main", nodeId,
                resultCoordinatorLsn ?? coordinatorLsn, probeLsn, segment, 1, "sys-1", 16, false, null,
                segment, segment, point.AddMinutes(1), 1);
            var evidence = new RecoveryCoverageNodeEvidenceV1(0, nodeId, setId, jobId, "repo-main", "stanza-main",
                "set-main", "sys-1", 1, 16, set.CompletedAt, "0/F00000", probeLsn, segment, result.CoveredAt);
            var report = new RecoveryCoverageValidationReportV1(1, runId, operationId, clusterId, fingerprint,
                fingerprint, coordinatorLsn, point, 1, 1, true, new string('a', 64), [evidence], [],
                [new(0, 10, "coordinator.internal", 5432, "primary", "default", "sys-1", 1, 16)]);
            var storageVersion = new StorageProfileVersion { StorageProfileId = storageId, Version = 1,
                Type = StorageType.Local, LocalSubdirectory = "test" };
            var run = new BackupRun { Id = runId, ClusterId = clusterId, Cluster = cluster,
                Status = BackupRunStatus.Succeeded, Engine = CitusManager.Domain.BackupEngine.PhysicalPitr,
                Restorability = BackupRestorability.Incomplete, RecoverySetComplete = false,
                MandatoryNodeGroupCount = 1, CompletedMandatoryNodeGroupCount = 1,
                PolicySnapshotJson = "{}", EnginePlanJson = JsonSerializer.Serialize(plan, Web), Nodes = [node],
                DestinationCopies = [new BackupDestinationCopy { StorageProfileId = storageId,
                    StorageProfileVersion = 1, ProtectedStorageSnapshot = JsonSerializer.Serialize(storageVersion, Web),
                    ObjectPrefix = $"clusters/{clusterId:N}/backups/{runId:N}" }] };
            var operation = new ClusterOperation { Id = operationId, ClusterId = clusterId,
                Kind = OperationKind.CreateClusterRestorePoint, Status = OperationStatus.Succeeded,
                PlanJson = "{}", PlanHash = "hash", StartedAt = point.AddSeconds(-1), CompletedAt = point.AddSeconds(2),
                ResultJson = JsonSerializer.Serialize(new { classification = "CaptureEvidenceOnly",
                    recoverySetValidated = false, coordinatorLsn, capturedAt = point, name = "cm_restore_equal_lsn" }, Web) };
            var storageProfile = new StorageProfile { Id = storageId, Name = "required", Type = StorageType.Local,
                CurrentVersion = 1, Versions = [storageVersion] };
            db.AddRange(cluster, run, set, operation, storageProfile,
                new BackupAgentRegistration { Id = agentId, HostId = "coordinator.internal", HostIdentityHash = "host-hash",
                    AgentVersion = "1.0.0", OperatingSystem = "test", CapabilitiesJson = "{}" },
                new BackupAgentJob { Id = jobId, AgentId = agentId, AgentInstanceId = agentInstanceId,
                    Operation = BackupAgentOperation.CaptureWalCoverageProbe, Status = NodeOperationStatus.Succeeded,
                    PayloadJson = JsonSerializer.Serialize(payload, Web), ResultJson = JsonSerializer.Serialize(result, Web),
                    IdempotencyKey = "probe", Nonce = "nonce", ExpiresAt = point.AddHours(1) },
                new BackupRunStep { BackupRunId = runId, Sequence = 1,
                    Name = RecoveryCoverageValidationService.StepName, Status = "EvidencePassed",
                    DetailJson = Detail(report), StartedAt = point, CompletedAt = point });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var storage = new MemoryStorage();
            var service = new PhysicalRecoveryPointManifestService(db, new ArtifactCommitter(),
                new FixedStorageFactory(storage), new IdentitySecrets(), new FixedManifestKey(),
                new AlwaysLeaseService(), new FixedTimeProvider(point.AddMinutes(2)));
            return new(db, storage, service, new(1, runId, operationId, "commit-1"));
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class MemoryStorage : IBackupStorageProvider
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public int WriteCount { get; private set; }
        public int OpenCount { get; private set; }
        public int CorruptAtOpen { get; set; }
        public int CancelAtOpen { get; set; }
        public string ProviderType => "Memory";
        public async Task WriteAsync(string key, Stream content, long contentLength, string contentType, CancellationToken cancellationToken)
        {
            using var memory = new MemoryStream(); await content.CopyToAsync(memory, cancellationToken);
            if (memory.Length != contentLength) throw new InvalidDataException();
            values[key] = memory.ToArray(); WriteCount++;
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
        {
            OpenCount++;
            if (CancelAtOpen == OpenCount) throw new OperationCanceledException("simulated readback cancellation");
            var bytes = values[key].ToArray();
            if (CorruptAtOpen == OpenCount && bytes.Length > 0) bytes[0] ^= 0x01;
            return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        }
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => Task.FromResult(values.ContainsKey(key));
        public Task DeleteAsync(string key, CancellationToken cancellationToken) { values.Remove(key); return Task.CompletedTask; }
        public Task TestConnectionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedStorageFactory(MemoryStorage storage) : IBackupStorageProviderFactory
    { public IBackupStorageProvider Create(StorageProfileVersion profileVersion) => storage; }

    private sealed class IdentitySecrets : IBackupSecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string protectedValue) => protectedValue;
        public string ProtectBytes(ReadOnlySpan<byte> value) => Convert.ToBase64String(value);
        public byte[] UnprotectBytes(string protectedValue) => Convert.FromBase64String(protectedValue);
    }

    private sealed class FixedManifestKey : IManifestKeyResolver
    {
        private static readonly byte[] Key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
        public bool TryResolve(string keyId, int keyVersion, out byte[] key)
        { key = Key.ToArray(); return keyId == ConfiguredManifestKeyResolver.DefaultKeyId && keyVersion == 1; }
    }

    private sealed class AlwaysLeaseService : IPhysicalBackupLeaseService
    {
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId,
            string ownerInstanceId, CancellationToken cancellationToken) => Task.FromResult<IPhysicalBackupLeaseHandle?>(new Lease());
        private sealed class Lease : IPhysicalBackupLeaseHandle
        {
            public CancellationToken LeaseLost => CancellationToken.None;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }
}
