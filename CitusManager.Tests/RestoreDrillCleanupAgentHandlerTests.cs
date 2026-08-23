using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using CitusManager.Agent;
using Xunit;

namespace CitusManager.Tests;

public sealed class RestoreDrillCleanupAgentHandlerTests
{
    private static readonly Guid AgentId = Guid.NewGuid();
    private static readonly byte[] PrivateKey = CreateKey();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Physical_and_snapshot_cleanup_require_exact_stopped_reset_evidence(bool snapshot)
    {
        var root = Temp();
        try
        {
            var executor = new FakeExecutor { Unmounted = snapshot };
            var result = await new RestoreDrillCleanupJobHandler(AgentId, Options(true), await Store(root), executor, TimeProvider.System)
                .HandleAsync(AgentId, "pg-target", Job(Payload(snapshot)), default);
            Assert.True(result.ServiceStopped); Assert.True(result.DataReset);
            Assert.Equal(snapshot, result.StorageUnmounted); Assert.Equal(1, executor.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, "pg-target")]
    [InlineData(true, "pg-foreign")]
    public async Task Disabled_or_exact_agent_mismatch_never_mutates(bool enabled, string acquired)
    {
        var root = Temp();
        try
        {
            var executor = new FakeExecutor();
            var store = await Store(root);
            await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                new RestoreDrillCleanupJobHandler(AgentId, Options(enabled), store, executor, TimeProvider.System)
                    .HandleAsync(AgentId, acquired, Job(Payload(false)), default));
            Assert.Equal(0, executor.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Crash_after_durable_fence_replays_same_fixed_cleanup_idempotently()
    {
        var root = Temp();
        try
        {
            var job = Job(Payload(false)); var first = new FakeExecutor { Crash = true };
            var store = await Store(root);
            await Assert.ThrowsAsync<IOException>(() => new RestoreDrillCleanupJobHandler(AgentId, Options(true),
                store, first, TimeProvider.System).HandleAsync(AgentId, "pg-target", job, default));
            var restarted = new FakeExecutor();
            var result = await new RestoreDrillCleanupJobHandler(AgentId, Options(true),
                new AgentDurableIdempotencyStore(Path.Combine(root, "state")), restarted, TimeProvider.System)
                .HandleAsync(AgentId, "pg-target", job, default);
            Assert.True(result.ServiceStopped); Assert.Equal(1, restarted.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Partial_stop_reset_or_unmount_evidence_fails_closed(bool stopped, bool reset, bool unmounted)
    {
        var root = Temp();
        try
        {
            var executor = new FakeExecutor { Stopped = stopped, Reset = reset, Unmounted = unmounted };
            var store = await Store(root);
            await Assert.ThrowsAsync<AgentJobValidationException>(() => new RestoreDrillCleanupJobHandler(AgentId,
                Options(true), store, executor, TimeProvider.System)
                .HandleAsync(AgentId, "pg-target", Job(Payload(true)), default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("purpose")]
    [InlineData("target")]
    [InlineData("plan")]
    [InlineData("flags")]
    [InlineData("signature")]
    public async Task Missing_or_invalid_authorization_is_rejected_before_fence(string mode)
    {
        var root = Temp();
        try
        {
            var payload = Payload(false); var auth = payload.Authorization;
            payload = mode switch
            {
                "missing" => payload with { Authorization = null! },
                "expired" => payload with { Authorization = auth with { IssuedAt = DateTimeOffset.UtcNow.AddMinutes(-20), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-10) } },
                "future" => payload with { Authorization = auth with { IssuedAt = DateTimeOffset.UtcNow.AddMinutes(5), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) } },
                "purpose" => payload with { Authorization = auth with { Purpose = "confirmation" } },
                "target" => payload with { TargetAgentId = Guid.NewGuid() },
                "plan" => payload with { PlanHash = Hash('f') },
                "flags" => payload with { UnmountSnapshotStorage = true },
                "signature" => payload with { Authorization = auth with { SignatureBase64 = Convert.ToBase64String(new byte[64]) } },
                _ => throw new InvalidOperationException()
            };
            var executor = new FakeExecutor(); var store = await Store(root);
            await Assert.ThrowsAsync<AgentJobValidationException>(() => new RestoreDrillCleanupJobHandler(AgentId,
                Options(true), store, executor, TimeProvider.System).HandleAsync(AgentId, "pg-target", Job(payload), default));
            Assert.Equal(0, executor.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    private static RestoreDrillCleanupAgentPayloadV1 Payload(bool snapshot)
    {
        var unsigned = new RestoreDrillCleanupAgentPayloadV1(1, Guid.NewGuid(), Guid.NewGuid(), Hash('a'), AgentId,
            "pg-target", "postgres-target", Hash('b'), true, snapshot, null!);
        var now = DateTimeOffset.UtcNow; var token = "cleanup." + Guid.NewGuid().ToString("N");
        var digest = RestoreDrillCleanupJobHandler.BindingDigest(unsigned);
        var canonical = string.Join('|', 1, token, "restore-drill-cleanup", "RestoreDrillCleanup", digest,
            now.ToUniversalTime().ToString("O"), now.AddMinutes(10).ToUniversalTime().ToString("O"));
        using var key = ECDsa.Create(); key.ImportPkcs8PrivateKey(PrivateKey, out _);
        return unsigned with
        {
            Authorization = new(1, token, "restore-drill-cleanup", "RestoreDrillCleanup", digest,
            now, now.AddMinutes(10), Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)))
        };
    }
    private static AgentJobEnvelopeV1 Job(RestoreDrillCleanupAgentPayloadV1 payload) => new(1, Guid.NewGuid(),
        "RestoreDrillCleanup", "drill-cleanup:" + Guid.NewGuid().ToString("N"), "nonce-" + Guid.NewGuid().ToString("N"),
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(1),
        JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    private static AgentProcessSafetyOptions Options(bool enabled) => new()
    {
        PostgreSqlExecutablePath = Environment.ProcessPath!,
        ExecutableRoots = [Path.GetDirectoryName(Environment.ProcessPath!)!],
        AllowedInstanceIds = ["pg-target"],
        AllowedServices = ["postgres-target"],
        AllowRestoreDrillCleanup = enabled,
        PhysicalRestoreTargets = [new("pg-target", "postgres-target", Path.GetTempPath(), Path.GetTempPath(), Hash('b'), "123", 1, 18, [])]
        ,
        RestoreAuthorizationPublicKeyPem = PublicPem()
    };
    private static async Task<AgentDurableIdempotencyStore> Store(string root)
    { var store = new AgentDurableIdempotencyStore(Path.Combine(root, "state")); await store.InitializeAsync(default); return store; }
    private static string Temp() { var path = Path.Combine(Path.GetTempPath(), "cm-br0801-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static string Hash(char value) => new(value, 64);
    private static byte[] CreateKey() { using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256); return key.ExportPkcs8PrivateKey(); }
    private static string PublicPem() { using var key = ECDsa.Create(); key.ImportPkcs8PrivateKey(PrivateKey, out _); return key.ExportSubjectPublicKeyInfoPem(); }
    private sealed class FakeExecutor : IRestoreDrillCleanupHostExecutor
    {
        public int Calls; public bool Crash; public bool Stopped = true; public bool Reset = true; public bool Unmounted;
        public Task<RestoreDrillCleanupHostEvidenceV1> CleanupAsync(AgentPhysicalRestoreTarget target, CancellationToken ct)
        {
            Calls++; return Crash ? Task.FromException<RestoreDrillCleanupHostEvidenceV1>(new IOException("crash")) :
            Task.FromResult(new RestoreDrillCleanupHostEvidenceV1(target.DataDirectoryHash, Stopped, Unmounted, Reset));
        }
    }
}
