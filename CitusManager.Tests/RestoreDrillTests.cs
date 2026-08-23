using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class RestoreDrillTests
{
    [Fact]
    public async Task Disabled_global_or_profile_never_schedules()
    {
        await using var f = Fixture(enabled: false);
        Assert.Equal(0, await f.Service.ScheduleDueAsync(default));
        Assert.Empty(f.Db.RestoreDrillRuns);
        f.Options.Enabled = true; f.Profile.IsEnabled = false;
        await f.Db.SaveChangesAsync();
        Assert.Equal(0, await f.Service.ScheduleDueAsync(default));
    }

    [Theory]
    [InlineData("UTC")]
    [InlineData("Asia/Ho_Chi_Minh")]
    public async Task Due_schedule_is_single_bounded_slot_and_never_implicit_latest(string zone)
    {
        await using var f = Fixture(); f.Profile.TimeZoneId = zone;
        Assert.Equal(1, await f.Service.ScheduleDueAsync(default));
        Assert.Equal(0, await f.Service.ScheduleDueAsync(default));
        var run = Assert.Single(f.Db.RestoreDrillRuns);
        Assert.Equal(f.Point.Id, run.RecoveryPointId);
        Assert.Equal(f.Backup.Id, run.BackupRunId);
        Assert.Equal(f.Profile.ManifestSha256, run.ManifestSha256);
        Assert.True(f.Profile.NextRunAt > f.Now);
    }

    [Theory]
    [InlineData(BackupEngine.PhysicalPitr)]
    [InlineData(BackupEngine.CoordinatedSnapshot)]
    public async Task Both_cluster_restore_engines_dispatch_through_typed_boundary(BackupEngine engine)
    {
        await using var f = Fixture(engine: engine);
        await f.Service.ScheduleDueAsync(default);
        var run = Assert.Single(f.Db.RestoreDrillRuns);
        await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal(RestoreDrillStatus.Succeeded, run.Status);
        Assert.Equal(engine, f.Engine.Engine);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(50)]
    public async Task Full_success_reports_exact_metrics_and_promotes_only_bound_evidence(int nodes)
    {
        await using var f = Fixture(nodes: nodes);
        await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        await f.Service.ExecuteAsync(run.Id, default);
        var saved = await f.Db.RestoreDrillRuns.SingleAsync(x => x.Id == run.Id);
        Assert.Equal(RestoreDrillStatus.Succeeded, saved.Status);
        Assert.Equal(RestoreDrillCleanupStatus.Succeeded, saved.CleanupStatus);
        Assert.True(saved.ValidationPassed); Assert.NotNull(saved.ReportSha256);
        var report = JsonSerializer.Deserialize<RestoreDrillReportV1>(saved.ReportJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(nodes, report.NodeCount); Assert.Equal(nodes, report.PerNodeRestoreDurationMilliseconds.Count);
        Assert.Equal(123456, report.SourceDataSizeBytes); Assert.Equal(9876, report.WalReplayBytes);
        Assert.Equal(BackupRestorability.RestoreDrillPassed, (await f.Db.ClusterRecoveryPoints.FindAsync(f.Point.Id))!.Restorability);
        var backup = (await f.Db.BackupRuns.FindAsync(f.Backup.Id))!;
        Assert.Equal(BackupRestorability.RestoreDrillPassed, backup.Restorability);
        Assert.Equal(saved.Id, backup.LastRestoreDrillRunId); Assert.Equal(saved.ReportSha256, backup.LastRestoreDrillReportSha256);
        Assert.False((await f.Db.RestoreRuns.FindAsync(f.Engine.RestoreId))?.TrafficReleased ?? false);
    }

    [Fact]
    public async Task Unavailable_metrics_are_null_with_explicit_evidence_never_fabricated_zero()
    {
        await using var f = Fixture(); f.Engine.UnavailableMetrics = true;
        await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        await f.Service.ExecuteAsync(run.Id, default);
        var report = JsonSerializer.Deserialize<RestoreDrillReportV1>(run.ReportJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(report.WalReplayBytes); Assert.Null(report.AllNodeBarrierMilliseconds);
        Assert.All(report.PerNodeRestoreDurationMilliseconds.Values, Assert.Null);
        Assert.StartsWith("Unavailable:", report.MetricEvidenceCodes["walReplayVolume"]);
    }

    [Fact]
    public async Task Validation_failure_and_cleanup_uncertainty_never_promote_previous_evidence()
    {
        await using var f = Fixture(cleanup: new FakeCleanup(false, true));
        f.Engine.Throw = true; f.Point.Restorability = BackupRestorability.RecoverySetValidated;
        await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        await f.Service.ExecuteAsync(run.Id, default);
        var saved = await f.Db.RestoreDrillRuns.FindAsync(run.Id);
        Assert.Equal(RestoreDrillStatus.RecoveryRequired, saved!.Status);
        Assert.Equal("BR0801_CLEANUP_UNCERTAIN", saved.SafeErrorCode);
        Assert.Null(saved.ReportJson);
        Assert.Equal(BackupRestorability.RecoverySetValidated, f.Point.Restorability);
    }

    [Fact]
    public async Task Raw_engine_error_is_never_persisted()
    {
        await using var f = Fixture(); f.Engine.Throw = true;
        await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal("BR0801_ENGINE_FAILED", run.SafeErrorCode);
        var persisted = string.Join('|', run.SafeErrorCode, run.PendingFailureCode, run.ReportJson,
            run.CleanupRequestJson, run.CleanupEvidenceJson, run.EngineResultJson);
        Assert.DoesNotContain("raw-secret", persisted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Overlap_and_lease_prevent_concurrent_drills()
    {
        await using var f = Fixture();
        f.Db.RestoreDrillRuns.Add(new RestoreDrillRun
        {
            ProfileId = f.Profile.Id,
            ProfileVersion = 1,
            SourceClusterId = f.Profile.SourceClusterId,
            TargetClusterId = f.Profile.TargetClusterId,
            Engine = f.Profile.Engine,
            BackupRunId = f.Backup.Id,
            RecoveryPointId = f.Point.Id,
            ManifestSha256 = f.Profile.ManifestSha256,
            TopologyFingerprint = f.Profile.TopologyFingerprint,
            ScheduledFor = f.Now,
            Status = RestoreDrillStatus.Running,
            LeaseOwner = "other",
            LeaseExpiresAt = f.Now.AddMinutes(10)
        });
        await f.Db.SaveChangesAsync();
        Assert.Equal(0, await f.Service.ScheduleDueAsync(default));
    }

    [Theory]
    [InlineData("RestoreSucceeded", RestoreDrillStatus.Running)]
    [InlineData("Cleanup", RestoreDrillStatus.CleaningUp)]
    public async Task Expired_lease_resumes_cleanup_only_without_replaying_restore(string phase, RestoreDrillStatus status)
    {
        await using var f = Fixture(); await f.Service.ScheduleDueAsync(default);
        var run = Assert.Single(f.Db.RestoreDrillRuns); var result = f.Engine.Result();
        run.Status = status; run.CurrentPhase = phase; run.LeaseOwner = "dead"; run.LeaseExpiresAt = f.Now.AddMinutes(-1);
        run.RestoreRunId = result.RestoreRunId; run.ValidationPassed = true; run.MutationStarted = true;
        run.EngineResultJson = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        run.EngineResultSha256 = RestoreDrillService.Hash(run.EngineResultJson); f.Profile.IsEnabled = false;
        await f.Db.SaveChangesAsync();
        await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal(0, f.Engine.Calls); Assert.Equal(1, f.Cleanup.Calls);
        Assert.Equal(RestoreDrillStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task Expired_terminal_pending_cleanup_never_replays_restore()
    {
        await using var f = Fixture(); await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        run.Status = RestoreDrillStatus.Running; run.CurrentPhase = "RestoreTerminalPendingCleanup";
        run.LeaseOwner = "dead"; run.LeaseExpiresAt = f.Now.AddMinutes(-1); run.RestoreRunId = Guid.NewGuid();
        run.MutationStarted = true; run.PendingFailureCode = "BR0801_ENGINE_FAILED"; await f.Db.SaveChangesAsync();
        await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal(0, f.Engine.Calls); Assert.Equal(1, f.Cleanup.Calls);
        Assert.Equal(RestoreDrillStatus.RecoveryRequired, run.Status);
    }

    [Fact]
    public async Task Nonexpired_owner_is_not_stolen_and_terminal_state_is_immutable()
    {
        await using var f = Fixture(); await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        run.Status = RestoreDrillStatus.Running; run.LeaseOwner = "live"; run.LeaseExpiresAt = f.Now.AddMinutes(5);
        await f.Db.SaveChangesAsync(); await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal(0, f.Engine.Calls); Assert.Equal("live", run.LeaseOwner);
        run.Status = RestoreDrillStatus.Succeeded; run.LeaseExpiresAt = f.Now.AddMinutes(-1); await f.Db.SaveChangesAsync();
        await f.Service.ExecuteAsync(run.Id, default); Assert.Equal(RestoreDrillStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task Expired_running_restore_boundary_reconciles_exact_engine_once()
    {
        await using var f = Fixture(); await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        run.Status = RestoreDrillStatus.Running; run.CurrentPhase = "RestoreAndValidate";
        run.LeaseOwner = "dead"; run.LeaseExpiresAt = f.Now.AddMinutes(-1); await f.Db.SaveChangesAsync();
        await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal(1, f.Engine.Calls); Assert.Equal(RestoreDrillStatus.Succeeded, run.Status);
    }

    [Theory]
    [InlineData(false, RestoreDrillStatus.Cancelled)]
    [InlineData(true, RestoreDrillStatus.RecoveryRequired)]
    public async Task Cancellation_classification_follows_durable_mutation_boundary(bool afterMutation, RestoreDrillStatus expected)
    {
        await using var f = Fixture(); f.Engine.Cancel = true; f.Engine.CancelAfterMutation = afterMutation;
        await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        await f.Service.ExecuteAsync(run.Id, default);
        Assert.Equal(expected, (await f.Db.RestoreDrillRuns.FindAsync(run.Id))!.Status);
        Assert.Equal(BackupRestorability.RecoverySetValidated, f.Point.Restorability);
    }

    [Fact]
    public async Task Stale_drill_downgrades_deterministically_without_destroying_recovery_evidence()
    {
        await using var f = Fixture(); f.Profile.MaxEvidenceAgeDays = 7;
        f.Point.Restorability = BackupRestorability.RestoreDrillPassed; f.Point.LastRestoreDrillAt = f.Now.AddDays(-8);
        await f.Db.SaveChangesAsync();
        await f.Service.ReconcileStalenessAsync(default);
        Assert.Equal(BackupRestorability.RecoverySetValidated, f.Point.Restorability);
        Assert.Equal(BackupRestorability.RecoverySetValidated, f.Backup.Restorability);
        Assert.NotNull(f.Point.LastRestoreDrillAt);
    }

    [Fact]
    public async Task Resource_cleanup_refuses_unowned_or_unfenced_inventory()
    {
        var adapter = new DisabledRestoreDrillEnvironmentCleanupAdapter(new FakeTimeProvider(DateTimeOffset.UtcNow));
        var receipt = await adapter.PrepareAsync(new(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            BackupEngine.PhysicalPitr, new string('a', 64), "{}", "cleanup", [], new string('b', 64)), default);
        var result = await adapter.ReadBackAsync(receipt, default);
        Assert.False(result.Complete); Assert.True(result.Uncertain); Assert.False(result.TargetsStopped);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Typed_cleanup_requires_exact_durable_prepare_and_readback_binding(bool foreign, bool expectedComplete)
    {
        await using var f = Fixture(); await f.Service.ScheduleDueAsync(default); var run = Assert.Single(f.Db.RestoreDrillRuns);
        run.RestoreRunId = Guid.NewGuid();
        var resource = new RestoreDrillResource
        {
            RestoreDrillRunId = run.Id,
            ResourceType = "snapshot-volume:AwsEbs",
            ProviderResourceId = "vol-owned",
            OwnershipToken = new string('a', 64),
            IdempotencyToken = "token-owned"
        };
        f.Db.RestoreDrillResources.Add(resource); await f.Db.SaveChangesAsync();
        var adapter = new FakeCleanupAdapter(foreign);
        var cleaner = new TypedRestoreDrillCleanup(f.Db, new RestoreDrillEnvironmentCleanupAdapterFactory([adapter]));
        var result = await cleaner.CleanupAsync(run, [resource], default);
        Assert.Equal(expectedComplete, result.Complete); Assert.Equal(expectedComplete, resource.DeleteConfirmed);
        if (expectedComplete)
        {
            Assert.True(RestoreDrillService.FixedHash(run.CleanupRequestJson!, run.CleanupRequestSha256));
            Assert.True(RestoreDrillService.FixedHash(run.CleanupEvidenceJson!, run.CleanupEvidenceSha256));
        }
    }

    private static FixtureState Fixture(bool enabled = true, int nodes = 4, IRestoreDrillCleanup? cleanup = null,
        BackupEngine engine = BackupEngine.PhysicalPitr)
    {
        var now = new DateTimeOffset(2026, 8, 23, 0, 0, 0, TimeSpan.Zero);
        var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var backup = new BackupRun
        {
            Id = Guid.NewGuid(),
            ClusterId = Guid.NewGuid(),
            Engine = engine,
            Status = BackupRunStatus.Succeeded,
            Restorability = BackupRestorability.RecoverySetValidated,
            ManifestJson = "{\"signed\":true}",
            ManifestHmac = "h",
            CreatedAt = now.AddHours(-4),
            PolicySnapshotJson = "{}"
        };
        db.BackupRuns.Add(backup);
        var point = new ClusterRecoveryPoint
        {
            Id = Guid.NewGuid(),
            ClusterId = backup.ClusterId,
            BackupRunId = backup.Id,
            Engine = engine,
            Restorability = BackupRestorability.RecoverySetValidated,
            TopologyFingerprint = new string('b', 64),
            ManifestJson = backup.ManifestJson,
            CreatedAt = now.AddHours(-4)
        };
        db.ClusterRecoveryPoints.Add(point);
        var profile = new RestoreDrillEnvironmentProfile
        {
            Name = "isolated",
            SourceClusterId = backup.ClusterId,
            TargetClusterId = Guid.NewGuid(),
            Engine = engine,
            BackupRunId = backup.Id,
            RecoveryPointId = point.Id,
            ManifestSha256 = RestoreDrillService.Hash(point.ManifestJson),
            TopologyFingerprint = point.TopologyFingerprint,
            EnginePlanJson = "{}",
            NetworkIsolated = true,
            IsEnabled = true,
            AcknowledgedBy = Guid.NewGuid(),
            AcknowledgedAt = now.AddDays(-1),
            NextRunAt = now.AddMinutes(-1),
            ScheduleUnit = BackupScheduleUnit.Day,
            ScheduleInterval = 1,
            RunAtLocalTime = new TimeOnly(2, 0),
            TimeZoneId = "UTC",
            CleanupAdapter = "Fake",
            CleanupConfigurationProfileId = "isolated-v1"
        };
        db.RestoreDrillEnvironmentProfiles.Add(profile); db.SaveChanges();
        var fakeEngine = new FakeEngine(nodes, engine);
        var options = new RestoreDrillOptions { Enabled = enabled, MaximumProfilesPerSweep = 100, LeaseMinutes = 30 };
        var clock = new FakeTimeProvider(now);
        var fakeCleanup = cleanup as FakeCleanup ?? new FakeCleanup(true, false);
        var service = new RestoreDrillService(db, [fakeEngine], cleanup ?? fakeCleanup, Options.Create(options), clock,
            new PermissiveRecoveryFeatureGate());
        return new(db, profile, backup, point, fakeEngine, fakeCleanup, service, options, now);
    }

    private sealed class FakeEngine(int nodes, BackupEngine engine) : IRestoreDrillEngine
    {
        public BackupEngine Engine => engine; public bool Throw; public bool Cancel; public bool CancelAfterMutation;
        public Guid RestoreId = Guid.NewGuid(); public int Calls; public bool UnavailableMetrics;
        public async Task<RestoreDrillEngineResult> RestoreAndValidateAsync(RestoreDrillRun run, RestoreDrillEnvironmentProfile profile,
            Func<CancellationToken, Task> markMutation, CancellationToken ct)
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("password=raw-secret");
            if (Cancel && !CancelAfterMutation) throw new OperationCanceledException();
            await markMutation(ct);
            if (Cancel) throw new OperationCanceledException();
            var durations = Enumerable.Range(0, nodes).ToDictionary(x => x, x => 100L + x);
            return Result();
        }
        public RestoreDrillEngineResult Result() => UnavailableMetrics
            ? new(RestoreId, null, null, 3, Enumerable.Range(0, nodes).ToDictionary(x => x, _ => (long?)null), null, null,
                new string('e', 64), new Dictionary<string, string> { ["walReplayVolume"] = "Unavailable:ProviderEvidenceMissing" })
            : new(RestoreId, 123456, 9876, 3, Enumerable.Range(0, nodes).ToDictionary(x => x, x => (long?)(100L + x)),
                200, 300, new string('e', 64), new Dictionary<string, string> { ["all"] = "test-evidence" });
    }
    private sealed class FakeCleanup(bool complete, bool uncertain) : IRestoreDrillCleanup
    {
        public int Calls;
        public Task<RestoreDrillCleanupResult> CleanupAsync(RestoreDrillRun run, IReadOnlyList<RestoreDrillResource> resources, CancellationToken ct)
        {
            Calls++;
            if (complete)
            {
                run.CleanupEvidenceJson = "{\"complete\":true,\"targetsStopped\":true}";
                run.CleanupEvidenceSha256 = RestoreDrillService.Hash(run.CleanupEvidenceJson);
            }
            return Task.FromResult(new RestoreDrillCleanupResult(complete, uncertain, uncertain ? "provider secret raw" : null));
        }
    }
    private sealed class FakeCleanupAdapter(bool foreign) : IRestoreDrillEnvironmentCleanupAdapter
    {
        public string Name => "Fake";
        public Task<RestoreDrillCleanupReceiptV1> PrepareAsync(RestoreDrillCleanupRequestV1 request, CancellationToken ct) =>
            Task.FromResult(new RestoreDrillCleanupReceiptV1(1, Name, "request-1", request.InputSha256, DateTimeOffset.UtcNow));
        public Task<RestoreDrillCleanupReadbackV1> ReadBackAsync(RestoreDrillCleanupReceiptV1 receipt, CancellationToken ct) =>
            Task.FromResult(new RestoreDrillCleanupReadbackV1(1, Name, receipt.RequestId,
                foreign ? new string('f', 64) : receipt.InputSha256, true, true, !foreign, foreign,
                foreign ? "FOREIGN" : "CLEANUP_CONFIRMED", DateTimeOffset.UtcNow));
    }
    private sealed class FakeTimeProvider(DateTimeOffset value) : TimeProvider { public override DateTimeOffset GetUtcNow() => value; }
    private sealed record FixtureState(ControlDbContext Db, RestoreDrillEnvironmentProfile Profile, BackupRun Backup,
        ClusterRecoveryPoint Point, FakeEngine Engine, FakeCleanup Cleanup, RestoreDrillService Service, RestoreDrillOptions Options,
        DateTimeOffset Now) : IAsyncDisposable
    { public ValueTask DisposeAsync() => Db.DisposeAsync(); }
}
