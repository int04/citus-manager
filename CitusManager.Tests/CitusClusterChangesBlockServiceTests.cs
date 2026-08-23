using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CitusManager.Tests;

public sealed class CitusClusterChangesBlockServiceTests
{
    [Fact]
    public void Capability_detection_is_exact_extension_owned_and_fixed_sql()
    {
        var sql = CitusClusterChangesBlockDatabase.CapabilitySql;
        Assert.Contains("to_regprocedure(r.signature)", sql);
        Assert.Contains("d.deptype = 'e'", sql);
        Assert.Contains("e.extname = 'citus'", sql);
        Assert.Contains("citus_cluster_changes_block(integer)", sql);
        Assert.Contains("citus_cluster_changes_unblock()", sql);
        Assert.Contains("citus_cluster_changes_block_status()", sql);
        Assert.DoesNotContain("citus_version()", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Identifier_quoting_cannot_escape_schema_identifier()
    {
        Assert.Equal("\"public\"", CitusClusterChangesBlockDatabase.Quote("public"));
        Assert.Equal("\"x\"\";drop schema public;--\"",
            CitusClusterChangesBlockDatabase.Quote("x\";drop schema public;--"));
    }

    [Fact]
    public void Dedicated_credential_must_be_enabled_and_different_from_normal_and_recovery_roles()
    {
        var cluster = Cluster();
        Assert.False(Database(new() { Enabled = false, Username = "snapshot", Password = "x" }, "recovery").IsConfiguredFor(cluster));
        Assert.False(Database(new() { Enabled = true, Username = "app", Password = "x" }, "recovery").IsConfiguredFor(cluster));
        Assert.False(Database(new() { Enabled = true, Username = "recovery", Password = "x" }, "recovery").IsConfiguredFor(cluster));
        Assert.True(Database(new() { Enabled = true, Username = "snapshot", Password = "x" }, "recovery").IsConfiguredFor(cluster));
    }

    [Fact]
    public async Task Dispose_releases_with_independent_token_and_proves_inactive()
    {
        var fixture = Fixture();
        await using (await fixture.Service.AcquireAsync(fixture.Cluster.Id, Guid.NewGuid(), "manager-a", fixture.Actor, default)) { }

        Assert.Equal(1, fixture.Database.ReleaseChecks);
        Assert.Equal(1, fixture.Database.ReleaseCalls);
        Assert.False(fixture.Database.ReleaseTokenWasCancelled);
        var row = Assert.Single(fixture.Db.SnapshotBlockOperations);
        Assert.Equal(SnapshotBlockPhase.Inactive, row.Phase);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task Cancellation_after_possible_acquire_prioritizes_bounded_release_and_leaves_no_active_owned_block()
    {
        var fixture = Fixture();
        fixture.Database.ThrowAfterPrepared = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.AcquireAsync(
            fixture.Cluster.Id, Guid.NewGuid(), "manager-a", fixture.Actor, CancellationToken.None));

        Assert.Equal(1, fixture.Database.ReleaseChecks);
        Assert.Equal(0, fixture.Database.ReleaseCalls);
        Assert.False(fixture.Database.ReleaseTokenWasCancelled);
        Assert.DoesNotContain(fixture.Db.SnapshotBlockOperations, x =>
            x.Phase is SnapshotBlockPhase.Starting or SnapshotBlockPhase.Active or SnapshotBlockPhase.Releasing);
    }

    [Fact]
    public async Task External_block_winning_acquire_race_is_never_unblocked()
    {
        var fixture = Fixture();
        fixture.Database.ThrowAfterPrepared = true;
        fixture.Database.StatusAfterPreparedFailure = Active(999);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.AcquireAsync(
            fixture.Cluster.Id, Guid.NewGuid(), "manager-a", fixture.Actor, default));

        Assert.Equal(0, fixture.Database.ReleaseCalls);
        Assert.Equal(SnapshotBlockPhase.Uncertain, Assert.Single(fixture.Db.SnapshotBlockOperations).Phase);
        Assert.Single(fixture.Db.Alerts);
    }

    [Fact]
    public async Task Owned_timeout_then_external_reacquire_before_dispose_is_never_unblocked()
    {
        var fixture = Fixture();
        var handle = await fixture.Service.AcquireAsync(
            fixture.Cluster.Id, Guid.NewGuid(), "manager-a", fixture.Actor, default);
        fixture.Database.Status = Active(999);

        await handle.DisposeAsync();

        Assert.Equal(0, fixture.Database.ReleaseCalls);
        Assert.Equal(SnapshotBlockPhase.Uncertain, Assert.Single(fixture.Db.SnapshotBlockOperations).Phase);
    }

    [Fact]
    public async Task Stale_pid_reuse_outside_durable_window_is_never_unblocked()
    {
        var fixture = Fixture();
        var handle = await fixture.Service.AcquireAsync(
            fixture.Cluster.Id, Guid.NewGuid(), "manager-a", fixture.Actor, default);
        var row = Assert.Single(fixture.Db.SnapshotBlockOperations);
        fixture.Database.Status = Active(row.RequestorPid!.Value, row.DeadlineAt.AddSeconds(1));

        await handle.DisposeAsync();

        Assert.Equal(0, fixture.Database.ReleaseCalls);
        Assert.Equal(SnapshotBlockPhase.Uncertain, row.Phase);
    }

    [Fact]
    public async Task Unsafe_timeout_budget_fails_before_any_database_block_call()
    {
        var fixture = Fixture(new() { Enabled = true, Username = "snapshot", Password = "x",
            BlockTimeoutMilliseconds = 40_000, SnapshotAcknowledgementBudgetMilliseconds = 30_000,
            SafetyMarginMilliseconds = 10_000 });

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AcquireAsync(
            fixture.Cluster.Id, Guid.NewGuid(), "manager-a", fixture.Actor, default));
        Assert.Equal(0, fixture.Database.AcquireCalls);
    }

