using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using CitusManager.Endpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace CitusManager.Tests;

public sealed class BackupAgentProtocolTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 22, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Expired_or_revoked_certificate_is_rejected()
    {
        var agent = Agent();
        using var expiredPresented = BoundCertificate(agent.Id, agent.HostId, Now.AddDays(-1), Now.AddMinutes(-1));
        var expired = Certificate(agent, expiredPresented, Now.AddMinutes(-1));
        Assert.False(BackupAgentProtocolRules.IsCertificateAuthorized(expired, agent.Id, expired.Thumbprint, expiredPresented, Now));

        using var validPresented = BoundCertificate(agent.Id, agent.HostId, Now.AddDays(-1), Now.AddDays(1));
        var revoked = Certificate(agent, validPresented, Now.AddDays(1));
        revoked.RevokedAt = Now;
        Assert.False(BackupAgentProtocolRules.IsCertificateAuthorized(revoked, agent.Id, revoked.Thumbprint, validPresented, Now));

        agent.IsRevoked = true;
        revoked.RevokedAt = null;
        Assert.False(BackupAgentProtocolRules.IsCertificateAuthorized(revoked, agent.Id, revoked.Thumbprint, validPresented, Now));
    }

    [Fact]
    public void Wrong_agent_or_instance_binding_is_rejected()
    {
        var agent = Agent();
        using var presented = BoundCertificate(agent.Id, agent.HostId, Now.AddDays(-1), Now.AddDays(1));
        var certificate = Certificate(agent, presented, Now.AddDays(1));
        Assert.False(BackupAgentProtocolRules.IsCertificateAuthorized(certificate, Guid.NewGuid(), certificate.Thumbprint, presented, Now));

        var job = Job(agent.Id, instanceId: 17, NodeOperationStatus.Pending, null);
        Assert.False(BackupAgentProtocolRules.IsAcquirable(job, agent.Id, 18, Now));
        Assert.False(BackupAgentProtocolRules.IsAcquirable(job, Guid.NewGuid(), 17, Now));
    }

    [Fact]
    public void Wrong_encoded_agent_or_host_binding_is_rejected()
    {
        var agent = Agent();
        using var wrongAgent = BoundCertificate(Guid.NewGuid(), agent.HostId, Now.AddDays(-1), Now.AddDays(1));
        var wrongAgentRow = Certificate(agent, wrongAgent, Now.AddDays(1));
        Assert.False(BackupAgentProtocolRules.IsCertificateAuthorized(wrongAgentRow, agent.Id, wrongAgentRow.Thumbprint, wrongAgent, Now));

        using var wrongHost = BoundCertificate(agent.Id, "different-host", Now.AddDays(-1), Now.AddDays(1));
        var wrongHostRow = Certificate(agent, wrongHost, Now.AddDays(1));
        Assert.False(BackupAgentProtocolRules.IsCertificateAuthorized(wrongHostRow, agent.Id, wrongHostRow.Thumbprint, wrongHost, Now));
    }

    [Fact]
    public void Issuer_discards_malicious_csr_subject_and_rejects_csr_extensions()
    {
        const string password = "test-only-password";
        var path = Path.Combine(Path.GetTempPath(), $"citus-agent-ca-{Guid.NewGuid():N}.pfx");
        try
        {
            using var authority = Authority(Now.AddDays(-1), Now.AddDays(30), isCa: true, canSign: true);
            File.WriteAllBytes(path, authority.Export(X509ContentType.Pfx, password));
            var issuer = new ConfiguredBackupAgentCertificateIssuer(Options.Create(new BackupAgentProtocolOptions
            {
                CertificateAuthorityPfxPath = path, CertificateAuthorityPfxPassword = password, CertificateLifetimeDays = 5
            }));
            var agentId = Guid.NewGuid();
            using var key = RSA.Create(2048);
            var clean = new CertificateRequest("CN=evil.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var issued = issuer.Issue(clean.CreateSigningRequestPem(), agentId, "expected-host", Now);
            using var certificate = X509Certificate2.CreateFromPem(issued.CertificatePem);
            Assert.Equal($"CN=backup-agent-{agentId:N}", certificate.Subject);
            Assert.True(ConfiguredBackupAgentCertificateIssuer.TryReadBinding(certificate, ConfiguredBackupAgentCertificateIssuer.AgentIdExtensionOid, out var boundAgent));
            Assert.Equal(agentId.ToString("D"), boundAgent);
            Assert.True(ConfiguredBackupAgentCertificateIssuer.TryReadBinding(certificate, ConfiguredBackupAgentCertificateIssuer.HostIdExtensionOid, out var boundHost));
            Assert.Equal("expected-host", boundHost);

            var malicious = new CertificateRequest("CN=evil-ca", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            malicious.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var error = Assert.Throws<BackupAgentProtocolException>(() =>
                issuer.Issue(malicious.CreateSigningRequestPem(), agentId, "expected-host", Now));
            Assert.Equal(400, error.StatusCode);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Invalid_expired_and_non_ca_issuers_fail_with_generic_error()
    {
        using var expired = Authority(Now.AddDays(-2), Now.AddDays(-1), isCa: true, canSign: true);
        using var nonCa = Authority(Now.AddDays(-1), Now.AddDays(1), isCa: false, canSign: false);
        using var noSigningUsage = Authority(Now.AddDays(-1), Now.AddDays(1), isCa: true, canSign: false);
        foreach (var authority in new[] { expired, nonCa, noSigningUsage })
        {
            var error = Assert.Throws<BackupAgentProtocolException>(() =>
                ConfiguredBackupAgentCertificateIssuer.ValidateAuthority(authority, Now));
            Assert.Equal(503, error.StatusCode);
            Assert.Equal("Agent certificate authority is unavailable.", error.Message);
        }
    }

    [Fact]
    public void Replayed_nonce_has_stable_hash_and_database_unique_binding()
    {
        Assert.Equal(BackupAgentProtocolService.Hash("one-use"), BackupAgentProtocolService.Hash("one-use"));
        using var db = ModelContext();
        var entity = db.Model.FindEntityType(typeof(BackupAgentRequestNonce))!;
        Assert.Contains(entity.GetIndexes(), index => index.IsUnique &&
            index.Properties.Select(x => x.Name).SequenceEqual([nameof(BackupAgentRequestNonce.AgentId), nameof(BackupAgentRequestNonce.NonceHash)]));
    }

    [Fact]
    public void Request_timestamp_bounds_the_replay_window()
    {
        Assert.True(BackupAgentProtocolRules.IsRequestTimeAcceptable(Now.AddMinutes(-5), Now));
        Assert.True(BackupAgentProtocolRules.IsRequestTimeAcceptable(Now.AddMinutes(5), Now));
        Assert.False(BackupAgentProtocolRules.IsRequestTimeAcceptable(Now.AddMinutes(-5).AddTicks(-1), Now));
        Assert.False(BackupAgentProtocolRules.IsRequestTimeAcceptable(Now.AddMinutes(5).AddTicks(1), Now));
    }

    [Fact]
    public void Lease_expiry_allows_reacquire_but_live_lease_does_not()
    {
        var agentId = Guid.NewGuid();
        var live = Job(agentId, 7, NodeOperationStatus.Running, Now.AddSeconds(1));
        Assert.False(BackupAgentProtocolRules.IsAcquirable(live, agentId, 7, Now));
        Assert.True(BackupAgentProtocolRules.IsAcquirable(live, agentId, 7, Now.AddSeconds(2)));
    }

    [Fact]
    public void Manager_restart_does_not_orphan_durable_leased_job()
    {
        var agentId = Guid.NewGuid();
        var persisted = Job(agentId, 7, NodeOperationStatus.Leased, Now.AddSeconds(30));
        _ = new BackupAgentJobSignal(); // a restarted process has no in-memory wake state
        Assert.False(BackupAgentProtocolRules.IsAcquirable(persisted, agentId, 7, Now.AddSeconds(29)));
        Assert.True(BackupAgentProtocolRules.IsAcquirable(persisted, agentId, 7, Now.AddSeconds(31)));
    }

    [Fact]
    public async Task Fifty_agents_wait_on_signals_without_hot_poll_timers()
    {
        var signal = new BackupAgentJobSignal();
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray();
        var tickets = ids.Select(signal.Ticket).ToArray();
        Assert.All(tickets, task => Assert.False(task.IsCompleted));

        foreach (var id in ids) signal.Pulse(id);
        await Task.WhenAll(tickets).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.All(tickets, task => Assert.True(task.IsCompletedSuccessfully));
    }

    [Fact]
    public void Unknown_schema_version_is_rejected()
    {
        using var json = JsonDocument.Parse($$"""{"instanceId":"pg","expectedDataDirectoryHash":"{{new string('A', 64)}}"}""");
        var error = Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.DiscoverPostgresIdentity, 2, json.RootElement));
        Assert.Equal(400, error.StatusCode);
    }

    [Theory]
    [InlineData("command")]
    [InlineData("shell")]
    [InlineData("arguments")]
    [InlineData("executable")]
    public void Arbitrary_process_fields_are_rejected(string field)
    {
        using var json = JsonDocument.Parse($$"""{"instanceId":"pg","expectedDataDirectoryHash":"{{new string('A', 64)}}","{{field}}":"unsafe"}""");
        Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.DiscoverPostgresIdentity, 1, json.RootElement));
    }

    [Fact]
    public void Operations_without_installed_typed_schema_are_rejected()
    {
        using var json = JsonDocument.Parse("{}");
        Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.PgBackRestBackup, 1, json.RootElement));
    }

    [Fact]
    public void Empty_or_oversized_job_identity_and_idempotency_are_rejected_in_service_rules()
    {
        using var emptyIdentity = JsonDocument.Parse($$"""{"instanceId":"","expectedDataDirectoryHash":"{{new string('A', 64)}}"}""");
        Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.DiscoverPostgresIdentity, 1, emptyIdentity.RootElement));

        using var payload = JsonDocument.Parse($$"""{"instanceId":"pg","expectedDataDirectoryHash":"{{new string('A', 64)}}"}""");
        var emptyKey = new QueueBackupAgentJobRequest(Guid.NewGuid(), null,
            BackupAgentOperation.DiscoverPostgresIdentity, 1, payload.RootElement.Clone(), "");
        var oversizedKey = emptyKey with { IdempotencyKey = new string('x', 256) };
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateQueueRequest(emptyKey));
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateQueueRequest(oversizedKey));
    }

    [Fact]
    public void Agent_wire_contract_has_no_arbitrary_command_surface()
    {
        var names = typeof(BackupAgentJobEnvelopeV1).GetProperties().Select(x => x.Name).ToArray();
        Assert.DoesNotContain(names, x => x.Contains("Command", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Shell", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(nameof(BackupAgentJobEnvelopeV1.SchemaVersion), names);
        Assert.Contains(nameof(BackupAgentJobEnvelopeV1.Nonce), names);
    }

    [Fact]
    public void Certificate_private_key_is_absent_from_enrollment_response_and_storage()
    {
        Assert.DoesNotContain(typeof(EnrollBackupAgentResponse).GetProperties(), x => x.Name.Contains("Private", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(BackupAgentCertificate).GetProperties(), x => x.Name.Contains("Private", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(typeof(EnrollBackupAgentResponse).GetProperties(), x => x.Name == nameof(EnrollBackupAgentResponse.CertificatePem));
    }

    [Fact]
    public void Durable_protocol_tables_and_lease_concurrency_are_configured()
    {
        using var db = ModelContext();
        Assert.NotNull(db.Model.FindEntityType(typeof(BackupAgentEnrollmentToken)));
        Assert.NotNull(db.Model.FindEntityType(typeof(BackupAgentRequestNonce)));
        Assert.True(db.Model.FindEntityType(typeof(BackupAgentJob))!.FindProperty(nameof(BackupAgentJob.Version))!.IsConcurrencyToken);
    }

    [Fact]
    public void Agent_routes_are_rate_limited_and_admin_routes_require_admin_role()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<IBackupAgentProtocolService>(_ => null!);
        var app = builder.Build();
        app.MapBackupAgentEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints).ToArray();

        var acquire = endpoints.Single(x => x.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "AcquireBackupAgentJob");
        Assert.NotNull(acquire.Metadata.GetMetadata<IAllowAnonymous>());
        Assert.Contains(acquire.Metadata, value => value.GetType().Name.Contains("RateLimiting", StringComparison.Ordinal));

        var queue = endpoints.Single(x => x.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "QueueBackupAgentJob");
        Assert.Contains(queue.Metadata.GetOrderedMetadata<IAuthorizeData>(), data => data.Policy == "Admin");
        Assert.DoesNotContain(queue.Metadata, value => value is IAllowAnonymous);
        Assert.Contains(queue.Metadata, value => value.GetType().Name.Contains("RateLimiting", StringComparison.Ordinal));
    }

    private static BackupAgentRegistration Agent() => new() { Id = Guid.NewGuid(), HostId = "host-a", IsRevoked = false };

    private static BackupAgentCertificate Certificate(BackupAgentRegistration agent, X509Certificate2 presented, DateTimeOffset expires) => new()
    {
        AgentId = agent.Id, Agent = agent,
        Thumbprint = ConfiguredBackupAgentCertificateIssuer.NormalizeThumbprint(presented.Thumbprint),
        NotBefore = Now.AddDays(-1), ExpiresAt = expires
    };

    private static X509Certificate2 BoundCertificate(Guid agentId, string hostId, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=backup-agent-{agentId:N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(ConfiguredBackupAgentCertificateIssuer.EncodedBinding(ConfiguredBackupAgentCertificateIssuer.AgentIdExtensionOid, agentId.ToString("D")));
        request.CertificateExtensions.Add(ConfiguredBackupAgentCertificateIssuer.EncodedBinding(ConfiguredBackupAgentCertificateIssuer.HostIdExtensionOid, hostId));
        return request.CreateSelfSigned(notBefore, notAfter);
    }

    private static X509Certificate2 Authority(DateTimeOffset notBefore, DateTimeOffset notAfter, bool isCa, bool canSign)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=test-agent-ca", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            canSign ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature, true));
        return request.CreateSelfSigned(notBefore, notAfter);
    }

    private static BackupAgentJob Job(Guid agentId, long instanceId, NodeOperationStatus status, DateTimeOffset? leaseExpires) => new()
    {
        AgentId = agentId, AgentInstanceId = instanceId, Status = status, LeaseExpiresAt = leaseExpires, ExpiresAt = Now.AddHours(1)
    };

    private static ControlDbContext ModelContext()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only;Username=model-only;Password=model-only")
            .Options;
        return new ControlDbContext(options);
    }
}
