using System.Text.Json;
using CitusManager.Agent;
using Xunit;

namespace CitusManager.Tests;

public sealed class SnapshotRestoreAgentHandlerTests
{
    private static readonly Guid AgentId = Guid.NewGuid();

    [Fact]
    public async Task Handler_ExactTypedBinding_ReturnsValidatedEvidence()
    {
        var root = Temp();
        try
        {
            var store = await Store(root); var executor = new FakeExecutor();
            var result = await new SnapshotRestoreJobHandler(AgentId, Options(), store, executor)
                .HandleAsync(AgentId, "pg-target", Job(Payload()), default);
            Assert.True(result.Valid);
            Assert.Equal("SNAPSHOT_STORAGE_VALIDATED_AND_STARTED", result.EvidenceCode);
            Assert.Equal(1, executor.StartCalls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Handler_RejectsAcquiredAgentInstanceMismatchBeforeHostMutation()
    {
        var root = Temp();
        try
        {
            var executor = new FakeExecutor();
            var store = await Store(root);
            await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                new SnapshotRestoreJobHandler(AgentId, Options(), store, executor)
                    .HandleAsync(AgentId, "pg-foreign", Job(Payload()), default));
            Assert.Equal(0, executor.StartCalls);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Handler_CrashAfterMutationFence_UsesObserveOnlyOnRestart()
    {
        var root = Temp();
        try
        {
            var store = await Store(root); var first = new FakeExecutor { FailStart = true };
            var job = Job(Payload());
            await Assert.ThrowsAsync<IOException>(() => new SnapshotRestoreJobHandler(AgentId, Options(), store, first)
                .HandleAsync(AgentId, "pg-target", job, default));
            var restarted = new FakeExecutor();
            var result = await new SnapshotRestoreJobHandler(AgentId, Options(), new AgentDurableIdempotencyStore(Path.Combine(root, "state")), restarted)
                .HandleAsync(AgentId, "pg-target", job, default);
            Assert.True(result.Valid);
            Assert.Equal(0, restarted.StartCalls);
            Assert.Equal(1, restarted.ObserveCalls);
        }
        finally { Directory.Delete(root, true); }
    }

    private static SnapshotAgentRestorePayloadV1 Payload() => new(1, Guid.NewGuid(), Hash('a'), AgentId,
        "pg-target", "i-target", Hash('b'), Hash('c'), Hash('d'),
        [new("/dev/sdf", "vol-clone", ["PgData", "Wal"], []),
         new("/dev/sdg", "vol-table", ["Tablespace"], [new(1000, Hash('e'))])]);

    private static AgentJobEnvelopeV1 Job(SnapshotAgentRestorePayloadV1 payload) => new(1, Guid.NewGuid(),
        "SnapshotValidateAndStartIsolated", "snapshot:test:" + Guid.NewGuid().ToString("N"),
        "nonce-" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(10),
        DateTimeOffset.UtcNow.AddMinutes(1), JsonSerializer.SerializeToElement(payload,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static AgentProcessSafetyOptions Options() => new()
    {
        PostgreSqlExecutablePath = Environment.ProcessPath!,
        ExecutableRoots = [Path.GetDirectoryName(Environment.ProcessPath!)!],
        AllowedInstanceIds = ["pg-target"],
        AllowedServices = ["postgres-target"],
        AllowSnapshotRestore = true,
        PhysicalRestoreTargets = [new("pg-target", "postgres-target", Path.GetTempPath(), Path.GetTempPath(),
            Hash('b'), "123", 1, 18, [])]
    };

    private static async Task<AgentDurableIdempotencyStore> Store(string root)
    { var store = new AgentDurableIdempotencyStore(Path.Combine(root, "state")); await store.InitializeAsync(default); return store; }
    private static string Temp() { var path = Path.Combine(Path.GetTempPath(), "cm-br0704-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static string Hash(char value) => new(value, 64);

    private sealed class FakeExecutor : ISnapshotRestoreHostExecutor
    {
        public int StartCalls; public int ObserveCalls; public bool FailStart;
        public Task<SnapshotHostStorageEvidenceV1> ValidateStartAsync(AgentPhysicalRestoreTarget target,
            SnapshotAgentRestorePayloadV1 payload, CancellationToken ct)
        { StartCalls++; return FailStart ? Task.FromException<SnapshotHostStorageEvidenceV1>(new IOException("crash")) : Task.FromResult(Evidence(payload)); }
        public Task<SnapshotHostStorageEvidenceV1> ObserveAsync(AgentPhysicalRestoreTarget target,
            SnapshotAgentRestorePayloadV1 payload, CancellationToken ct)
        { ObserveCalls++; return Task.FromResult(Evidence(payload)); }
        private static SnapshotHostStorageEvidenceV1 Evidence(SnapshotAgentRestorePayloadV1 payload) => new(true,
            payload.ExpectedTargetIdentityHash, payload.ExpectedPgDataLocationHash, payload.ExpectedWalLocationHash,
            payload.Bindings.SelectMany(x => x.Tablespaces).ToArray());
    }
}