    [Fact]
    public async Task Unowned_emergency_unblock_is_denied_by_default()
    {
        var fixture = Fixture();
        fixture.Database.Status = Active(999);
        var prepared = await fixture.Service.PrepareEmergencyAsync(fixture.Cluster.Id, null, fixture.Actor, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ConfirmEmergencyAsync(
            fixture.Cluster.Id, prepared.ChallengeId, prepared.ConfirmationPhrase, true, fixture.Actor, default));
        Assert.Equal(0, fixture.Database.ReleaseCalls);
    }

    [Fact]
    public async Task Emergency_owned_classification_rejects_stale_pid_reuse()
    {
        var fixture = Fixture(); var runId = Guid.NewGuid();
        fixture.Database.Status = Active(777);
        fixture.Db.SnapshotBlockOperations.Add(new SnapshotBlockOperation
        {
            ClusterId = fixture.Cluster.Id, RunId = runId, OwnerInstanceId = "old-manager",
            InputHash = new string('A', 64), Phase = SnapshotBlockPhase.Uncertain, RequestorPid = 777,
            TimeoutMilliseconds = 60_000, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(-9), HeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            ActorId = fixture.Actor
        });
        await fixture.Db.SaveChangesAsync();
        var prepared = await fixture.Service.PrepareEmergencyAsync(fixture.Cluster.Id, runId, fixture.Actor, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ConfirmEmergencyAsync(
            fixture.Cluster.Id, prepared.ChallengeId, prepared.ConfirmationPhrase, false, fixture.Actor, default));

        Assert.Equal(0, fixture.Database.ReleaseCalls);
    }

