using System.Security.Cryptography;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRestoreOrchestratorTests
{
    [Fact]
    public void Deterministic_node_identity_is_stable_and_group_bound()
    {
        var run = Guid.NewGuid();
        Assert.Equal(PhysicalRestoreOrchestrator.DeterministicNodeId(run, 0),
            PhysicalRestoreOrchestrator.DeterministicNodeId(run, 0));
        Assert.NotEqual(PhysicalRestoreOrchestrator.DeterministicNodeId(run, 0),
            PhysicalRestoreOrchestrator.DeterministicNodeId(run, 1));
        Assert.NotEqual(PhysicalRestoreOrchestrator.DeterministicNodeId(run, 0),
            PhysicalRestoreOrchestrator.DeterministicNodeId(Guid.NewGuid(), 0));
    }

    [Fact]
    public void Mutation_phases_are_strictly_ordered_and_unknown_is_pre_mutation()
    {
        var phases = new[] { "StopInstance", "PrepareDataDirectory", "RestoreBackupSet", "ConfigureRecovery",
            "StartIsolated", "ObserveRecoveryTarget", "Resume", "Promote" };
        Assert.Equal(Enumerable.Range(1, phases.Length), phases.Select(PhysicalRestoreOrchestrator.PhaseOrdinal));
        Assert.Equal(0, PhysicalRestoreOrchestrator.PhaseOrdinal("Planned"));
    }

    [Fact]
    public void Manager_physical_operation_names_match_agent_typed_handler_exactly()
    {
        string[] names = ["StopInstance", "PrepareDataDirectory", "RestoreBackupSet", "ConfigureRecovery",
            "StartIsolated", "ObserveRecoveryTarget", "Resume", "Promote"];
        Assert.All(names, name =>
        {
            Assert.True(Enum.TryParse<BackupAgentOperation>(name, false, out _));
            Assert.True(Enum.TryParse<CitusManager.Agent.PhysicalRestoreAgentOperation>(name, false, out _));
        });
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    public void Every_primary_worker_is_promoted_and_coordinator_is_always_last(int nodeCount)
    {
        var nodes = Enumerable.Range(0, nodeCount).Reverse().Select(group => new RestoreRunNode { CitusGroupId = group }).ToArray();
        var order = PhysicalRestoreOrchestrator.PromotionOrder(nodes);
        Assert.Equal(Enumerable.Range(1, nodeCount - 1).Append(0), order);
        Assert.DoesNotContain(BackupAgentOperation.Resume, order.Select(_ => BackupAgentOperation.Promote));
    }

    [Fact]
    public void Citus_restore_point_name_is_target_and_coordinator_lsn_is_only_separate_evidence()
    {
        var plan = new PhysicalRestorePlanV1(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "cmrp_exact_common_name", "A/DEADBEEF", new string('a', 64), "topology", 16, "14.2", false,
            true, DateTimeOffset.UtcNow, new string('b', 64), []);
        Assert.Equal("cmrp_exact_common_name", PhysicalRestoreOrchestrator.RecoveryTarget(plan));
        Assert.NotEqual(plan.CoordinatorRestorePointLsn, PhysicalRestoreOrchestrator.RecoveryTarget(plan));
    }

    [Fact]
    public void Durable_identity_preflight_binding_rejects_wrong_agent_instance_or_path()
    {
        var agent = Guid.NewGuid();
        var payload = new CitusManager.Contracts.DiscoverPostgresIdentityPayloadV1("pg-1", new string('a', 64));
        var job = new BackupAgentJob { AgentId = agent, AgentInstanceId = 42,
            Operation = BackupAgentOperation.DiscoverPostgresIdentity, PayloadSchemaVersion = 1,
            PayloadJson = JsonSerializer.Serialize(payload, Web), IdempotencyKey = "preflight" };
        Assert.True(PhysicalRestoreOrchestrator.IdentityJobMatches(job, agent, 42, payload));
        Assert.False(PhysicalRestoreOrchestrator.IdentityJobMatches(job, Guid.NewGuid(), 42, payload));
        Assert.False(PhysicalRestoreOrchestrator.IdentityJobMatches(job, agent, 43, payload));
        Assert.False(PhysicalRestoreOrchestrator.IdentityJobMatches(job, agent, 42,
            payload with { ExpectedDataDirectoryHash = new string('b', 64) }));
    }

    [Fact]
    public void Fresh_identity_preflight_requires_plan_identity_path_tablespaces_and_fresh_observation()
    {
        var now = DateTimeOffset.UtcNow;
        var frozen = new PhysicalRestorePlanNodeV1(1, "worker", Guid.NewGuid(), "PgBackRest", "repo", "stanza",
            "20260822-010203F", "8888888888888888888", 3, 16, Guid.NewGuid(), "host", "pg-1", "svc-1",
            new string('a', 64), "7777777777777777777", 2, [new string('b', 64)], now, ["ts-1"]);
        var node = new RestoreRunNode { TargetInstanceId = "pg-1" };
        var result = new CitusManager.Contracts.DiscoverPostgresIdentityResultV1(1, "pg-1", new string('a', 64),
            "7777777777777777777", 2, 16, false, 5432,
            [new(10, "ts", new string('b', 64))], true, now);
        Assert.True(PhysicalRestoreOrchestrator.FreshIdentityMatches(result, frozen, node, now, TimeSpan.FromMinutes(5)));
        Assert.False(PhysicalRestoreOrchestrator.FreshIdentityMatches(result with { SystemIdentifier = "999" }, frozen, node, now, TimeSpan.FromMinutes(5)));
        Assert.False(PhysicalRestoreOrchestrator.FreshIdentityMatches(result with { Tablespaces = [] }, frozen, node, now, TimeSpan.FromMinutes(5)));
        Assert.False(PhysicalRestoreOrchestrator.FreshIdentityMatches(result with { ObservedAt = now.AddMinutes(-6) }, frozen, node, now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Durable_mutation_adoption_compares_every_unsigned_binding_and_signature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signing = new RestoreSigningKey(new string('a', 64), 1, key);
        var operation = BackupAgentOperation.Promote;
        var payload = SignedPayload(key, operation);
        var job = Job(payload, operation, 42);
        Assert.True(PhysicalRestoreOrchestrator.PayloadMatches(job, payload, operation, 42, signing, true));
        job.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(3);
        Assert.True(PhysicalRestoreOrchestrator.PendingAuthorizationIsLive(job, DateTimeOffset.UtcNow));
        Assert.False(PhysicalRestoreOrchestrator.PendingAuthorizationIsLive(job, payload.Authorization.ExpiresAt));
        var mutations = new[]
        {
            payload with { GroupId = 2 }, payload with { RecoveryPointId = Guid.NewGuid() },
            payload with { ServiceId = "svc-2" }, payload with { DataDirectoryHash = new string('c', 64) },
            payload with { PreRestoreSystemIdentifier = "111" }, payload with { PreRestoreTimelineId = 9 },
            payload with { PreRestorePostgresMajor = 15 }, payload with { RestoredSystemIdentifier = "222" },
            payload with { RestoredTimelineId = 10 }, payload with { RestoredPostgresMajor = 17 },
            payload with { RepositoryId = "repo-2" }, payload with { Stanza = "other" },
            payload with { BackupSet = "20260822-010204F" }, payload with { RecoveryTargetName = "cmrp_other" },
            payload with { TablespaceMappingIds = ["ts-2"] }
        };
        Assert.All(mutations, changed => Assert.False(
            PhysicalRestoreOrchestrator.PayloadMatches(job, changed, operation, 42, signing, true)));
        Assert.False(PhysicalRestoreOrchestrator.PayloadMatches(job, payload, operation, 43, signing, true));
        var badAuth = payload with { Authorization = payload.Authorization with { SignatureBase64 = Convert.ToBase64String(new byte[64]) } };
        Assert.False(PhysicalRestoreOrchestrator.PayloadMatches(Job(badAuth, operation, 42), payload,
            operation, 42, signing, true));
    }

    [Fact]
    public void Tablespace_mapping_ids_must_be_exact_and_one_for_each_frozen_location()
    {
        var manifest = PhysicalRestorePlanTestData.Manifest();
        var invalid = new PhysicalRestoreTargetMappingV1(0, Guid.NewGuid(), "pg-0", new string('a', 64),
            "pg-0", [new string('b', 64)], []);
        Assert.Throws<ArgumentException>(() => PhysicalRestorePlanService.ValidateMappingShape([invalid], manifest));
    }

    [Fact]
    public void Protected_signer_requires_private_key_to_match_sha256_public_identity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateBytes = key.ExportPkcs8PrivateKey();
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
        var protector = new MemoryProtector(privateBytes);
        var provider = new ProtectedRestoreAuthorizationKeyProvider(protector, Options.Create(new PhysicalRestoreOrchestratorOptions
        { ProtectedPrivateKeyPkcs8 = "protected", PublicKeyId = fingerprint, PublicKeyVersion = 3 }));
        var opened = provider.Open();
        using (opened.PrivateKey) Assert.Equal(3, opened.Version);
    }

    [Fact]
    public void Protected_signer_rejects_mismatched_public_identity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var provider = new ProtectedRestoreAuthorizationKeyProvider(new MemoryProtector(key.ExportPkcs8PrivateKey()),
            Options.Create(new PhysicalRestoreOrchestratorOptions
            { ProtectedPrivateKeyPkcs8 = "protected", PublicKeyId = new string('a', 64), PublicKeyVersion = 1 }));
        Assert.Throws<CryptographicException>(() => provider.Open());
    }

    private sealed class MemoryProtector(byte[] bytes) : IBackupSecretProtector
    {
        public string Protect(string value) => throw new NotSupportedException();
        public string Unprotect(string protectedValue) => throw new NotSupportedException();
        public string ProtectBytes(ReadOnlySpan<byte> value) => throw new NotSupportedException();
        public byte[] UnprotectBytes(string protectedValue) => bytes.ToArray();
    }

    private static PhysicalRestoreOrchestrator.PhysicalPayload SignedPayload(ECDsa key, BackupAgentOperation operation)
    {
        var now = DateTimeOffset.UtcNow;
        var placeholder = new PhysicalRestoreOrchestrator.PhysicalAuth(1, "auth-token", "barrier",
            operation.ToString(), new string('0', 64), now, now.AddMinutes(2), "x");
        var payload = new PhysicalRestoreOrchestrator.PhysicalPayload(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
            new string('a', 64), Guid.NewGuid(), "pg-1", "svc-1", new string('b', 64),
            "7777777777777777777", 2, 16, "8888888888888888888", 3, 16,
            "repo", "stanza", "20260822-010203F", "cmrp_exact_target", ["ts-1"], placeholder);
        var digest = PhysicalRestoreOrchestrator.BindingDigest(operation.ToString(), payload);
        var auth = placeholder with { BindingDigest = digest };
        var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation,
            auth.BindingDigest, auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        return payload with { Authorization = auth with { SignatureBase64 = Convert.ToBase64String(
            key.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)) } };
    }

    private static BackupAgentJob Job(PhysicalRestoreOrchestrator.PhysicalPayload payload,
        BackupAgentOperation operation, long instanceId) => new()
    {
        AgentId = payload.TargetAgentId, AgentInstanceId = instanceId, Operation = operation,
        PayloadSchemaVersion = 1, PayloadJson = JsonSerializer.Serialize(payload, Web), IdempotencyKey = "restore-job"
    };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}

