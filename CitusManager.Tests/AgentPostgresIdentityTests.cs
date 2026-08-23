using System.Text.Json;
using CitusManager.Agent;
using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class AgentPostgresIdentityTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 22, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Wrong_agent_instance_or_data_directory_binding_is_rejected_before_query()
    {
        using var fixture = Fixture();
        var handler = fixture.Handler();
        await Assert.ThrowsAsync<AgentJobValidationException>(() => handler.HandleAsync(
            Guid.NewGuid(), "postgres-main", fixture.Job(), CancellationToken.None));
        await Assert.ThrowsAsync<AgentJobValidationException>(() => handler.HandleAsync(
            fixture.AgentId, "different", fixture.Job(), CancellationToken.None));
        await Assert.ThrowsAsync<AgentJobValidationException>(() => handler.HandleAsync(
            fixture.AgentId, "postgres-main", fixture.Job(hash: new string('A', 64)), CancellationToken.None));
        Assert.Equal(0, fixture.Probe.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Primary_and_standby_identity_have_exact_safe_result_shape(bool recovery)
    {
        using var fixture = Fixture(recovery);
        var result = await fixture.Handler().HandleAsync(
            fixture.AgentId, "postgres-main", fixture.Job(), CancellationToken.None);
        var json = JsonSerializer.SerializeToElement(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(new[] { "schemaVersion", "instanceId", "dataDirectoryHash", "systemIdentifier",
            "timelineId", "postgresMajor", "isInRecovery", "serverPort", "tablespaces",
            "acceptingQueries", "observedAt", "replicationLagBytes" }, json.EnumerateObject().Select(x => x.Name));
        Assert.Equal(recovery, result.IsInRecovery);
        Assert.Equal(64, result.DataDirectoryHash.Length);
        Assert.Equal(64, Assert.Single(result.Tablespaces).LocationHash.Length);
        var wire = json.GetRawText();
        Assert.DoesNotContain("Password", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConnectionString", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fixture.DataDirectory, wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fixture.TablespacePath, wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Agent_restart_returns_prior_durable_idempotent_outcome_without_query()
    {
        using var fixture = Fixture();
        var job = fixture.Job();
        var first = await fixture.Handler().HandleAsync(fixture.AgentId, "postgres-main", job, CancellationToken.None);
        Assert.Equal(1, fixture.Probe.Calls);
        var restartedProbe = new StubProbe(fixture.Probe.Result);
        var restarted = fixture.Handler(restartedProbe);
        var second = await restarted.HandleAsync(fixture.AgentId, "postgres-main", job, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
        Assert.Equal(0, restartedProbe.Calls);
    }

    [Fact]
    public async Task Replayed_nonce_with_different_idempotency_key_is_rejected()
    {
        using var fixture = Fixture();
        var first = fixture.Job();
        await fixture.Handler().HandleAsync(fixture.AgentId, "postgres-main", first, CancellationToken.None);
        var replay = first with { JobId = Guid.NewGuid(), IdempotencyKey = "other" };
        await Assert.ThrowsAsync<AgentJobValidationException>(() => fixture.Handler().HandleAsync(
            fixture.AgentId, "postgres-main", replay, CancellationToken.None));
        Assert.Equal(1, fixture.Probe.Calls);
    }

    [Fact]
    public void Production_probe_is_transaction_read_only_and_has_no_process_surface()
    {
        Assert.Equal("SET TRANSACTION READ ONLY", NpgsqlPostgresIdentityProbe.ReadOnlyTransactionSql);
        Assert.Contains("pg_control_system()", NpgsqlPostgresIdentityProbe.IdentitySql, StringComparison.Ordinal);
        Assert.Contains("pg_is_in_recovery()", NpgsqlPostgresIdentityProbe.IdentitySql, StringComparison.Ordinal);
        Assert.Contains("pg_tablespace_location", NpgsqlPostgresIdentityProbe.TablespacesSql, StringComparison.Ordinal);
        Assert.DoesNotContain("UPDATE", NpgsqlPostgresIdentityProbe.IdentitySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE", NpgsqlPostgresIdentityProbe.TablespacesSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(typeof(AgentJobEnvelopeV1).GetProperties(), x =>
            x.Name.Contains("Command", StringComparison.OrdinalIgnoreCase) ||
            x.Name.Contains("Shell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Manager_rejects_wrong_result_binding_unknown_fields_and_secrets()
    {
        var instance = new BackupAgentInstance
        {
            InstanceId = "postgres-main", DataDirectoryHash = new string('B', 64),
            SystemIdentifier = "7312345678901234567", TimelineId = 4, PostgresMajor = 18, Port = 5432
        };
        var job = new BackupAgentJob
        {
            Operation = BackupAgentOperation.DiscoverPostgresIdentity,
            IssuedAt = Now.AddMinutes(-1)
        };
        using var valid = JsonSerializer.SerializeToDocument(new DiscoverPostgresIdentityResultV1(
            1, "postgres-main", new string('B', 64), "7312345678901234567", 4, 18,
            false, 5432, [new(1663, "pg_default", new string('C', 64))], true, Now),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        BackupAgentProtocolService.ValidateResult(job, instance, NodeOperationStatus.Succeeded, valid.RootElement, Now);

        using var wrong = JsonDocument.Parse(valid.RootElement.GetRawText().Replace(new string('B', 64), new string('D', 64)));
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateResult(
            job, instance, NodeOperationStatus.Succeeded, wrong.RootElement, Now));
        using var secret = JsonDocument.Parse(valid.RootElement.GetRawText()[..^1] + ",\"password\":\"bad\"}");
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateResult(
            job, instance, NodeOperationStatus.Succeeded, secret.RootElement, Now));
    }

    [Fact]
    public void Manager_rejects_job_payload_not_bound_to_registered_instance()
    {
        var instance = new BackupAgentInstance
        {
            InstanceId = "postgres-main", DataDirectoryHash = new string('B', 64)
        };
        var job = new BackupAgentJob
        {
            Operation = BackupAgentOperation.DiscoverPostgresIdentity,
            PayloadSchemaVersion = 1,
            PayloadJson = JsonSerializer.Serialize(new
            {
                instanceId = "postgres-other", expectedDataDirectoryHash = new string('B', 64)
            })
        };
        Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidateIdentityPayloadBinding(job, instance));
    }

    [Fact]
    public void Remote_or_multi_host_connections_are_rejected_by_local_allowlist()
    {
        Assert.Throws<AgentJobValidationException>(() => NpgsqlPostgresIdentityProbe.EnsureLocalHost("db.internal"));
        Assert.Throws<AgentJobValidationException>(() => NpgsqlPostgresIdentityProbe.EnsureLocalHost("127.0.0.1,127.0.0.2"));
        NpgsqlPostgresIdentityProbe.EnsureLocalHost("127.0.0.1");
        NpgsqlPostgresIdentityProbe.EnsureLocalHost("::1");
    }

    [Fact]
    public async Task Completion_wait_registers_before_read_and_uses_two_bounded_state_reads()
    {
        var signal = new BackupAgentJobCompletionSignal();
        var waiter = new BackupAgentJobCompletionWaiter(signal, TimeProvider.System);
        var jobId = Guid.NewGuid();
        var reads = 0;
        var initialRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = waiter.WaitAsync(jobId, _ =>
        {
            var current = Interlocked.Increment(ref reads);
            if (current == 1) initialRead.TrySetResult();
            return Task.FromResult(new BackupAgentJob
            {
                Id = jobId,
                Status = current == 1 ? NodeOperationStatus.Running : NodeOperationStatus.Succeeded
            });
        }, TimeSpan.FromSeconds(5), CancellationToken.None);

        await initialRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
        signal.Pulse(jobId);
        var result = await wait.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(NodeOperationStatus.Succeeded, result.Status);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Completion_between_ticket_and_initial_read_is_not_lost()
    {
        var signal = new BackupAgentJobCompletionSignal();
        var waiter = new BackupAgentJobCompletionWaiter(signal, TimeProvider.System);
        var jobId = Guid.NewGuid();
        var reads = 0;
        var result = await waiter.WaitAsync(jobId, _ =>
        {
            var current = Interlocked.Increment(ref reads);
            if (current == 1) signal.Pulse(jobId);
            return Task.FromResult(new BackupAgentJob
            {
                Id = jobId,
                Status = current == 1 ? NodeOperationStatus.Running : NodeOperationStatus.Succeeded
            });
        }, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(NodeOperationStatus.Succeeded, result.Status);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Fifty_concurrent_completion_waits_have_fixed_read_bound_without_polling()
    {
        var signal = new BackupAgentJobCompletionSignal();
        var waiter = new BackupAgentJobCompletionWaiter(signal, TimeProvider.System);
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray();
        var readCounts = new int[ids.Length];
        var initialReads = ids.Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var waits = ids.Select((jobId, index) => waiter.WaitAsync(jobId, _ =>
        {
            var current = Interlocked.Increment(ref readCounts[index]);
            if (current == 1) initialReads[index].TrySetResult();
            return Task.FromResult(new BackupAgentJob
            {
                Id = jobId,
                Status = current == 1 ? NodeOperationStatus.Running : NodeOperationStatus.Succeeded
            });
        }, TimeSpan.FromSeconds(5), CancellationToken.None)).ToArray();

        await Task.WhenAll(initialReads.Select(x => x.Task)).WaitAsync(TimeSpan.FromSeconds(1));
        foreach (var id in ids) signal.Pulse(id);
        var results = await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.All(results, result => Assert.Equal(NodeOperationStatus.Succeeded, result.Status));
        Assert.All(readCounts, count => Assert.Equal(2, count));
        Assert.Equal(100, readCounts.Sum());
    }

    private static FixtureState Fixture(bool recovery = false) => new(recovery);

    private sealed class FixtureState : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"agent-id-{Guid.NewGuid():N}");
        public Guid AgentId { get; } = Guid.NewGuid();
        public string DataDirectory => Path.Combine(_root, "postgres-data");
        public string TablespacePath => Path.Combine(_root, "tablespace");
        public StubProbe Probe { get; }
        public FixtureState(bool recovery)
        {
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(TablespacePath);
            new AgentDurableIdempotencyStore(Path.Combine(_root, "receipts.json"))
                .InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            Probe = new(new(DataDirectory, "7312345678901234567", 4, 18, recovery, 5432,
                [new(1663, "pg_default", TablespacePath)], true, Now));
        }
        public PostgresIdentityJobHandler Handler(StubProbe? probe = null) => new(new()
        {
            AgentId = AgentId,
            DurableStorePath = Path.Combine(_root, "receipts.json"),
            Instances = [new("postgres-main", 5432, DataDirectory,
                "Host=127.0.0.1;Port=5432;Database=postgres;Username=identity;Password=local-secret")]
        }, probe ?? Probe, new FixedTimeProvider(Now));
        public AgentJobEnvelopeV1 Job(string? hash = null) => new(1, Guid.NewGuid(),
            "DiscoverPostgresIdentity", "identity-once", "nonce-once", Now.AddSeconds(-1),
            Now.AddMinutes(1), Now.AddSeconds(30), JsonSerializer.SerializeToElement(new
            {
                instanceId = "postgres-main",
                expectedDataDirectoryHash = hash ?? PostgresIdentityJobHandler.HashPath(DataDirectory)
            }));
        public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }

    private sealed class StubProbe(PostgresIdentityProbeResult result) : IPostgresIdentityProbe
    {
        public int Calls { get; private set; }
        public PostgresIdentityProbeResult Result { get; } = result;
        public Task<PostgresIdentityProbeResult> ReadAsync(AgentPostgresInstance instance, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult(Result); }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }
}