    [Fact]
    public async Task Startup_watchdog_releases_only_stale_matching_manager_owned_block()
    {
        var f = await WatchdogFixture(1);
        var cluster = f.Clusters[0];
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            db.SnapshotBlockOperations.Add(new SnapshotBlockOperation
            {
                ClusterId = cluster.Id, RunId = Guid.NewGuid(), OwnerInstanceId = "dead-manager",
                InputHash = new string('A', 64), Phase = SnapshotBlockPhase.Active, RequestorPid = 777,
                WorkerPid = 123, TimeoutMilliseconds = 60_000, NodeCount = 3,
                BlockStartTime = null, HeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(1), StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                ActorId = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        await f.Watchdog.ReconcileAsync(default);

        Assert.Equal(1, f.Database.ReleaseCalls);
        await using var verify = f.Provider.CreateAsyncScope();
        Assert.Equal(SnapshotBlockPhase.Inactive,
            (await verify.ServiceProvider.GetRequiredService<ControlDbContext>().SnapshotBlockOperations.SingleAsync()).Phase);
    }

    [Fact]
    public async Task Startup_watchdog_never_releases_external_block_and_raises_critical_alert()
    {
        var f = await WatchdogFixture(1);
        await f.Watchdog.ReconcileAsync(default);

        Assert.Equal(0, f.Database.ReleaseCalls);
        await using var verify = f.Provider.CreateAsyncScope();
        var alert = Assert.Single(verify.ServiceProvider.GetRequiredService<ControlDbContext>().Alerts);
        Assert.Equal(AlertSeverity.Critical, alert.Severity);
        Assert.Contains("Admin", alert.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Startup_watchdog_refuses_same_pid_external_reacquire_outside_owned_window()
    {
        var f = await WatchdogFixture(1); var cluster = f.Clusters[0];
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            db.SnapshotBlockOperations.Add(new SnapshotBlockOperation
            {
                ClusterId = cluster.Id, RunId = Guid.NewGuid(), OwnerInstanceId = "dead-manager",
                InputHash = new string('A', 64), Phase = SnapshotBlockPhase.Active, RequestorPid = 777,
                TimeoutMilliseconds = 60_000, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                DeadlineAt = DateTimeOffset.UtcNow.AddMinutes(-9), HeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                ActorId = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }
        f.Database.Status = Active(777, DateTimeOffset.UtcNow);

        await f.Watchdog.ReconcileAsync(default);

        Assert.Equal(0, f.Database.ReleaseCalls);
        await using var verify = f.Provider.CreateAsyncScope();
        Assert.Equal(SnapshotBlockPhase.Uncertain,
            (await verify.ServiceProvider.GetRequiredService<ControlDbContext>().SnapshotBlockOperations.SingleAsync()).Phase);
    }

    [Fact]
    public async Task Startup_watchdog_cluster_scan_is_bounded_to_fifty()
    {
        var f = await WatchdogFixture(55, inactive: true);
        await f.Watchdog.ReconcileAsync(default);
        Assert.Equal(50, f.Database.StatusCalls);
    }

    private static TestFixture Fixture(CitusClusterChangesBlockOptions? options = null)
    {
        options ??= new() { Enabled = true, Username = "snapshot", Password = "x", HeartbeatSeconds = 60 };
        var dbOptions = new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new ControlDbContext(dbOptions); var cluster = Cluster(); db.Clusters.Add(cluster); db.SaveChanges();
        var fake = new FakeDatabase(); var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var service = new CitusClusterChangesBlockService(db, fake, new FakeLeases(), Options.Create(options),
            TimeProvider.System, services.GetRequiredService<IServiceScopeFactory>());
        return new(db, cluster, Guid.NewGuid(), fake, service);
    }

    private static async Task<WatchdogFixtureData> WatchdogFixture(int clusterCount, bool inactive = false)
    {
        var databaseName = Guid.NewGuid().ToString();
        var options = new CitusClusterChangesBlockOptions { Enabled = true, Username = "snapshot", Password = "x",
            HeartbeatSeconds = 10, StartupScanLimit = 50 };
        var fake = new FakeDatabase { Status = inactive
            ? new(CitusClusterChangeBlockState.Inactive, null, null, null, null, null)
            : Active(777) };
        var services = new ServiceCollection();
        services.AddDbContext<ControlDbContext>(x => x.UseInMemoryDatabase(databaseName));
        services.AddSingleton<ICitusClusterChangesBlockDatabase>(fake);
        services.AddSingleton<IPhysicalBackupLeaseService, FakeLeases>();
        services.AddSingleton<IOptions<CitusClusterChangesBlockOptions>>(Options.Create(options));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ICitusClusterChangesBlockService, CitusClusterChangesBlockService>();
        var provider = services.BuildServiceProvider();
        var clusters = Enumerable.Range(0, clusterCount).Select(i => new ClusterProfile
            { Id = Guid.NewGuid(), Name = $"c{i}", Host = $"db{i}", Database = "postgres", Username = "app" }).ToArray();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>(); db.Clusters.AddRange(clusters); await db.SaveChangesAsync();
        }
        var watchdog = new SnapshotBlockStartupWatchdog(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options), TimeProvider.System, NullLogger<SnapshotBlockStartupWatchdog>.Instance);
        return new(provider, fake, watchdog, clusters);
    }

    private static CitusClusterChangesBlockDatabase Database(CitusClusterChangesBlockOptions options, string recovery) =>
        new(Options.Create(options), Options.Create(new CitusRecoveryPointOptions { Enabled = true, Username = recovery, Password = "x" }));

    private static ClusterProfile Cluster() => new() { Id = Guid.NewGuid(), Name = "c", Host = "db", Database = "postgres", Username = "app" };
    private static ClusterChangesBlockStatus Active(int pid, DateTimeOffset? blockStart = null) =>
        new(CitusClusterChangeBlockState.Active, 123, pid, blockStart ?? DateTimeOffset.UtcNow, 60_000, 3);

    private sealed record TestFixture(ControlDbContext Db, ClusterProfile Cluster, Guid Actor,
        FakeDatabase Database, CitusClusterChangesBlockService Service);
    private sealed record WatchdogFixtureData(ServiceProvider Provider, FakeDatabase Database,
        SnapshotBlockStartupWatchdog Watchdog, ClusterProfile[] Clusters);

    private sealed class FakeDatabase : ICitusClusterChangesBlockDatabase
    {
        public int AcquireCalls;
        public int ReleaseCalls;
        public int ReleaseChecks;
        public int StatusCalls;
        public bool ReleaseTokenWasCancelled;
        public bool ThrowAfterPrepared;
        public ClusterChangesBlockStatus? StatusAfterPreparedFailure;
        public ClusterChangesBlockStatus Status = new(CitusClusterChangeBlockState.Inactive, null, null, null, null, null);
        public bool IsConfiguredFor(ClusterProfile cluster) => true;
        public Task<ClusterChangesBlockStatus> GetStatusAsync(ClusterProfile cluster, CancellationToken ct)
        { StatusCalls++; return Task.FromResult(Status); }
        public async Task<ClusterChangesBlockStatus> AcquireAsync(ClusterProfile cluster, int timeoutMilliseconds,
            Func<SnapshotBlockPreparedEvidence, CancellationToken, Task> beforeBlock, CancellationToken ct)
        {
            AcquireCalls++;
            // Simulate durable prepare even when caller cancellation arrives at the command boundary.
            await beforeBlock(new(777), CancellationToken.None);
            if (ThrowAfterPrepared)
            {
                if (StatusAfterPreparedFailure is not null) Status = StatusAfterPreparedFailure;
                throw new OperationCanceledException(ct);
            }
            return Status = Active(777);
        }
        public Task<ClusterChangesBlockStatus> ReleaseExpectedAsync(ClusterProfile cluster,
            SnapshotBlockOwnershipEvidence expected, CancellationToken ct)
        {
            ReleaseChecks++; ReleaseTokenWasCancelled = ct.IsCancellationRequested;
            if (Status.IsInactive) return Task.FromResult(Status);
            if (!CitusClusterChangesBlockDatabase.MatchesOwnership(Status, expected))
                throw new SnapshotBlockOwnershipMismatchException();
            ReleaseCalls++;
            return Task.FromResult(Status = new(CitusClusterChangeBlockState.Inactive, null, null, null, null, null));
        }
    }

    private sealed class FakeLeases : IPhysicalBackupLeaseService
    {
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId, string ownerInstanceId, CancellationToken cancellationToken) =>
            Task.FromResult<IPhysicalBackupLeaseHandle?>(new Handle());
        private sealed class Handle : IPhysicalBackupLeaseHandle
        { public CancellationToken LeaseLost => CancellationToken.None; public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }
}
