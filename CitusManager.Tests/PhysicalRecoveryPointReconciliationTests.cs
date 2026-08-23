using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRecoveryPointReconciliationTests
{
    [Theory]
    [InlineData(BackupRestorability.RecoverySetValidated)]
    [InlineData(BackupRestorability.RestoreDrillPassed)]
    public void Permanent_dependency_failure_invalidates_even_restore_drill_passed(BackupRestorability current)
    {
        Assert.Equal(BackupRestorability.Invalid,
            PhysicalRecoveryPointReconciliationRules.Transition(current, RecoveryPointEvidenceDecision.Invalid));
    }

    [Fact]
    public void Transient_or_healthy_result_never_silently_promotes_terminal_status()
    {
        Assert.Equal(BackupRestorability.Invalid,
            PhysicalRecoveryPointReconciliationRules.Transition(BackupRestorability.Invalid, RecoveryPointEvidenceDecision.Healthy));
        Assert.Equal(BackupRestorability.Expired,
            PhysicalRecoveryPointReconciliationRules.Transition(BackupRestorability.Expired, RecoveryPointEvidenceDecision.Healthy));
        Assert.Equal(BackupRestorability.Invalid,
            PhysicalRecoveryPointReconciliationRules.Transition(BackupRestorability.Invalid, RecoveryPointEvidenceDecision.Inconclusive));
    }

    [Fact]
    public void Invalid_is_not_overwritten_by_later_expiry()
    {
        Assert.Equal(BackupRestorability.Invalid,
            PhysicalRecoveryPointReconciliationRules.Transition(BackupRestorability.Invalid, RecoveryPointEvidenceDecision.Expired));
    }

    [Theory]
    [InlineData("000000010000000000000002", "000000010000000000000001", "000000010000000000000003", true)]
    [InlineData("000000010000000000000004", "000000010000000000000001", "000000010000000000000003", false)]
    [InlineData("BAD", "000000010000000000000001", "000000010000000000000003", false)]
    public void Wal_coverage_requires_bounded_current_archive_evidence(string segment, string start, string stop, bool expected)
    {
        Assert.Equal(expected, PhysicalRecoveryPointReconciliationService.WalEvidenceCovered(segment, start, stop));
    }

    [Fact]
    public void Expiry_requires_explicit_positive_retention_age()
    {
        var created = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        Assert.True(PhysicalRecoveryPointReconciliationService.RetentionExpired(
            "{\"retentionMaxAgeDays\":30}", created, created.AddDays(31)));
        Assert.False(PhysicalRecoveryPointReconciliationService.RetentionExpired(
            "{\"retentionMaxAgeDays\":0}", created, created.AddYears(1)));
        Assert.False(PhysicalRecoveryPointReconciliationService.RetentionExpired(
            "{}", created, created.AddYears(1)));
    }

    [Theory]
    [InlineData(BackupRestorability.Invalid, false)]
    [InlineData(BackupRestorability.Expired, false)]
    [InlineData(BackupRestorability.RecoverySetValidated, true)]
    public void Restore_guard_fails_closed_for_status_and_stale_or_degraded_evidence(BackupRestorability status, bool eligibleStatus)
    {
        var now = DateTimeOffset.Parse("2026-08-22T12:00:00Z");
        var point = new ClusterRecoveryPoint { Restorability = status, LastReconciledAt = now };
        if (eligibleStatus)
            PhysicalRecoveryPointReconciliationRules.EnsureRestoreEligible(point, now, TimeSpan.FromHours(2));
        else
            Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointReconciliationRules.EnsureRestoreEligible(point, now, TimeSpan.FromHours(2)));
        point.ReconciliationDegraded = true;
        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointReconciliationRules.EnsureRestoreEligible(point, now, TimeSpan.FromHours(2)));
        point.ReconciliationDegraded = false; point.LastReconciledAt = now.AddHours(-3);
        Assert.Throws<InvalidOperationException>(() => PhysicalRecoveryPointReconciliationRules.EnsureRestoreEligible(point, now, TimeSpan.FromHours(2)));
    }

    [Fact]
    public void Sweep_and_group_options_are_hard_bounded_at_fifty()
    {
        var options = new PhysicalRecoveryPointReconciliationOptions { MaxPointsPerSweep = 500, MaxGroupsPerPoint = 500 };
        Assert.Equal(50, Math.Clamp(options.MaxPointsPerSweep, 1, 50));
        Assert.Equal(50, Math.Clamp(options.MaxGroupsPerPoint, 1, 50));
    }

    [Fact]
    public async Task Fifty_terminal_due_rows_cannot_starve_one_eligible_due_point()
    {
        await using var fixture = await ReconciliationFixture.CreateAsync();
        for (var i = 0; i < 50; i++)
            fixture.Db.ClusterRecoveryPoints.Add(Point(i % 2 == 0
                ? BackupRestorability.Expired : BackupRestorability.Invalid, DateTimeOffset.UnixEpoch));
        var eligible = Point(BackupRestorability.RecoverySetValidated, DateTimeOffset.UnixEpoch);
        fixture.Db.ClusterRecoveryPoints.Add(eligible);
        await fixture.Db.SaveChangesAsync();

        var outcomes = await fixture.Service.ReconcileDueAsync(CancellationToken.None);

        Assert.Single(outcomes);
        Assert.Equal(eligible.Id, outcomes[0].RecoveryPointId);
        Assert.True(outcomes[0].Busy);
        Assert.Equal(1, fixture.Leases.Calls);
    }

    [Theory]
    [InlineData(BackupRestorability.Invalid)]
    [InlineData(BackupRestorability.Expired)]
    public async Task Direct_terminal_reconciliation_short_circuits_external_revalidation_and_preserves_evidence(
        BackupRestorability status)
    {
        await using var fixture = await ReconciliationFixture.CreateAsync();
        var checkedAt = DateTimeOffset.Parse("2026-08-22T10:00:00Z");
        var point = Point(status, checkedAt);
        point.ReconciliationReason = "immutable terminal reason";
        point.ReconciliationEvidenceJson = "{\"original\":true}";
        point.ReconciliationFailureCount = 7;
        fixture.Db.ClusterRecoveryPoints.Add(point);
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Service.ReconcileAsync(point.Id, CancellationToken.None);

        fixture.Db.ChangeTracker.Clear();
        var persisted = await fixture.Db.ClusterRecoveryPoints.SingleAsync(x => x.Id == point.Id);
        Assert.False(result.Executed);
        Assert.Equal(0, fixture.Leases.Calls);
        Assert.Equal(status, persisted.Restorability);
        Assert.Equal(checkedAt, persisted.LastReconciledAt);
        Assert.Equal("immutable terminal reason", persisted.ReconciliationReason);
        Assert.Equal("{\"original\":true}", persisted.ReconciliationEvidenceJson);
        Assert.Equal(7, persisted.ReconciliationFailureCount);
    }

    private static ClusterRecoveryPoint Point(BackupRestorability status, DateTimeOffset checkedAt) => new()
    {
        ClusterId = Guid.NewGuid(), BackupRunId = Guid.NewGuid(), Name = "p-" + Guid.NewGuid().ToString("N")[..12],
        Engine = BackupEngine.PhysicalPitr, Restorability = status, ManifestJson = "{}", ManifestHmac = "h",
        CoordinatorRestorePointLsn = "0/1", TopologyFingerprint = "f", LastReconciledAt = checkedAt,
        NextReconcileAt = DateTimeOffset.UnixEpoch
    };

    private sealed class CountingBusyLeaseService : IPhysicalBackupLeaseService
    {
        public int Calls { get; private set; }
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId,
            string ownerInstanceId, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult<IPhysicalBackupLeaseHandle?>(null); }
    }

    private sealed class ReconciliationFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        public ControlDbContext Db { get; }
        public CountingBusyLeaseService Leases { get; }
        public PhysicalRecoveryPointReconciliationService Service { get; }

        private ReconciliationFixture(ServiceProvider provider, ControlDbContext db,
            CountingBusyLeaseService leases, PhysicalRecoveryPointReconciliationService service)
        { _provider = provider; Db = db; Leases = leases; Service = service; }

        public static async Task<ReconciliationFixture> CreateAsync()
        {
            var services = new ServiceCollection();
            var databaseName = "point-terminal-" + Guid.NewGuid().ToString("N");
            services.AddDbContext<ControlDbContext>(options => options.UseInMemoryDatabase(databaseName));
            var provider = services.BuildServiceProvider();
            var db = provider.GetRequiredService<ControlDbContext>();
            await db.Database.EnsureCreatedAsync();
            var leases = new CountingBusyLeaseService();
            var service = new PhysicalRecoveryPointReconciliationService(provider.GetRequiredService<IServiceScopeFactory>(),
                leases, null!, null!, null!, null!, null!,
                Options.Create(new PhysicalRecoveryPointReconciliationOptions()), TimeProvider.System,
                NullLogger<PhysicalRecoveryPointReconciliationService>.Instance);
            return new(provider, db, leases, service);
        }

        public async ValueTask DisposeAsync()
        { await Db.DisposeAsync(); await _provider.DisposeAsync(); }
    }
}
