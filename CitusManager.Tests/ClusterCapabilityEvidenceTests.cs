using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class ClusterCapabilityEvidenceTests
{
    [Fact]
    public void Monitoring_evidence_refresh_persists_physical_preflight_capabilities()
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var capability = new CapabilityResponse(
            "PostgreSQL 18", "14.1", "postgres", "postgres", null, 5432, [], [], checkedAt)
        {
            PostgreSqlVersionNumber = 180004,
            ExactFunctions = [new("citus_create_restore_point(text)", true, "pg_catalog", "text", "pg_lsn")],
            NodeReachability = [new(1, 0, true, "reachable")],
            SafetyBlockers = [],
            SupportsCoordinatedSnapshot = true
        };
        var inventory = new ClusterInventoryResponse(capability, [], [], checkedAt);
        var cluster = new ClusterProfile
        {
            Name = "test", Host = "localhost", CapabilityJson = "{\"legacy\":true}", Version = 2
        };

        ClusterService.ApplyCapabilityEvidence(cluster, inventory);

        using var evidence = JsonDocument.Parse(cluster.CapabilityJson!);
        var persisted = evidence.RootElement.GetProperty("Capability");
        Assert.Equal("citus_create_restore_point(text)",
            persisted.GetProperty("ExactFunctions")[0].GetProperty("Signature").GetString());
        Assert.True(persisted.GetProperty("NodeReachability")[0].GetProperty("Reachable").GetBoolean());
        Assert.Equal(0, persisted.GetProperty("SafetyBlockers").GetArrayLength());
        Assert.Equal(3, cluster.Version);
        Assert.Equal(checkedAt, cluster.LastCheckedAt);
        Assert.Null(cluster.LastError);

        var nextInventory = inventory with
        {
            Capability = capability with { CheckedAt = checkedAt.AddMinutes(1) },
            CollectedAt = checkedAt.AddMinutes(1)
        };
        ClusterService.ApplyCapabilityEvidence(cluster, nextInventory);

        Assert.Equal(3, cluster.Version);
        Assert.Equal(checkedAt.AddMinutes(1), cluster.LastCheckedAt);
    }
}
