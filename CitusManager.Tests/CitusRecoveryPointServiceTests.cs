using System.Collections.Concurrent;
using System.Text;
using CitusManager.Domain;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Endpoints;
using CitusManager.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CitusManager.Tests;

public sealed class CitusRecoveryPointServiceTests
{
    [Fact]
    public void Generated_names_are_unique_ascii_and_within_postgresql_limit()
    {
        var timestamp = new DateTimeOffset(2026, 8, 22, 12, 34, 56, 789, TimeSpan.Zero);
        var first = CitusRecoveryPointService.GenerateName(timestamp, Guid.NewGuid());
        var second = CitusRecoveryPointService.GenerateName(timestamp, Guid.NewGuid());

        Assert.NotEqual(first, second);
        Assert.InRange(Encoding.UTF8.GetByteCount(first), 1, 63);
        Assert.Matches("^[a-z0-9_]+$", first);
    }

    [Fact]
    public void Exact_extension_signature_and_parameterized_schema_qualified_call_are_fixed()
    {
        Assert.Equal("citus_create_restore_point(text)", CitusRecoveryPointService.RequiredSignature);
        Assert.Equal("SELECT \"public\".citus_create_restore_point($1)::text",
            HighImpactRestorePointExecutor.BuildCallSql("public"));
        Assert.DoesNotContain("{restorePointName}", HighImpactRestorePointExecutor.BuildCallSql("public"));
    }

    [Fact]
    public void Typed_confirmation_is_exact_and_cluster_bound()
    {
        var clusterId = Guid.NewGuid();
        CitusRecoveryPointService.RequireConfirmation(clusterId,
            CitusRecoveryPointService.ExpectedConfirmation(clusterId));
        Assert.Throws<InvalidOperationException>(() =>
            CitusRecoveryPointService.RequireConfirmation(clusterId,
                CitusRecoveryPointService.ExpectedConfirmation(Guid.NewGuid())));
    }

