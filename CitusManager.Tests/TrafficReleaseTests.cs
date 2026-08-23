using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class TrafficReleaseTests
{
    [Fact]
    public async Task Prepare_returns_plaintext_once_but_persists_hash_only()
    {
        await using var f = await Fixture.CreateAsync();
        var prepared = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id,
            new(TrafficReleaseMode.Adapter), f.Actor, default);
        var stored = await f.Db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == f.Run.Id);
        Assert.NotEmpty(prepared.Challenge);
        Assert.DoesNotContain(prepared.Challenge, stored.Steps.Single(x => x.Name == TrafficReleaseService.ChallengeStep).DetailJson!);
        Assert.NotEqual(prepared.Challenge, stored.TrafficReleaseChallengeHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.PrepareAsync(f.Run.Id, f.Target.Id,
            new(TrafficReleaseMode.Adapter), f.Actor, default));
    }

    [Fact]
    public async Task Confirm_consumes_challenge_and_marks_released_only_after_readback()
    {
        await using var f = await Fixture.CreateAsync();
        var prepared = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        var status = await f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(prepared.Challenge, TrafficReleaseMode.Adapter, prepared.ConfirmationPhrase), f.Actor, default);
        Assert.True(status.TrafficReleased);
        Assert.Equal("TrafficReleased", status.Phase);
        Assert.Equal(1, f.Adapter.ApplyCalls);
        Assert.Equal(1, f.Adapter.ReadCalls);
        var stored = await f.Db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == f.Run.Id);
        Assert.NotNull(stored.TrafficReleaseIntentJson);
        Assert.Null(stored.PlanScopeKey);
        Assert.NotNull(stored.TrafficReleaseChallengeUsedAt);
        Assert.Equal("Succeeded", stored.Steps.Single(x => x.Name == TrafficReleaseService.IntentStep).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(prepared.Challenge, TrafficReleaseMode.Adapter, prepared.ConfirmationPhrase), f.Actor, default));
    }

    [Fact]
    public async Task Wrong_actor_wrong_phrase_and_expiry_fail_closed()
    {
        await using var f = await Fixture.CreateAsync();
        var p = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, p.ConfirmationPhrase), Guid.NewGuid(), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, "wrong"), f.Actor, default));
        f.Time.Advance(TimeSpan.FromMinutes(6));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, p.ConfirmationPhrase), f.Actor, default));
        Assert.False((await f.Db.RestoreRuns.FindAsync(f.Run.Id))!.TrafficReleased);
        Assert.Equal(0, f.Adapter.ApplyCalls);
    }

    [Fact]
    public async Task Adapter_failure_records_recovery_and_never_claims_release()
    {
        await using var f = await Fixture.CreateAsync();
        f.Adapter.ApplyFailure = new TimeoutException();
        var p = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, p.ConfirmationPhrase), f.Actor, default));
        var stored = await f.Db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == f.Run.Id);
        Assert.False(stored.TrafficReleased);
        Assert.True(stored.TrafficReleaseRecoveryRequired);
        Assert.Equal("TrafficReleaseRecoveryRequired", stored.CurrentPhase);
        Assert.Equal("RecoveryRequired", stored.Steps.Single(x => x.Name == TrafficReleaseService.IntentStep).Status);
    }

    [Fact]
    public async Task Explicit_recovery_retry_only_reads_back_same_release_id()
    {
        await using var f = await Fixture.CreateAsync();
        f.Adapter.ApplyFailure = new TimeoutException();
        var p = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, p.ConfirmationPhrase), f.Actor, default));
        f.Adapter.ApplyFailure = null;
        f.Time.Advance(TimeSpan.FromMinutes(30));
        var result = await f.Service.VerifyExistingAsync(f.Run.Id, f.Target.Id, new(p.ReleaseId), f.Actor, default);
        Assert.True(result.TrafficReleased);
        Assert.Equal(1, f.Adapter.ApplyCalls);
        Assert.Equal(1, f.Adapter.ReadCalls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.VerifyExistingAsync(f.Run.Id, f.Target.Id,
            new(Guid.NewGuid()), f.Actor, default));
    }

    [Fact]
    public async Task Endpoint_drift_and_source_endpoint_leakage_fail_before_challenge()
    {
        await using var drift = await Fixture.CreateAsync();
        drift.Run.Nodes[0].TargetPort++;
        await drift.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => drift.Service.PrepareAsync(drift.Run.Id, drift.Target.Id,
            new(TrafficReleaseMode.Adapter), drift.Actor, default));

        await using var leak = await Fixture.CreateAsync();
        var frozen = JsonSerializer.Deserialize<PhysicalRestorePlanV1>(leak.Run.RestorePlanJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var nodes = frozen.Nodes.Select((x, i) => i == 0 ? x with { TargetEndpointHost = x.SourceHost, TargetEndpointPort = x.SourcePort } : x).ToArray();
        var changed = frozen with { Nodes = nodes };
        var raw = PhysicalRestorePlanService.Canonical(changed);
        leak.Run.RestorePlanJson = Encoding.UTF8.GetString(raw); leak.Run.RestorePlanHash = Sha(raw);
        leak.Run.Nodes[0].TargetHost = nodes[0].TargetEndpointHost!; leak.Run.Nodes[0].TargetPort = nodes[0].TargetEndpointPort!.Value;
        var validation = JsonSerializer.Deserialize<PostRestoreValidationReportV1>(leak.Run.Steps.Single(x => x.Name == PostRestoreValidationService.StepName).DetailJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        leak.Run.Steps.Single(x => x.Name == PostRestoreValidationService.StepName).DetailJson = JsonSerializer.Serialize(validation with { RestorePlanHash = leak.Run.RestorePlanHash }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await leak.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => leak.Service.PrepareAsync(leak.Run.Id, leak.Target.Id,
            new(TrafficReleaseMode.Adapter), leak.Actor, default));
    }

    [Fact]
    public async Task Fifty_nodes_are_bounded_and_supported()
    {
        await using var f = await Fixture.CreateAsync(50);
        var prepared = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        Assert.Equal(50, prepared.Endpoints.Count);
    }

    [Fact]
    public async Task Disabled_adapter_and_manual_mode_fail_closed_by_default()
    {
        await using var f = await Fixture.CreateAsync(adapterConfigured: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.PrepareAsync(f.Run.Id, f.Target.Id,
            new(TrafficReleaseMode.Adapter), f.Actor, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.PrepareAsync(f.Run.Id, f.Target.Id,
            new(TrafficReleaseMode.ManualEvidence), f.Actor, default));
    }

    [Fact]
    public async Task Stale_validation_and_disabled_target_fail_before_prepare()
    {
        await using var stale = await Fixture.CreateAsync();
        stale.Time.Advance(TimeSpan.FromMinutes(16));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.Service.PrepareAsync(stale.Run.Id, stale.Target.Id,
            new(TrafficReleaseMode.Adapter), stale.Actor, default));
        await using var disabled = await Fixture.CreateAsync();
        disabled.Target.IsEnabled = false; await disabled.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.Service.PrepareAsync(disabled.Run.Id, disabled.Target.Id,
            new(TrafficReleaseMode.Adapter), disabled.Actor, default));
    }

    [Fact]
    public async Task Readback_failure_never_marks_traffic_released()
    {
        await using var f = await Fixture.CreateAsync(); f.Adapter.ReadFailure = new TimeoutException();
        var p = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, p.ConfirmationPhrase), f.Actor, default));
        var stored = await f.Db.RestoreRuns.SingleAsync(x => x.Id == f.Run.Id);
        Assert.False(stored.TrafficReleased); Assert.True(stored.TrafficReleaseRecoveryRequired);
        Assert.Equal(1, f.Adapter.ApplyCalls); Assert.Equal(1, f.Adapter.ReadCalls);
    }

    [Fact]
    public async Task Manual_evidence_requires_opt_in_exact_phrase_and_hash()
    {
        await using var f = await Fixture.CreateAsync(manualEnabled: true);
        var p = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.ManualEvidence), f.Actor, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.ManualEvidence, "wrong", "ticket/123", new string('a', 64)), f.Actor, default));
        var result = await f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.ManualEvidence, p.ConfirmationPhrase, "ticket/123", new string('a', 64)), f.Actor, default);
        Assert.True(result.TrafficReleased); Assert.Equal(0, f.Adapter.ApplyCalls);
    }

    [Fact]
    public async Task Exact_acknowledged_same_cluster_overwrite_endpoint_set_is_allowed()
    {
        await using var f = await Fixture.CreateAsync(sameCluster: true, allowSameCluster: true);
        var prepared = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        Assert.Equal(f.Run.Nodes.Count, prepared.Endpoints.Count);
    }

    [Fact]
    public async Task Same_cluster_requires_config_ack_and_rejects_cross_node_endpoint_alias()
    {
        await using var disabled = await Fixture.CreateAsync(sameCluster: true, allowSameCluster: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.Service.PrepareAsync(disabled.Run.Id, disabled.Target.Id,
            new(TrafficReleaseMode.Adapter), disabled.Actor, default));
        await using var noAck = await Fixture.CreateAsync(sameCluster: true, allowSameCluster: true);
        noAck.Run.DestructiveActionAcknowledged = false; await noAck.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => noAck.Service.PrepareAsync(noAck.Run.Id, noAck.Target.Id,
            new(TrafficReleaseMode.Adapter), noAck.Actor, default));
        await using var spoof = await Fixture.CreateAsync(sameCluster: true, allowSameCluster: true);
        var frozen = JsonSerializer.Deserialize<PhysicalRestorePlanV1>(spoof.Run.RestorePlanJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var first = frozen.Nodes[0]; var second = frozen.Nodes[1];
        var changed = frozen with { Nodes = frozen.Nodes.Select((x, i) => i switch
            { 0 => x with { TargetEndpointHost = second.SourceHost, TargetEndpointPort = second.SourcePort },
              1 => x with { TargetEndpointHost = first.SourceHost, TargetEndpointPort = first.SourcePort }, _ => x }).ToArray() };
        Fixture.UpdateFrozen(spoof, changed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => spoof.Service.PrepareAsync(spoof.Run.Id, spoof.Target.Id,
            new(TrafficReleaseMode.Adapter), spoof.Actor, default));
    }

    [Fact]
    public async Task Concurrent_prepare_lease_yields_at_most_one_challenge()
    {
        await using var f = await Fixture.CreateAsync(); var leases = new OneShotLeases();
        var service = new TrafficReleaseService(f.Db, f.Adapter, leases, Options.Create(f.Options), f.Time);
        async Task<TrafficReleaseChallengeV1?> Try() { try { return await service.PrepareAsync(f.Run.Id, f.Target.Id,
            new(TrafficReleaseMode.Adapter), f.Actor, default); } catch (InvalidOperationException) { return null; } }
        var results = await Task.WhenAll(Task.Run(Try), Task.Run(Try));
        Assert.Single(results, x => x is not null);
    }

    [Fact]
    public async Task Status_never_echoes_unclassified_historic_error()
    {
        await using var f = await Fixture.CreateAsync();
        f.Run.SafeError = "password=raw-secret arbitrary provider body"; f.Run.TrafficReleaseRecoveryRequired = true;
        await f.Db.SaveChangesAsync();
        var status = await f.Service.GetAsync(f.Run.Id, f.Target.Id, default);
        Assert.Equal("TRAFFIC_RELEASE_UNVERIFIED: Release outcome requires explicit verification.", status!.SafeError);
        Assert.DoesNotContain("raw-secret", status.SafeError);
    }

    [Fact]
    public async Task Same_cluster_recorded_intent_can_be_read_back_after_freshness_and_config_change()
    {
        await using var f = await Fixture.CreateAsync(sameCluster: true, allowSameCluster: true);
        f.Adapter.ApplyFailure = new TimeoutException();
        var p = await f.Service.PrepareAsync(f.Run.Id, f.Target.Id, new(TrafficReleaseMode.Adapter), f.Actor, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ConfirmAsync(f.Run.Id, f.Target.Id,
            new(p.Challenge, TrafficReleaseMode.Adapter, p.ConfirmationPhrase), f.Actor, default));
        f.Adapter.ApplyFailure = null; f.Options.AllowSameClusterOverwrite = false; f.Time.Advance(TimeSpan.FromMinutes(30));
        var status = await f.Service.VerifyExistingAsync(f.Run.Id, f.Target.Id, new(p.ReleaseId), f.Actor, default);
        Assert.True(status.TrafficReleased); Assert.Equal(1, f.Adapter.ApplyCalls);
    }

    private static string Sha(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));

    private sealed class Fixture : IAsyncDisposable
    {
        public required ControlDbContext Db { get; init; }
        public required RestoreRun Run { get; init; }
        public required ClusterProfile Target { get; init; }
        public required FakeAdapter Adapter { get; init; }
        public required TrafficReleaseService Service { get; init; }
        public required MutableTime Time { get; init; }
        public required TrafficReleaseOptions Options { get; init; }
        public Guid Actor { get; } = Guid.NewGuid();

        public static async Task<Fixture> CreateAsync(int count = 3, bool adapterConfigured = true, bool manualEnabled = false,
            bool sameCluster = false, bool allowSameCluster = false)
        {
            var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
            var now = DateTimeOffset.Parse("2026-08-22T10:00:00Z"); var time = new MutableTime(now);
            var target = new ClusterProfile { Id = Guid.NewGuid(), Name = "isolated", Host = "restore-0.isolated",
                Port = 6432, Database = "app", IsEnabled = true };
            var nodes = Enumerable.Range(0, count).Select(i => new PhysicalRestorePlanNodeV1(i,
                i == 0 ? "coordinator" : "worker", Guid.NewGuid(), "PgBackRest", "repo", "stanza", $"set-{i}",
                $"sys-{i}", 1, 16, Guid.NewGuid(), $"restore-{i}.isolated", $"instance-{i}", $"service-{i}",
                new string((char)('a' + i % 20), 64), $"blank-{i}", 1, [], now, [], 100 + i,
                sameCluster ? $"restore-{i}.isolated" : $"prod-{i}.internal", sameCluster ? 6432 : 5432,
                $"restore-{i}.isolated", 6432)).ToArray();
            var sourceId = sameCluster ? target.Id : Guid.NewGuid();
            var frozen = new PhysicalRestorePlanV1(1, Guid.NewGuid(), sourceId, target.Id, "rp", "1/1",
                new string('c', 64), "topology", 16, "14.2", true, true, now, new string('d', 64), nodes);
            var canonical = PhysicalRestorePlanService.Canonical(frozen); var runId = Guid.NewGuid();
            var run = new RestoreRun { Id = runId, BackupRunId = Guid.NewGuid(), SourceClusterId = frozen.SourceClusterId,
                TargetClusterId = target.Id, Engine = BackupEngine.PhysicalPitr, Status = RestoreRunStatus.Succeeded,
                CurrentPhase = "ValidationPassed", NetworkIsolationAcknowledged = true, AllNodesReachedTarget = true,
                IsSameTarget = sameCluster, DestructiveActionAcknowledged = sameCluster,
                RestorePlanJson = Encoding.UTF8.GetString(canonical), RestorePlanHash = Sha(canonical), RequestedBy = Guid.NewGuid(),
                Nodes = nodes.Select(x => new RestoreRunNode { CitusGroupId = x.CitusGroupId, SourceBackupSetId = x.SourceBackupSetId,
                    TargetAgentId = x.TargetAgentId, TargetInstanceId = x.TargetInstanceId, TargetHost = x.TargetEndpointHost!,
                    TargetPort = x.TargetEndpointPort!.Value, Promoted = true, RecoveryTargetReached = true,
                    Status = NodeOperationStatus.Succeeded }).ToList() };
            var address = new CitusAddressReconciliationResultV1(runId, "AddressesReconciled", new string('b', 64), count, 0, now);
            run.Steps.Add(new() { Name = PhysicalRestoreAddressReconciliationService.StepName, Sequence = 1,
                Status = "Succeeded", DetailJson = JsonSerializer.Serialize(address, new JsonSerializerOptions(JsonSerializerDefaults.Web)) });
            var validation = new PostRestoreValidationReportV1(1, runId, "ValidationPassed", new string('e', 64),
                run.RestorePlanHash, address.InputHash, [], now);
            run.Steps.Add(new() { Name = PostRestoreValidationService.StepName, Sequence = 2, Status = "Succeeded",
                DetailJson = JsonSerializer.Serialize(validation, new JsonSerializerOptions(JsonSerializerDefaults.Web)), CompletedAt = now });
            db.Clusters.Add(target); db.RestoreRuns.Add(run); await db.SaveChangesAsync();
            var adapter = new FakeAdapter { IsConfigured = adapterConfigured };
            var options = new TrafficReleaseOptions { Enabled = true, ChallengeLifetimeMinutes = 5,
                ValidationFreshnessMinutes = 15, ManualEvidenceEnabled = manualEnabled,
                AllowSameClusterOverwrite = allowSameCluster,
                AllowedEndpointHosts = nodes.Select(x => x.TargetEndpointHost!).ToArray() };
            var fixture = new Fixture { Db = db, Run = run, Target = target, Adapter = adapter, Time = time, Options = options,
                Service = new(db, adapter, new FakeLeases(), Microsoft.Extensions.Options.Options.Create(options), time) };
            return fixture;
        }
        public static void UpdateFrozen(Fixture f, PhysicalRestorePlanV1 frozen)
        {
            var raw = PhysicalRestorePlanService.Canonical(frozen); f.Run.RestorePlanJson = Encoding.UTF8.GetString(raw);
            f.Run.RestorePlanHash = Sha(raw);
            foreach (var node in frozen.Nodes)
            { var durable = f.Run.Nodes.Single(x => x.CitusGroupId == node.CitusGroupId); durable.TargetHost = node.TargetEndpointHost!; durable.TargetPort = node.TargetEndpointPort!.Value; }
            var step = f.Run.Steps.Single(x => x.Name == PostRestoreValidationService.StepName);
            var report = JsonSerializer.Deserialize<PostRestoreValidationReportV1>(step.DetailJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            step.DetailJson = JsonSerializer.Serialize(report with { RestorePlanHash = f.Run.RestorePlanHash }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            f.Db.SaveChanges();
        }
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class FakeAdapter : ITrafficReleaseAdapter
    {
        public bool IsConfigured { get; set; } = true;
        public int ApplyCalls; public int ReadCalls; public Exception? ApplyFailure; public Exception? ReadFailure;
        public Task<TrafficReleaseAdapterResultV1> ApplyAsync(TrafficReleaseIntentV1 intent, CancellationToken ct)
        { ApplyCalls++; if (ApplyFailure is not null) throw ApplyFailure; return Task.FromResult(Result(intent, false)); }
        public Task<TrafficReleaseAdapterResultV1> ReadBackAsync(TrafficReleaseIntentV1 intent, CancellationToken ct)
        { ReadCalls++; if (ReadFailure is not null) throw ReadFailure; return Task.FromResult(Result(intent, true)); }
        private static TrafficReleaseAdapterResultV1 Result(TrafficReleaseIntentV1 i, bool verified) =>
            new(i.ReleaseId, true, verified, new string('f', 64), "provider/release-1");
    }
    private sealed class FakeLeases : IPhysicalBackupLeaseService
    {
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId, string owner, CancellationToken ct) =>
            Task.FromResult<IPhysicalBackupLeaseHandle?>(new Handle());
        private sealed class Handle : IPhysicalBackupLeaseHandle
        { public CancellationToken LeaseLost => CancellationToken.None; public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }
    private sealed class OneShotLeases : IPhysicalBackupLeaseService
    {
        private int claimed;
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string key, Guid run, string owner, CancellationToken ct) =>
            Task.FromResult<IPhysicalBackupLeaseHandle?>(Interlocked.Exchange(ref claimed, 1) == 0 ? new Handle() : null);
        private sealed class Handle : IPhysicalBackupLeaseHandle
        { public CancellationToken LeaseLost => CancellationToken.None; public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }
    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; public void Advance(TimeSpan value) => now += value; }
}
