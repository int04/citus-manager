using System.Net;
using System.Text;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class ApplicationMaintenanceTests
{
    [Fact]
    public void Online_mode_and_legacy_run_never_claim_application_consistency()
    {
        var run = new BackupRun { PolicySnapshotJson = "{}", ConsistencyClass = BackupConsistencyClass.BestEffortLogical };
        Assert.False(run.ApplicationConsistent);

        run.ConsistencyClass = BackupConsistencyClass.QuiescedLogical;
        Assert.True(run.ApplicationConsistent);
    }

    [Fact]
    public void Legacy_policy_snapshot_defaults_to_online_best_effort_without_provider_claim()
    {
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<BackupPolicySnapshot>("""
            {"scheduleUnit":1,"scheduleInterval":1,"retryCount":0,"retentionMaxAgeDays":1,
             "retentionMinBackups":1,"retentionMaxBackups":1,"encryptionEnabled":true,
             "objectSizeBytes":1,"storages":[],"notifications":[]}
            """, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        Assert.NotNull(snapshot);
        Assert.Equal(LogicalConsistencyMode.OnlineBestEffort, snapshot.LogicalConsistencyMode);
        Assert.Null(snapshot.MaintenanceProviderId);
    }

    [Fact]
    public void Scheduled_strict_policy_without_provider_is_rejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() => BackupService.EnsureMaintenanceAvailable(
            LogicalConsistencyMode.QuiescedWrites, providerConfigured: false, scheduled: true));
        Assert.Contains("Scheduled", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://maintenance.example.test/hook")]
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://maintenance.example.test:8443/hook")]
    public void Unsafe_or_non_allowlisted_endpoint_is_not_configured(string endpoint)
    {
        var provider = CreateProvider(new() { Enabled = true, Endpoint = endpoint, AllowedHosts = ["maintenance.example.test"] },
            new StubHandler(_ => throw new InvalidOperationException()));
        Assert.False(provider.IsConfigured);
    }

    [Fact]
    public async Task Enter_requires_accepted_lease_and_evidence()
    {
        var provider = CreateProvider(Options(), new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
            """{"accepted":true,"leaseId":"lease-1","evidenceId":"evidence-1"}"""))));

        var lease = await provider.EnterAsync(new(Guid.NewGuid(), Guid.NewGuid(), "maintenance-v1"), CancellationToken.None);

        Assert.Equal("lease-1", lease.LeaseId);
        Assert.Equal("evidence-1", lease.EvidenceId);
    }

    [Fact]
    public async Task Enter_failure_cannot_create_quiesce_evidence()
    {
        var provider = CreateProvider(Options(), new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
            """{"accepted":false}"""))));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.EnterAsync(
            new(Guid.NewGuid(), Guid.NewGuid(), "maintenance-v1"), CancellationToken.None));
    }

    [Fact]
    public async Task Exit_is_typed_and_uses_the_persisted_lease()
    {
        string? body = null;
        var provider = CreateProvider(Options(), new StubHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"accepted":true}""");
        }));
        var runId = Guid.NewGuid();
        var clusterId = Guid.NewGuid();

        await provider.ExitAsync(new(runId, clusterId, "maintenance-v1"),
            new("maintenance-v1", "lease-7", "evidence-7", DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Contains("\"action\":\"exit\"", body, StringComparison.Ordinal);
        Assert.Contains("\"leaseId\":\"lease-7\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Crash_recovery_exit_can_reconcile_by_run_id_without_a_lease()
    {
        string? body = null;
        var provider = CreateProvider(Options(), new StubHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"accepted":true}""");
        }));
        var runId = Guid.NewGuid();

        await provider.ExitAsync(new(runId, Guid.NewGuid(), "maintenance-v1"),
            new("maintenance-v1", string.Empty, string.Empty, DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Contains(runId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"leaseId\":null", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Maintenance_state_round_trips_for_startup_release()
    {
        var state = new ApplicationMaintenanceRunState("p", "l", "e", DateTimeOffset.UtcNow, null, 2, "retry");
        var json = System.Text.Json.JsonSerializer.Serialize(state, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(state, LogicalBackupEngine.ReadMaintenanceState(json));
    }

    private static ApplicationMaintenanceOptions Options() => new()
    {
        Enabled = true, ProviderId = "maintenance-v1", Endpoint = "https://maintenance.example.test/hook",
        AllowedHosts = ["maintenance.example.test"], BearerToken = "test-secret", EnterTimeoutSeconds = 2, ExitTimeoutSeconds = 2
    };

    private static ConfiguredWebhookMaintenanceProvider CreateProvider(ApplicationMaintenanceOptions options, HttpMessageHandler handler) =>
        new(new StubFactory(handler), Microsoft.Extensions.Options.Options.Create(options));

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