    [Fact]
    public void Endpoint_requires_admin_antiforgery_and_named_rate_limit()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAntiforgery();
        builder.Services.AddScoped<IBackupService>(_ => null!);
        builder.Services.AddScoped<IRestoreService>(_ => null!);
        builder.Services.AddScoped<IBackupProfileService>(_ => null!);
        builder.Services.AddScoped<IPhysicalRepositoryProfileService>(_ => null!);
        builder.Services.AddScoped<ControlDbContext>(_ => null!);
        var app = builder.Build();
        app.MapBackupEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints)
            .OfType<RouteEndpoint>().Single(x =>
                x.RoutePattern.RawText == "/api/clusters/{clusterId:guid}/cluster-restore-points");

        Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), x => x.Policy == "Admin");
        Assert.Equal("backup-administration",
            endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
    }

    [Fact]
    public void Dedicated_connection_never_falls_back_to_cluster_metadata_credential()
    {
        var executor = new HighImpactRestorePointExecutor(Options.Create(new CitusRecoveryPointOptions
        {
            Enabled = true,
            Username = "restore_point_role",
            Password = "separate-secret",
            CommandTimeoutSeconds = 12
        }));
        var cluster = Cluster();
        cluster.Username = "metadata_role";
        cluster.ProtectedPassword = "protected-metadata-secret";

        var parsed = new NpgsqlConnectionStringBuilder(executor.BuildConnectionString(cluster));

        Assert.Equal("restore_point_role", parsed.Username);
        Assert.Equal("separate-secret", parsed.Password);
        Assert.NotEqual(cluster.Username, parsed.Username);
        Assert.DoesNotContain(cluster.ProtectedPassword, parsed.ConnectionString, StringComparison.Ordinal);

        cluster.Username = "RESTORE_POINT_ROLE";
        Assert.False(executor.IsConfiguredFor(cluster));
    }

    [Fact]
    public async Task Missing_capability_fails_before_high_impact_call_and_is_audited()
    {
        var store = new FakeStore();
        var executor = new FakeExecutor { IsConfiguredValue = true };
        var service = CreateService(store, executor, new FakeCapabilities([]));

        var result = await RunAsync(service, store.Cluster.Id, Guid.NewGuid());

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(CitusRecoveryPointService.GenericCapabilityError, result.SafeError);
        Assert.Equal(0, executor.Calls);
        Assert.Equal(1, store.FailureAudits);
    }

    [Fact]
    public async Task Missing_dedicated_credential_fails_before_call()
    {
        var store = new FakeStore();
        var executor = new FakeExecutor { IsConfiguredValue = false };
        var service = CreateService(store, executor);

        var result = await RunAsync(service, store.Cluster.Id, Guid.NewGuid());

        Assert.Equal(CitusRecoveryPointService.GenericCredentialError, result.SafeError);
        Assert.Equal(0, executor.Calls);
        Assert.Equal(1, store.FailureAudits);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0/0")]
    [InlineData("not-an-lsn")]
    public async Task Null_or_invalid_coordinator_lsn_fails_closed(string? value)
    {
        var store = new FakeStore();
        var executor = new FakeExecutor { Result = value };
        var service = CreateService(store, executor);

        var result = await RunAsync(service, store.Cluster.Id, Guid.NewGuid());

        Assert.Equal(OperationStatus.RecoveryRequired, result.Status);
        Assert.Null(result.CoordinatorLsn);
        Assert.Equal(CitusRecoveryPointService.GenericUncertainError, result.SafeError);
    }

    [Fact]
    public async Task Timeout_and_database_errors_are_redacted_and_audited()
    {
        var timeoutStore = new FakeStore();
        var timeoutService = CreateService(timeoutStore,
            new FakeExecutor { Error = new TimeoutException("password=hunter2 host=secret.internal") });
        var timeout = await RunAsync(timeoutService, timeoutStore.Cluster.Id, Guid.NewGuid());
        Assert.Equal(OperationStatus.RecoveryRequired, timeout.Status);
        Assert.Equal(CitusRecoveryPointService.GenericUncertainError, timeout.SafeError);
        Assert.DoesNotContain("hunter2", timeout.SafeError, StringComparison.Ordinal);

        var errorStore = new FakeStore();
        var errorService = CreateService(errorStore,
            new FakeExecutor { Error = new NpgsqlException("password=hunter2 host=secret.internal") });
        var error = await RunAsync(errorService, errorStore.Cluster.Id, Guid.NewGuid());
        Assert.Equal(OperationStatus.RecoveryRequired, error.Status);
        Assert.Equal(CitusRecoveryPointService.GenericUncertainError, error.SafeError);
        Assert.DoesNotContain("secret.internal", error.SafeError, StringComparison.Ordinal);
        Assert.Equal(1, timeoutStore.UncertainAudits);
        Assert.Equal(1, errorStore.UncertainAudits);
    }

    [Fact]
    public async Task Success_records_only_capture_evidence_and_success_audit()
    {
        var store = new FakeStore();
        var service = CreateService(store, new FakeExecutor { Result = "0/1ea2808" });

        var result = await RunAsync(service, store.Cluster.Id, Guid.NewGuid());

        Assert.Equal(OperationStatus.Succeeded, result.Status);
        Assert.Equal("0/1EA2808", result.CoordinatorLsn);
        Assert.NotNull(result.CapturedAt);
        Assert.Equal(1, store.SuccessAudits);
        Assert.Equal(0, store.FailureAudits);
    }

    [Fact]
    public async Task Concurrent_and_replayed_request_is_idempotent()
    {
        var store = new FakeStore();
        var executor = new FakeExecutor { Result = "0/ABC", Delay = TimeSpan.FromMilliseconds(20) };
        var service = CreateService(store, executor);
        var requestId = Guid.NewGuid();

        var results = await Task.WhenAll(
            RunAsync(service, store.Cluster.Id, requestId),
            RunAsync(service, store.Cluster.Id, requestId));
        var replay = await RunAsync(service, store.Cluster.Id, requestId);

        Assert.Equal(1, executor.Calls);
        Assert.Single(results.Select(x => x.OperationId).Append(replay.OperationId).Distinct());
        Assert.Single(results.Select(x => x.Name).Append(replay.Name).Distinct());
    }

    [Fact]
    public async Task Different_requests_cannot_overlap_same_cluster_lease()
    {
        var store = new FakeStore();
        var lease = new FakeLeaseService();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new FakeExecutor { BlockUntil = release.Task };
        var service = CreateService(store, executor, lease: lease);

        var firstTask = RunAsync(service, store.Cluster.Id, Guid.NewGuid());
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = await RunAsync(service, store.Cluster.Id, Guid.NewGuid());
        release.SetResult();
        var first = await firstTask;

        Assert.Equal(OperationStatus.Succeeded, first.Status);
        Assert.Equal(OperationStatus.Failed, second.Status);
        Assert.Equal(CitusRecoveryPointService.GenericLeaseUnavailableError, second.SafeError);
        Assert.Equal(1, executor.Calls);
        Assert.All(lease.Keys, key => Assert.Equal($"cluster:{store.Cluster.Id:N}", key));
    }

    [Fact]
    public async Task Lease_loss_after_dispatch_is_uncertain_and_never_retried()
    {
        var store = new FakeStore();
        var lease = new FakeLeaseService();
        var executor = new FakeExecutor { Delay = TimeSpan.FromSeconds(5) };
        var service = CreateService(store, executor, lease: lease);
        var requestId = Guid.NewGuid();

        var running = RunAsync(service, store.Cluster.Id, requestId);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lease.Lose();
        var result = await running;
        var replay = await RunAsync(service, store.Cluster.Id, requestId);

        Assert.Equal(OperationStatus.RecoveryRequired, result.Status);
        Assert.Equal(CitusRecoveryPointService.GenericUncertainError, result.SafeError);
        Assert.Equal(result, replay);
        Assert.Equal(1, executor.Calls);
        Assert.Equal(1, store.UncertainAudits);
    }

    [Fact]
    public async Task Crash_after_dispatch_before_complete_is_recovery_required()
    {
        var store = new FakeStore { ThrowOnComplete = true };
        var executor = new FakeExecutor { Result = "0/ABC" };
        var service = CreateService(store, executor);
        var requestId = Guid.NewGuid();

        var result = await RunAsync(service, store.Cluster.Id, requestId);
        var replay = await RunAsync(service, store.Cluster.Id, requestId);

        Assert.Equal(OperationStatus.RecoveryRequired, result.Status);
        Assert.Equal(result, replay);
        Assert.Equal(1, executor.Calls);
        Assert.Equal(1, store.UncertainAudits);
    }

    [Fact]
    public async Task Stale_running_replay_transitions_to_recovery_required_without_dispatch()
    {
        var store = new FakeStore();
        var requestId = Guid.NewGuid();
        store.SeedRunning(requestId, stale: true);
        var executor = new FakeExecutor();
        var lease = new FakeLeaseService();
        var service = CreateService(store, executor, lease: lease);

        var result = await RunAsync(service, store.Cluster.Id, requestId);

        Assert.Equal(OperationStatus.RecoveryRequired, result.Status);
        Assert.Equal(CitusRecoveryPointService.GenericUncertainError, result.SafeError);
        Assert.Equal(0, executor.Calls);
        Assert.Equal(0, lease.Acquisitions);
        Assert.Equal(1, store.UncertainAudits);
    }

    [Fact]
    public async Task Fresh_running_replay_remains_running_without_dispatch()
    {
        var store = new FakeStore();
        var requestId = Guid.NewGuid();
        store.SeedRunning(requestId, stale: false);
        var executor = new FakeExecutor();
        var lease = new FakeLeaseService();
        var service = CreateService(store, executor, lease: lease);

        var result = await RunAsync(service, store.Cluster.Id, requestId);

        Assert.Equal(OperationStatus.Running, result.Status);
        Assert.Equal(0, executor.Calls);
        Assert.Equal(0, lease.Acquisitions);
    }

    [Fact]
    public void Stale_classifier_is_restore_point_specific_and_bounded()
    {
        var cutoff = DateTimeOffset.UtcNow;
        Assert.True(CitusRecoveryPointStore.IsStaleRunning(new ClusterOperation
        {
            Kind = OperationKind.CreateClusterRestorePoint, Status = OperationStatus.Running,
            StartedAt = cutoff.AddSeconds(-1), PlanJson = "{}", PlanHash = "x"
        }, cutoff));
        Assert.False(CitusRecoveryPointStore.IsStaleRunning(new ClusterOperation
        {
            Kind = OperationKind.Backup, Status = OperationStatus.Running,
            StartedAt = cutoff.AddSeconds(-1), PlanJson = "{}", PlanHash = "x"
        }, cutoff));
    }

    private static CitusRecoveryPointService CreateService(
        FakeStore store, FakeExecutor executor, ICitusCapabilityService? capability = null,
        FakeLeaseService? lease = null) =>
        new(store, capability ?? Capable(), executor, lease ?? new FakeLeaseService());

    private static Task<CitusRecoveryPointCapture> RunAsync(
        CitusRecoveryPointService service, Guid clusterId, Guid requestId) =>
        service.CreateAsync(clusterId, requestId,
            CitusRecoveryPointService.ExpectedConfirmation(clusterId), Guid.NewGuid(), CancellationToken.None);

    private static ICitusCapabilityService Capable() => new FakeCapabilities(
    [
        new CitusExactFunctionCapability("citus_create_restore_point(text)", true,
            "public", "name text", "pg_lsn")
    ]);

    private static ClusterProfile Cluster() => new()
    {
        Id = Guid.NewGuid(), Name = "test", Host = "coordinator.internal", Database = "postgres"
    };

    private sealed class FakeCapabilities(IReadOnlyList<CitusExactFunctionCapability> functions)
        : ICitusCapabilityService
    {
        public Task<CitusCapabilitySnapshot> ScanAsync(ClusterProfile cluster, CancellationToken cancellationToken) =>
            Task.FromResult(new CitusCapabilitySnapshot("18.0", 180000, "14.0.0", functions,
                [], [], false, CitusClusterChangeBlockState.Inactive, [], DateTimeOffset.UtcNow));
    }

    private sealed class FakeExecutor : IHighImpactRestorePointExecutor
    {
        public bool IsConfiguredValue { get; init; } = true;
        public bool IsConfiguredFor(ClusterProfile cluster) => IsConfiguredValue;
        public string? Result { get; init; } = "0/ABC";
        public Exception? Error { get; init; }
        public TimeSpan Delay { get; init; }
        public Task? BlockUntil { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        public async Task<string?> ExecuteAsync(ClusterProfile cluster, string functionSchema,
            string restorePointName, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            if (BlockUntil is not null) await BlockUntil.WaitAsync(cancellationToken);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
            if (Error is not null) throw Error;
            return Result;
        }
    }

    private sealed class FakeStore : ICitusRecoveryPointStore
    {
        private readonly ConcurrentDictionary<Guid, CitusRecoveryPointCapture> captures = new();
        public ClusterProfile Cluster { get; } = CitusRecoveryPointServiceTests.Cluster();
        public int SuccessAudits;
        public int FailureAudits;
        public int UncertainAudits;
        public DateTimeOffset? CompletedCapturedAt;
        public bool ThrowOnComplete { get; init; }
        private readonly ConcurrentDictionary<Guid, bool> stale = new();

        public void SeedRunning(Guid requestId, bool stale)
        {
            captures[requestId] = new CitusRecoveryPointCapture(Guid.NewGuid(), requestId,
                OperationStatus.Running, $"seed_{requestId:N}", null, null, null, null);
            this.stale[requestId] = stale;
        }

        public Task<ClusterProfile> GetClusterAsync(Guid clusterId, CancellationToken cancellationToken) =>
            Task.FromResult(Cluster);

        public Task<RecoveryPointClaim> ClaimAsync(ClusterProfile cluster, Guid requestId, string name,
            Guid actorId, CancellationToken cancellationToken)
        {
            var candidate = new CitusRecoveryPointCapture(Guid.NewGuid(), requestId,
                OperationStatus.Running, name, null, null, null, null);
            var actual = captures.GetOrAdd(requestId, candidate);
            if (!ReferenceEquals(actual, candidate) && actual.Status == OperationStatus.Running &&
                stale.TryGetValue(requestId, out var isStale) && isStale)
            {
                actual = actual with { Status = OperationStatus.RecoveryRequired,
                    SafeError = CitusRecoveryPointService.GenericUncertainError };
                captures[requestId] = actual;
                Interlocked.Increment(ref UncertainAudits);
            }
            return Task.FromResult(new RecoveryPointClaim(actual, ReferenceEquals(actual, candidate)));
        }

        public Task<CitusRecoveryPointCapture> CompleteAsync(Guid operationId, Guid requestId, string name,
            string coordinatorLsn, DateTimeOffset capturedAt, long durationMilliseconds, Guid actorId, CancellationToken cancellationToken)
        {
            if (ThrowOnComplete) throw new InvalidOperationException("Simulated crash after UDF dispatch.");
            CompletedCapturedAt = capturedAt;
            Interlocked.Increment(ref SuccessAudits);
            var value = new CitusRecoveryPointCapture(operationId, requestId, OperationStatus.Succeeded,
                name, coordinatorLsn, capturedAt, durationMilliseconds, null);
            captures[requestId] = value;
            return Task.FromResult(value);
        }

        public Task<CitusRecoveryPointCapture> FailAsync(Guid operationId, Guid requestId, string name,
            string safeError, long durationMilliseconds, Guid actorId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FailureAudits);
            var value = new CitusRecoveryPointCapture(operationId, requestId, OperationStatus.Failed,
                name, null, null, durationMilliseconds, safeError);
            captures[requestId] = value;
            return Task.FromResult(value);
        }

        public Task<CitusRecoveryPointCapture> MarkUncertainAsync(Guid operationId, Guid requestId,
            string name, long durationMilliseconds, Guid actorId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref UncertainAudits);
            var value = new CitusRecoveryPointCapture(operationId, requestId,
                OperationStatus.RecoveryRequired, name, null, null, durationMilliseconds,
                CitusRecoveryPointService.GenericUncertainError);
            captures[requestId] = value;
            return Task.FromResult(value);
        }
    }

    private sealed class FakeLeaseService : IPhysicalBackupLeaseService
    {
        private int held;
        private FakeLeaseHandle? current;
        public int Acquisitions;
        public ConcurrentBag<string> Keys { get; } = [];

        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId,
            string ownerInstanceId, CancellationToken cancellationToken)
        {
            Keys.Add(resourceKey);
            if (Interlocked.CompareExchange(ref held, 1, 0) != 0)
                return Task.FromResult<IPhysicalBackupLeaseHandle?>(null);
            Interlocked.Increment(ref Acquisitions);
            current = new FakeLeaseHandle(() => Interlocked.Exchange(ref held, 0));
            return Task.FromResult<IPhysicalBackupLeaseHandle?>(current);
        }

        public void Lose() => current?.Lose();

        private sealed class FakeLeaseHandle(Action release) : IPhysicalBackupLeaseHandle
        {
            private readonly CancellationTokenSource lost = new();
            private int disposed;
            public CancellationToken LeaseLost => lost.Token;
            public void Lose() => lost.Cancel();
            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) release();
                lost.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
