using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Endpoints;
using CitusManager.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Routing;
using Xunit;
using DomainPhysicalBackupType = CitusManager.Domain.PhysicalBackupType;

namespace CitusManager.Tests;

public sealed class PhysicalBackupPresentationTests
{
    [Theory]
    [InlineData(CitusManager.Contracts.PhysicalBackupType.Full)]
    [InlineData(CitusManager.Contracts.PhysicalBackupType.Differential)]
    [InlineData(CitusManager.Contracts.PhysicalBackupType.Incremental)]
    public void Manual_trigger_accepts_only_explicit_known_physical_types(
        CitusManager.Contracts.PhysicalBackupType type) =>
        BackupService.ValidatePhysicalTriggerRequest(new() { PhysicalBackupType = type, ExpectedPolicyVersion = 3 });

    [Fact]
    public void Manual_trigger_rejects_missing_unknown_or_invalid_version()
    {
        Assert.Throws<ArgumentException>(() => BackupService.ValidatePhysicalTriggerRequest(new()));
        Assert.Throws<ArgumentException>(() => BackupService.ValidatePhysicalTriggerRequest(new()
            { PhysicalBackupType = (CitusManager.Contracts.PhysicalBackupType)99 }));
        Assert.Throws<ArgumentException>(() => BackupService.ValidatePhysicalTriggerRequest(new()
            { PhysicalBackupType = CitusManager.Contracts.PhysicalBackupType.Full, ExpectedPolicyVersion = -1 }));
    }

    [Fact]
    public void Physical_trigger_endpoint_requires_operator_and_named_rate_limit()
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
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == "/api/clusters/{clusterId:guid}/physical-base-backup-runs");

        Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), x => x.Policy == "Operator");
        Assert.Equal("backup-administration",
            endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
    }

    [Theory]
    [InlineData(DomainPhysicalBackupType.Full, "Full")]
    [InlineData(DomainPhysicalBackupType.Differential, "Differential")]
    [InlineData(DomainPhysicalBackupType.Incremental, "Incremental")]
    public void Run_contract_preserves_typed_physical_base_backup_kind(
        DomainPhysicalBackupType type, string expected)
    {
        var run = PhysicalRun(type, 1);

        var response = BackupService.MapRun(run);

        Assert.Equal("PhysicalPitr", response.Engine);
        Assert.Equal("PhysicalBaseBackupRefresh", response.OperationKind);
        Assert.Equal(expected, response.PhysicalBackupType);
        Assert.Equal("Incomplete", response.Restorability);
    }

    [Fact]
    public void Partial_node_failure_keeps_successful_set_evidence_visible()
    {
        var run = PhysicalRun(DomainPhysicalBackupType.Differential, 2);
        run.Nodes[0].Status = NodeOperationStatus.Succeeded;
        run.Nodes[0].ProviderBackupSetId = "20260822-010203D";
        run.Nodes[1].Status = NodeOperationStatus.Failed;
        run.Nodes[1].SafeError = "Provider backup failed safely.";

        var nodes = BackupService.MapPhysicalNodes(run);

        Assert.Equal(2, nodes.Count);
        Assert.Equal("20260822-010203D", nodes[0].BackupSetLabel);
        Assert.Equal("Failed", nodes[1].Status);
        Assert.Equal("Provider backup failed safely.", nodes[1].SafeError);
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(50, 50)]
    [InlineData(70, 50)]
    public void Physical_progress_response_is_bounded_to_fifty_groups(int count, int expected)
    {
        var run = PhysicalRun(DomainPhysicalBackupType.Full, count);

        var nodes = BackupService.MapPhysicalNodes(run);

        Assert.Equal(expected, nodes.Count);
        Assert.Equal(Enumerable.Range(0, expected), nodes.Select(x => x.CitusGroupId));
    }

    [Fact]
    public void Missing_and_drifted_inventory_expose_safe_operator_reasons()
    {
        var set = Set();
        var missing = new NodeBackupSetReconciliationObservation { ExistsAtProvider = false };
        var drift = new NodeBackupSetReconciliationObservation
        {
            ExistsAtProvider = true,
            SystemIdentifierDrifted = true
        };

        Assert.Contains("no longer reports", BackupService.PhysicalUnavailableReason(set, missing),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("identity drift", BackupService.PhysicalUnavailableReason(set, drift),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void External_inventory_contract_is_explicitly_inventory_only_and_secret_free()
    {
        var response = new PhysicalBackupInventoryResponse(Guid.NewGuid(),
            "PhysicalBaseBackupInventory", "NotClusterRestorableUntilRecoveryPointAndWalCoverage",
            1, 50, 1, false,
            [new(Guid.NewGuid(), 1, "PgBackRest", "Repository A", "safe-stanza",
                "20260822-010203F", "Full", "ExternalInventory", "Available", null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow)], []);
        var json = JsonSerializer.Serialize(response);

        Assert.Contains("ExternalInventory", json);
        Assert.Contains("NotClusterRestorable", json);
        Assert.DoesNotContain("RecoverySetValidated", json);
        foreach (var forbidden in new[] { "ConnectionString", "Password", "HostPath", "ProviderMetadataJson", "DiagnosticJson", "RawLog" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Physical_contracts_do_not_publish_secret_or_raw_provider_fields()
    {
        var names = typeof(PhysicalBackupSetResponse).GetProperties()
            .Concat(typeof(PhysicalStanzaHealthResponse).GetProperties())
            .Concat(typeof(PhysicalBackupRunNodeResponse).GetProperties())
            .Select(x => x.Name).ToArray();

        Assert.DoesNotContain(names, x => x.Contains("Password", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Connection", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Metadata", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Diagnostic", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Host", StringComparison.OrdinalIgnoreCase));
    }

    private static BackupRun PhysicalRun(DomainPhysicalBackupType type, int nodeCount)
    {
        var snapshot = new BackupPolicySnapshot(CitusManager.Domain.BackupScheduleUnit.Day, 1, 3,
            30, 3, 30, true, 1024, [], [], Engine: CitusManager.Domain.BackupEngine.PhysicalPitr,
            ScheduledPhysicalBackupType: type);
        return new BackupRun
        {
            ClusterId = Guid.NewGuid(), Engine = CitusManager.Domain.BackupEngine.PhysicalPitr,
            OperationKind = BackupOperationKind.PhysicalBaseBackupRefresh,
            Restorability = BackupRestorability.Incomplete,
            PolicySnapshotJson = JsonSerializer.Serialize(snapshot),
            Nodes = Enumerable.Range(0, nodeCount).Select(i => new BackupRunNode
            {
                CitusGroupId = i, LogicalRole = i == 0 ? "coordinator" : "worker",
                SourceRole = "primary", Status = NodeOperationStatus.Running,
                CurrentPhase = "BackupAttempt1"
            }).ToList()
        };
    }

    private static NodeBackupSet Set() => new()
    {
        ClusterId = Guid.NewGuid(), Provider = "PgBackRest", ProviderRepositoryId = "repo",
        ProviderStanza = "stanza", ProviderBackupSetId = "set", IsCurrentlyAvailable = false
    };

}
