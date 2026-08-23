using CitusManager.Services;
using CitusManager.Services.Snapshots;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryFeatureEnforcementTests
{
    [Fact]
    public void Every_new_work_service_requires_a_non_optional_gate_dependency()
    {
        Type[] types = [typeof(PhysicalPitrBackupEngine), typeof(PhysicalRestorePlanService),
            typeof(PhysicalRestoreOrchestrator), typeof(CoordinatedSnapshotOrchestrator),
            typeof(SnapshotRestorePlanService), typeof(SnapshotRestoreOrchestrator), typeof(RestoreDrillService)];
        var nullability = new NullabilityInfoContext();
        foreach (var type in types)
        {
            var parameter = Assert.Single(type.GetConstructors()).GetParameters()
                .SingleOrDefault(x => x.ParameterType == typeof(IRecoveryFeatureGate));
            Assert.NotNull(parameter);
            Assert.False(parameter!.HasDefaultValue);
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState);
        }
    }

    [Fact]
    public async Task Agent_protocol_missing_gate_fails_at_composition_boundary()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var protocol = new BackupAgentProtocolService(services.GetRequiredService<IServiceScopeFactory>(),
            new UnusedIssuer(), new BackupAgentJobSignal(), new BackupAgentJobCompletionSignal(), TimeProvider.System,
            Options.Create(new BackupAgentProtocolOptions()), Options.Create(new PhysicalRestoreOrchestratorOptions()));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            protocol.CreateEnrollmentTokenAsync(Guid.NewGuid(), 10, default));
        Assert.Contains(nameof(IRecoveryFeatureGate), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_defaults_block_enrollment_registration_and_direct_queue_with_stable_code()
    {
        var services = new ServiceCollection();
        services.AddDbContext<Data.ControlDbContext>(x => x.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(Options.Create(new BackupEngineFeatureOptions()));
        services.AddSingleton(Options.Create(new AgentFeatureOptions()));
        services.AddScoped<IRecoveryFeatureGate, RecoveryFeatureGate>();
        using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<Data.ControlDbContext>().Database.EnsureCreatedAsync();
        var protocol = new BackupAgentProtocolService(provider.GetRequiredService<IServiceScopeFactory>(),
            new UnusedIssuer(), new BackupAgentJobSignal(), new BackupAgentJobCompletionSignal(), TimeProvider.System,
            Options.Create(new BackupAgentProtocolOptions()), Options.Create(new PhysicalRestoreOrchestratorOptions()));

        var enrollment = await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() =>
            protocol.CreateEnrollmentTokenAsync(Guid.NewGuid(), 10, default));
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", enrollment.Code);
        var registration = await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() => protocol.RegisterInstanceAsync(
            Guid.NewGuid(), null, new Contracts.RegisterBackupAgentInstanceRequest("instance", 5432, new string('a', 64),
                "7450000000000000001", 18, 1, [], "nonce", DateTimeOffset.UtcNow), default));
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", registration.Code);
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(new Contracts.DiscoverPostgresIdentityPayloadV1(
            "instance", new string('a', 64)));
        var queue = await Assert.ThrowsAsync<RecoveryFeatureRejectedException>(() => protocol.QueueAsync(
            new Contracts.QueueBackupAgentJobRequest(Guid.NewGuid(), null, Domain.BackupAgentOperation.DiscoverPostgresIdentity,
                1, payload, "direct:blocked"), default));
        Assert.Equal("FEATURE_DISABLED_BY_DEPLOYMENT", queue.Code);
    }

    private sealed class UnusedIssuer : IBackupAgentCertificateIssuer
    {
        public IssuedBackupAgentCertificate Issue(string certificateSigningRequestPem, Guid agentId,
            string hostId, DateTimeOffset now) => throw new NotSupportedException();
    }
}
