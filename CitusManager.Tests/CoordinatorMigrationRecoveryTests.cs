using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CitusManager.Tests;

public sealed class CoordinatorMigrationRecoveryTests
{
    [Fact]
    public void PreFenceMigrationFailureIsTerminalFailure()
    {
        var operation = Migration();
        operation.Steps.Add(Step("claim"));

        Assert.False(OperationExecutor.RequiresRecoveryAfterFailure(operation));
    }

    [Fact]
    public void PostFenceMigrationFailureRequiresRecovery()
    {
        var operation = Migration();
        operation.Steps.Add(Step("source-write-fence"));

        Assert.True(OperationExecutor.RequiresRecoveryAfterFailure(operation));
    }

    [Fact]
    public void RecoveryResolutionRequiresExactAttestation()
    {
        var id = Guid.NewGuid();
        var valid = new ResolveCoordinatorMigrationRecoveryRequest
        {
            ManualRecoveryCompleted = true,
            TypedConfirmation = id.ToString(),
            ResolutionNote = "Verified one writable coordinator and fenced the former primary."
        };

        OperationService.ValidateCoordinatorRecoveryResolutionRequest(id, valid);
        Assert.Throws<ArgumentException>(() => OperationService.ValidateCoordinatorRecoveryResolutionRequest(
            id, valid with { ManualRecoveryCompleted = false }));
        Assert.Throws<ArgumentException>(() => OperationService.ValidateCoordinatorRecoveryResolutionRequest(
            id, valid with { TypedConfirmation = Guid.NewGuid().ToString() }));
        Assert.Throws<ArgumentException>(() => OperationService.ValidateCoordinatorRecoveryResolutionRequest(
            id, valid with { ResolutionNote = " " }));
    }

    [Fact]
    public async Task HealthyValidationResolvesAllClusterMigrationRecoveries()
    {
        var options = new DbContextOptionsBuilder<Data.ControlDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        await using var db = new Data.ControlDbContext(options);
        var cluster = new ClusterProfile
        {
            Name = "test", Host = "coordinator", Port = 5432, Database = "app",
            Username = "operator", ProtectedPassword = "protected"
        };
        var first = Migration(cluster.Id);
        var second = Migration(cluster.Id);
        first.Status = second.Status = OperationStatus.RecoveryRequired;
        first.Steps.Add(Step("source-write-fence"));
        second.Steps.Add(Step("source-write-fence"));
        db.AddRange(cluster, first, second);
        await db.SaveChangesAsync();

        var service = new OperationService(db, new HealthyInspector(), null!, null!,
            new HealthyCoordinatorMigration(), null!, new ImmediateLease());
        var response = await service.ResolveCoordinatorMigrationRecoveryAsync(first.Id,
            new ResolveCoordinatorMigrationRecoveryRequest
            {
                ManualRecoveryCompleted = true,
                TypedConfirmation = first.Id.ToString(),
                ResolutionNote = "Verified one writable coordinator and fenced the former primary."
            }, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(OperationStatus.RecoveryResolved, response.Status);
        Assert.All(await db.Operations.OrderBy(x => x.RequestedAt).ToListAsync(),
            item => Assert.Equal(OperationStatus.RecoveryResolved, item.Status));
        Assert.Equal(2, await db.OperationSteps.CountAsync(x => x.Name == "manual-recovery-resolution"));
        Assert.Equal(2, await db.AuditEvents.CountAsync(x =>
            x.Action == "coordinator-migration.recovery-resolved"));
    }

    private static ClusterOperation Migration(Guid? clusterId = null) => new()
    {
        ClusterId = clusterId ?? Guid.NewGuid(),
        Kind = OperationKind.MigrateControlCoordinator,
        Risk = OperationRisk.Destructive,
        PlanJson = "{}",
        PlanHash = "test",
        RequestedBy = Guid.NewGuid()
    };

    private static OperationStep Step(string name) => new()
    {
        Name = name,
        Status = "Succeeded"
    };

    private sealed class HealthyInspector : ICitusInspector
    {
        public Task<ClusterInventoryResponse> CollectAsync(ClusterProfile cluster, CancellationToken cancellationToken) =>
            Task.FromResult(new ClusterInventoryResponse(null!,
                [new CitusNodeResponse(1, 0, cluster.Host, cluster.Port, "primary", true, true, true, false, 0, 0)],
                [], DateTimeOffset.UtcNow));
        public Task<WorkerConnectionTestResponse> TestWorkerConnectionAsync(ClusterProfile cluster, string host, int port, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<long> CountPlacementsAsync(ClusterProfile cluster, string host, int port, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetRebalancePlanAsync(ClusterProfile cluster, bool drainOnly, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<DatabaseActivityResponse>> GetActivityAsync(ClusterProfile cluster, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class HealthyCoordinatorMigration : ICoordinatorMigrationService
    {
        public Task<CoordinatorRecoveryValidation> ValidateRecoveredCoordinatorAsync(ClusterProfile cluster, CancellationToken cancellationToken) =>
            Task.FromResult(new CoordinatorRecoveryValidation(cluster.Host, cluster.Port, 1, "fingerprint", DateTimeOffset.UtcNow));
        public Task<bool> EnsureSourceCoordinatorRegisteredAsync(ClusterProfile source, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ValidateFreshStandaloneTargetAsync(ClusterProfile source, string targetHost, int targetPort, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CoordinatorMigrationPlan> PlanAsync(ClusterProfile source, string targetHost, int targetPort, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CoordinatorMigrationValidation> ValidateExternalPromotionAsync(ClusterProfile source, CoordinatorMigrationPlan plan, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task PrepareTargetCoordinatorAsync(ClusterProfile targetProfile, CoordinatorMigrationPlan plan, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ImmediateLease : IControlPlaneLeaseProvider
    {
        public Task<IAsyncDisposable?> TryAcquireClusterAsync(Guid clusterId, CancellationToken cancellationToken) =>
            Task.FromResult<IAsyncDisposable?>(new Lease());
        private sealed class Lease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
