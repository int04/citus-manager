using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using BackupAgentCapability = CitusManager.Contracts.BackupAgentCapability;

namespace CitusManager.Tests;

public sealed class AgentProviderV1RestoreDrillCleanupTests
{
    [Fact]
    public async Task Configured_exact_physical_target_preflight_succeeds()
    {
        await using var fixture = Fixture();
        await fixture.Adapter.ValidateConfigurationAsync("isolated-v1", BackupEngine.PhysicalPitr, fixture.PlanJson, default);
    }

    [Theory]
    [InlineData(false, "isolated-v1", false)]
    [InlineData(true, "foreign-profile", false)]
    [InlineData(true, "isolated-v1", true)]
    public async Task Disabled_unallowlisted_or_agent_identity_mismatch_fails_preflight(bool enabled, string profile, bool mismatch)
    {
        await using var fixture = Fixture(enabled, mismatch);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Adapter.ValidateConfigurationAsync(
            profile, BackupEngine.PhysicalPitr, fixture.PlanJson, default));
    }

    private static FixtureState Fixture(bool enabled = true, bool mismatch = false)
    {
        var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var agentId = Guid.NewGuid();
        var capabilities = JsonSerializer.Serialize(new[] { BackupAgentCapability.RestoreDrillCleanup });
        var agent = new BackupAgentRegistration
        {
            Id = agentId,
            HostId = "host",
            HostIdentityHash = new string('1', 64),
            AgentVersion = "1",
            OperatingSystem = "test",
            CapabilitiesJson = capabilities
        };
        db.BackupAgentRegistrations.Add(agent);
        db.BackupAgentInstances.Add(new BackupAgentInstance
        {
            AgentId = agentId,
            InstanceId = "pg-target",
            Port = 5432,
            DataDirectoryHash = mismatch ? new string('f', 64) : new string('b', 64),
            SystemIdentifier = "123",
            TimelineId = 1,
            PostgresMajor = 18,
            CapabilitiesJson = capabilities,
            LastDiscoveredAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
        var plan = JsonSerializer.Serialize(new PhysicalRestoreDrillPlanV1([new PhysicalRestoreTargetMappingV1(0,
            agentId, "pg-target", new string('b', 64), "postgres-target", [])]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var adapter = new AgentProviderV1RestoreDrillEnvironmentCleanupAdapter(db, null!, null!, null!, null!, null!,
            Options.Create(new AgentProviderV1RestoreDrillCleanupOptions
            {
                Enabled = enabled,
                AllowedConfigurationProfileIds = ["isolated-v1"]
            }), TimeProvider.System);
        return new(db, adapter, plan);
    }

    private sealed record FixtureState(ControlDbContext Db, AgentProviderV1RestoreDrillEnvironmentCleanupAdapter Adapter,
        string PlanJson) : IAsyncDisposable
    { public ValueTask DisposeAsync() => Db.DisposeAsync(); }
}