internal static class PhysicalRestorePlanTestData
{
    internal static CitusManager.Services.Manifests.ManifestV2 Manifest() => new()
    {
        Format = "citus-manager-backup", FormatVersion = 2, BackupId = Guid.NewGuid(),
        OperationKind = "ClusterRecoveryPoint", Engine = "PhysicalPitr", ConsistencyClass = "ClusterRestorePoint",
        CreatedAt = DateTimeOffset.UnixEpoch,
        Cluster = new() { ClusterId = Guid.NewGuid(), Name = "source", PostgresMajor = 16, CitusVersion = "14.2",
            DatabaseName = "db", TopologyFingerprint = "sha256:topology", TopologySnapshot = new()
            { Coordinator = System.Text.Json.JsonSerializer.SerializeToElement(new { group = 0 }), Nodes = [], DistributedTables = [], ReferenceTables = [], ColocationGroups = [] } },
        RecoveryPoint = new() { Name = "rp", CoordinatorLsn = "0/10", CreatedAt = DateTimeOffset.UnixEpoch },
        RecoverySet = new() { MandatoryGroupCount = 1, CoveredGroupCount = 1, Complete = true, Nodes = [new() { CitusGroupId = 0, LogicalRole = "coordinator",
            SourceRole = "primary", SystemIdentifier = "100", TimelineId = 1, PostgresMajor = 16, Provider = "PgBackRest",
            RepositoryId = "repo", Stanza = "stanza", BackupSetId = "20260822-010203F", BackupType = "Full",
            BackupStartLsn = "0/1", BackupStopLsn = "0/2", WalCoverageProbeLsn = "0/3",
            WalCoverageSegment = "000000010000000000000001", Tablespaces = [], ProviderMetadataSha256 = new string('a', 64) }] },
        Artifacts = [], Compatibility = new() { RequiredPostgresMajor = 16, RequiredCitusVersion = "14.2", RequiredAgentMinimumVersion = "1.0.0",
            PhysicalRestoreRequiresSamePostgresMajor = true }, Validation = new() { PreflightPassed = true, WalCoveragePassed = true,
            ArtifactValidationPassed = true }, Security = new() { ManifestKeyId = "key", ManifestKeyVersion = 1, ContainsSecrets = false },
        Signature = new() { Algorithm = "HMAC-SHA256", Value = "sig" }
    };
}
