using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Formats.Asn1;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services.Snapshots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services;

public sealed class BackupAgentProtocolOptions
{
    public const string SectionName = "Backup:AgentProtocol";
    public int CertificateLifetimeDays { get; set; } = 30;
    public int LeaseSeconds { get; set; } = 45;
    public int MaximumLongPollSeconds { get; set; } = 30;
    public string CertificateAuthorityPfxPath { get; set; } = string.Empty;
    public string CertificateAuthorityPfxPassword { get; set; } = string.Empty;
}

public sealed class BackupAgentProtocolException(int statusCode, string safeMessage) : Exception(safeMessage)
{
    public int StatusCode { get; } = statusCode;
}

public interface IBackupAgentCertificateIssuer
{
    IssuedBackupAgentCertificate Issue(string certificateSigningRequestPem, Guid agentId, string hostId, DateTimeOffset now);
}

public sealed record IssuedBackupAgentCertificate(string CertificatePem, string Thumbprint, DateTimeOffset NotBefore, DateTimeOffset ExpiresAt);

public sealed class ConfiguredBackupAgentCertificateIssuer(IOptions<BackupAgentProtocolOptions> options) : IBackupAgentCertificateIssuer
{
    internal const string AgentIdExtensionOid = "1.3.6.1.4.1.55555.1.1";
    internal const string HostIdExtensionOid = "1.3.6.1.4.1.55555.1.2";

    public IssuedBackupAgentCertificate Issue(string certificateSigningRequestPem, Guid agentId, string hostId, DateTimeOffset now)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.CertificateAuthorityPfxPath))
            throw new BackupAgentProtocolException(StatusCodes.Status503ServiceUnavailable, "Agent certificate authority is unavailable.");

        CertificateRequest signingRequest;
        try
        {
            signingRequest = CertificateRequest.LoadSigningRequestPem(
                certificateSigningRequestPem,
                HashAlgorithmName.SHA256,
                CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        }
        catch (CryptographicException)
        {
            throw new BackupAgentProtocolException(StatusCodes.Status400BadRequest, "Certificate signing request is invalid.");
        }

        if (signingRequest.CertificateExtensions.Count != 0)
            throw new BackupAgentProtocolException(StatusCodes.Status400BadRequest, "Certificate signing request extensions are not accepted.");
        if (string.IsNullOrWhiteSpace(hostId) || hostId.Length > 255)
            throw new BackupAgentProtocolException(StatusCodes.Status400BadRequest, "Agent certificate binding is invalid.");

        // The CSR proves possession of the submitted public key. Its subject and extensions are
        // deliberately discarded; all identity-bearing certificate fields are manager-owned.
        var controlledSubject = new X500DistinguishedName($"CN=backup-agent-{agentId:N}");
        IDisposable importedPublicKey;
        CertificateRequest request;
        try
        {
            var subjectPublicKeyInfo = signingRequest.PublicKey.ExportSubjectPublicKeyInfo();
            if (signingRequest.PublicKey.Oid.Value == "1.2.840.113549.1.1.1")
            {
                var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out _);
                importedPublicKey = rsa;
                request = new CertificateRequest(controlledSubject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            else if (signingRequest.PublicKey.Oid.Value == "1.2.840.10045.2.1")
            {
                var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out _);
                importedPublicKey = ecdsa;
                request = new CertificateRequest(controlledSubject, ecdsa, HashAlgorithmName.SHA256);
            }
            else
            {
                throw new BackupAgentProtocolException(StatusCodes.Status400BadRequest, "Certificate signing request key algorithm is unsupported.");
            }
        }
        catch (BackupAgentProtocolException) { throw; }
        catch (CryptographicException)
        {
            throw new BackupAgentProtocolException(StatusCodes.Status400BadRequest, "Certificate signing request is invalid.");
        }
        using (importedPublicKey)
        {
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var eku = new OidCollection { new("1.3.6.1.5.5.7.3.2", "Client Authentication") };
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, true));
            request.CertificateExtensions.Add(EncodedBinding(AgentIdExtensionOid, agentId.ToString("D")));
            request.CertificateExtensions.Add(EncodedBinding(HostIdExtensionOid, hostId));

            try
            {
                using var authority = X509CertificateLoader.LoadPkcs12FromFile(
                    Path.GetFullPath(settings.CertificateAuthorityPfxPath),
                    settings.CertificateAuthorityPfxPassword,
                    X509KeyStorageFlags.EphemeralKeySet);
                ValidateAuthority(authority, now);

                var notBefore = now.AddMinutes(-2);
                var requestedExpiry = now.AddDays(Math.Clamp(settings.CertificateLifetimeDays, 1, 397));
                var authorityExpiry = new DateTimeOffset(authority.NotAfter.ToUniversalTime());
                var expiresAt = requestedExpiry < authorityExpiry ? requestedExpiry : authorityExpiry;
                if (expiresAt <= now.AddMinutes(1))
                    throw new BackupAgentProtocolException(StatusCodes.Status503ServiceUnavailable, "Agent certificate authority is unavailable.");
                var serial = RandomNumberGenerator.GetBytes(16);
                using var certificate = request.Create(authority, notBefore, expiresAt, serial);
                return new(certificate.ExportCertificatePem(), NormalizeThumbprint(certificate.Thumbprint), notBefore, expiresAt);
            }
            catch (BackupAgentProtocolException) { throw; }
            catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException)
            {
                throw new BackupAgentProtocolException(StatusCodes.Status503ServiceUnavailable, "Agent certificate authority is unavailable.");
            }
        }
    }

    internal static string NormalizeThumbprint(string value) =>
        string.Concat(value.Where(Uri.IsHexDigit)).ToUpperInvariant();

    internal static void ValidateAuthority(X509Certificate2 authority, DateTimeOffset now)
    {
        var basicConstraints = authority.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
        var keyUsage = authority.Extensions.OfType<X509KeyUsageExtension>().ToArray();
        if (!authority.HasPrivateKey || basicConstraints.Length != 1 || basicConstraints[0].CertificateAuthority != true ||
            keyUsage.Length != 1 || !keyUsage[0].KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign) ||
            new DateTimeOffset(authority.NotBefore.ToUniversalTime()) > now ||
            new DateTimeOffset(authority.NotAfter.ToUniversalTime()) <= now)
            throw new BackupAgentProtocolException(StatusCodes.Status503ServiceUnavailable, "Agent certificate authority is unavailable.");
    }

    internal static X509Extension EncodedBinding(string oid, string value)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.WriteCharacterString(UniversalTagNumber.UTF8String, value);
        return new X509Extension(oid, writer.Encode(), critical: false);
    }

    internal static bool TryReadBinding(X509Certificate2 certificate, string oid, out string value)
    {
        value = string.Empty;
        var extensions = certificate.Extensions.Cast<X509Extension>().Where(x => x.Oid?.Value == oid).ToArray();
        if (extensions.Length != 1) return false;
        try
        {
            var reader = new AsnReader(extensions[0].RawData, AsnEncodingRules.DER);
            value = reader.ReadCharacterString(UniversalTagNumber.UTF8String);
            reader.ThrowIfNotEmpty();
            return value.Length is > 0 and <= 255;
        }
        catch (AsnContentException) { return false; }
    }
}

public interface IBackupAgentProtocolService
{
    Task<CreateAgentEnrollmentTokenResponse> CreateEnrollmentTokenAsync(Guid userId, int lifetimeMinutes, CancellationToken cancellationToken);
    Task<EnrollBackupAgentResponse> EnrollAsync(EnrollBackupAgentRequest request, CancellationToken cancellationToken);
    Task<EnrollBackupAgentResponse> RenewCertificateAsync(Guid agentId, X509Certificate2? certificate, RenewBackupAgentCertificateRequest request, CancellationToken cancellationToken);
    Task RegisterInstanceAsync(Guid agentId, X509Certificate2? certificate, RegisterBackupAgentInstanceRequest request, CancellationToken cancellationToken);
    Task<BackupAgentJobEnvelopeV1?> AcquireAsync(Guid agentId, X509Certificate2? certificate, AcquireBackupAgentJobRequest request, CancellationToken cancellationToken);
    Task HeartbeatAsync(Guid agentId, Guid jobId, X509Certificate2? certificate, BackupAgentJobHeartbeatRequest request, CancellationToken cancellationToken);
    Task CompleteAsync(Guid agentId, Guid jobId, X509Certificate2? certificate, BackupAgentJobResultRequest request, CancellationToken cancellationToken);
    Task<Guid> QueueAsync(QueueBackupAgentJobRequest request, CancellationToken cancellationToken);
    Task RevokeAgentAsync(Guid agentId, CancellationToken cancellationToken);
    Task RevokeCertificateAsync(string thumbprint, CancellationToken cancellationToken);
}

public sealed class BackupAgentJobSignal
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _signals = new();

    public Task Ticket(Guid agentId) => Get(agentId).Task;

    public void Pulse(Guid agentId)
    {
        while (true)
        {
            var current = Get(agentId);
            var next = NewSignal();
            if (_signals.TryUpdate(agentId, next, current))
            {
                current.TrySetResult();
                return;
            }
        }
    }

    private TaskCompletionSource Get(Guid id) => _signals.GetOrAdd(id, _ => NewSignal());
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Process-local notification layered over durable job state. A waiter always registers its ticket
/// before the first database read, so completion between ticket creation and that read cannot be lost.
/// Durable initial/final reads preserve correctness across manager restarts and notification loss.
/// </summary>
public sealed class BackupAgentJobCompletionSignal
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _signals = new();

    public Task Ticket(Guid jobId) => _signals.GetOrAdd(jobId, _ => NewSignal()).Task;

    public void Pulse(Guid jobId)
    {
        if (_signals.TryRemove(jobId, out var signal)) signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class BackupAgentJobCompletionWaiter(
    BackupAgentJobCompletionSignal signal,
    TimeProvider timeProvider)
{
    public async Task<BackupAgentJob> WaitAsync(
        Guid jobId,
        Func<CancellationToken, Task<BackupAgentJob>> readDurableState,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readDurableState);
        var ticket = signal.Ticket(jobId);
        var initial = await readDurableState(cancellationToken);
        if (IsTerminal(initial.Status)) return initial;
        try
        {
            await ticket.WaitAsync(timeout, timeProvider, cancellationToken);
        }
        catch (TimeoutException)
        {
            // Always perform the final durable read: completion may have committed without an
            // in-process pulse, including across manager restart boundaries.
        }
        return await readDurableState(cancellationToken);
    }

    internal static bool IsTerminal(NodeOperationStatus status) =>
        status is NodeOperationStatus.Succeeded or NodeOperationStatus.Failed or NodeOperationStatus.Cancelled;
}

public sealed class BackupAgentProtocolService(
    IServiceScopeFactory scopes,
    IBackupAgentCertificateIssuer certificateIssuer,
    BackupAgentJobSignal signal,
    BackupAgentJobCompletionSignal completionSignal,
    TimeProvider timeProvider,
    IOptions<BackupAgentProtocolOptions> options,
    IOptions<PhysicalRestoreOrchestratorOptions> restoreOptions) : IBackupAgentProtocolService
{
    public const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private long _nextNonceCleanupTimestamp;

    public async Task<CreateAgentEnrollmentTokenResponse> CreateEnrollmentTokenAsync(Guid userId, int lifetimeMinutes, CancellationToken ct)
    {
        await EnsureAgentsNewWorkAsync(ct);
        if (userId == Guid.Empty) throw BadRequest("Enrollment token owner is invalid.");
        var now = timeProvider.GetUtcNow();
        var expires = now.AddMinutes(Math.Clamp(lifetimeMinutes, 1, 60));
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        db.BackupAgentEnrollmentTokens.Add(new()
        {
            TokenHash = Hash(raw),
            ExpiresAt = expires,
            CreatedAt = now,
            CreatedByUserId = userId
        });
        await db.SaveChangesAsync(ct);
        return new(raw, expires);
    }

    public async Task<EnrollBackupAgentResponse> EnrollAsync(EnrollBackupAgentRequest request, CancellationToken ct)
    {
        await EnsureAgentsNewWorkAsync(ct);
        RejectUnknown(request.UnknownFields);
        if (request.Capabilities.Count is 0 or > 32 || request.Capabilities.Any(x => !Enum.IsDefined(x)) ||
            request.CertificateSigningRequestPem.Length is 0 or > 32_768 ||
            !ValidText(request.HostId, 255) || !ValidText(request.HostIdentity, 1024) ||
            !ValidText(request.AgentVersion, 64) || !ValidText(request.OperatingSystem, 255) ||
            !ValidText(request.EnrollmentToken, 512))
            throw BadRequest("Enrollment request is invalid.");
        var now = timeProvider.GetUtcNow();
        var tokenHash = Hash(request.EnrollmentToken);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var token = await db.BackupAgentEnrollmentTokens.SingleOrDefaultAsync(x => x.TokenHash == tokenHash, ct);
        if (token is null || !FixedEquals(token.TokenHash, tokenHash) || token.UsedAt is not null || token.RevokedAt is not null || token.ExpiresAt <= now)
            throw new BackupAgentProtocolException(StatusCodes.Status401Unauthorized, "Enrollment credential is invalid or expired.");

        var hostHash = Hash(request.HostIdentity);
        if (await db.BackupAgentRegistrations.AnyAsync(x => x.HostId == request.HostId || x.HostIdentityHash == hostHash, ct))
            throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Agent host is already enrolled.");

        var agent = new BackupAgentRegistration
        {
            HostId = request.HostId.Trim(),
            HostIdentityHash = hostHash,
            AgentVersion = request.AgentVersion.Trim(),
            OperatingSystem = request.OperatingSystem.Trim(),
            CapabilitiesJson = JsonSerializer.Serialize(request.Capabilities.Distinct().Order(), JsonOptions),
            RestoreAuthorizationKeyId = string.IsNullOrWhiteSpace(restoreOptions.Value.PublicKeyId)
                ? null : restoreOptions.Value.PublicKeyId,
            RestoreAuthorizationKeyVersion = restoreOptions.Value.PublicKeyVersion > 0
                ? restoreOptions.Value.PublicKeyVersion : null,
            RegisteredAt = now
        };
        var issued = certificateIssuer.Issue(request.CertificateSigningRequestPem, agent.Id, agent.HostId, now);
        agent.Certificates.Add(new()
        {
            Thumbprint = issued.Thumbprint,
            NotBefore = issued.NotBefore,
            ExpiresAt = issued.ExpiresAt
        });
        token.UsedAt = now;
        db.BackupAgentRegistrations.Add(agent);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(agent.Id, issued.CertificatePem, issued.Thumbprint, issued.ExpiresAt, CurrentSchemaVersion);
    }

    public async Task RegisterInstanceAsync(Guid agentId, X509Certificate2? certificate, RegisterBackupAgentInstanceRequest request, CancellationToken ct)
    {
        await EnsureAgentsNewWorkAsync(ct);
        RejectUnknown(request.UnknownFields);
        if (!ValidText(request.InstanceId, 255) || !IsSha256(request.DataDirectoryHash) ||
            !ValidText(request.SystemIdentifier, 32) ||
            !ulong.TryParse(request.SystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var systemIdentifier) || systemIdentifier == 0 ||
            request.Port is < 1 or > 65535 ||
            request.PostgresMajor is < 10 or > 99 || request.TimelineId < 1 ||
            request.Capabilities.Count > 32 || request.Capabilities.Any(x => !Enum.IsDefined(x)))
            throw BadRequest("Agent instance declaration is invalid.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await AuthenticateAndConsumeNonce(db, agentId, certificate, request.RequestNonce, request.RequestedAt, ct);
        var registration = db.BackupAgentRegistrations.Local.Single(x => x.Id == agentId);
        var registeredCapabilities = JsonSerializer.Deserialize<BackupAgentCapability[]>(registration.CapabilitiesJson, JsonOptions) ?? [];
        if (request.Capabilities.Except(registeredCapabilities).Any())
            throw new BackupAgentProtocolException(StatusCodes.Status403Forbidden, "Agent instance declared an unenrolled capability.");
        var instance = await db.BackupAgentInstances.SingleOrDefaultAsync(x => x.AgentId == agentId && x.InstanceId == request.InstanceId, ct);
        instance ??= new BackupAgentInstance { AgentId = agentId, InstanceId = request.InstanceId };
        instance.Port = request.Port;
        instance.DataDirectoryHash = request.DataDirectoryHash;
        instance.SystemIdentifier = request.SystemIdentifier;
        instance.PostgresMajor = request.PostgresMajor;
        instance.TimelineId = request.TimelineId;
        instance.CapabilitiesJson = JsonSerializer.Serialize(request.Capabilities.Distinct().Order(), JsonOptions);
        instance.LastDiscoveredAt = timeProvider.GetUtcNow();
        registration.LastHeartbeatAt = instance.LastDiscoveredAt;
        db.BackupAgentHeartbeats.Add(new() { AgentId = agentId, RecordedAt = instance.LastDiscoveredAt, StatusJson = "{\"kind\":\"instance-registration\"}" });
        if (instance.Id == 0) db.BackupAgentInstances.Add(instance);
        await db.SaveChangesAsync(ct);
    }

    public async Task<EnrollBackupAgentResponse> RenewCertificateAsync(Guid agentId, X509Certificate2? certificate, RenewBackupAgentCertificateRequest request, CancellationToken ct)
    {
        RejectUnknown(request.UnknownFields);
        if (request.CertificateSigningRequestPem.Length is 0 or > 32_768) throw BadRequest("Certificate signing request is invalid.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await AuthenticateAndConsumeNonce(db, agentId, certificate, request.RequestNonce, request.RequestedAt, ct);
        var now = timeProvider.GetUtcNow();
        var registration = db.BackupAgentRegistrations.Local.Single(x => x.Id == agentId);
        var issued = certificateIssuer.Issue(request.CertificateSigningRequestPem, agentId, registration.HostId, now);
        db.BackupAgentCertificates.Add(new()
        {
            AgentId = agentId,
            Thumbprint = issued.Thumbprint,
            NotBefore = issued.NotBefore,
            ExpiresAt = issued.ExpiresAt
        });
        await db.SaveChangesAsync(ct);
        return new(agentId, issued.CertificatePem, issued.Thumbprint, issued.ExpiresAt, CurrentSchemaVersion);
    }

    public async Task<BackupAgentJobEnvelopeV1?> AcquireAsync(Guid agentId, X509Certificate2? certificate, AcquireBackupAgentJobRequest request, CancellationToken ct)
    {
        RejectUnknown(request.UnknownFields);
        if (!ValidText(request.InstanceId, 255)) throw BadRequest("Agent job acquire request is invalid.");
        var wait = TimeSpan.FromSeconds(Math.Clamp(request.WaitSeconds, 0, options.Value.MaximumLongPollSeconds));
        var ticket = signal.Ticket(agentId);
        var result = await TryAcquire(agentId, certificate, request.InstanceId, request.RequestNonce, request.RequestedAt, ct);
        if (result is not null || wait == TimeSpan.Zero) return result;
        try { await ticket.WaitAsync(wait, ct); }
        catch (TimeoutException) { }
        // A fresh nonce is mandatory for the second state-changing attempt. The first attempt has
        // already authenticated and consumed this request nonce, so this pass only reads/acquires.
        return await TryAcquire(agentId, certificate, request.InstanceId, null, request.RequestedAt, ct);
    }

    public async Task HeartbeatAsync(Guid agentId, Guid jobId, X509Certificate2? certificate, BackupAgentJobHeartbeatRequest request, CancellationToken ct)
    {
        RejectUnknown(request.UnknownFields);
        if (!ValidText(request.InstanceId, 255) || !ValidText(request.JobNonce, 128)) throw BadRequest("Agent job heartbeat is invalid.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await AuthenticateAndConsumeNonce(db, agentId, certificate, request.RequestNonce, request.RequestedAt, ct);
        var job = await BoundLeasedJob(db, agentId, jobId, request.InstanceId, request.JobNonce, ct);
        var now = timeProvider.GetUtcNow();
        if (job.LeaseExpiresAt <= now) throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Job lease has expired.");
        try { RecoveryScaleGuards.RequireMonotonicProgress(job.ProcessedBytes, request.ProcessedBytes, request.TotalBytes); }
        catch (InvalidOperationException) { throw BadRequest("Agent job progress is invalid or regressed."); }
        job.Status = NodeOperationStatus.Running;
        job.Version++;
        job.LeaseExpiresAt = now.AddSeconds(Math.Clamp(options.Value.LeaseSeconds, 15, 300));
        job.ProcessedBytes = Math.Max(0, request.ProcessedBytes);
        job.TotalBytes = request.TotalBytes is null ? null : Math.Max(job.ProcessedBytes, request.TotalBytes.Value);
        var attempt = job.Attempts.OrderByDescending(x => x.AttemptNumber).First();
        attempt.Status = NodeOperationStatus.Running;
        attempt.HeartbeatAt = now;
        var registration = db.BackupAgentRegistrations.Local.Single(x => x.Id == agentId);
        registration.LastHeartbeatAt = now;
        db.BackupAgentHeartbeats.Add(new()
        {
            AgentId = agentId,
            RecordedAt = now,
            StatusJson = JsonSerializer.Serialize(new { kind = "job-heartbeat", jobId, job.ProcessedBytes, job.TotalBytes }, JsonOptions)
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task CompleteAsync(Guid agentId, Guid jobId, X509Certificate2? certificate, BackupAgentJobResultRequest request, CancellationToken ct)
    {
        RejectUnknown(request.UnknownFields);
        if (!ValidText(request.InstanceId, 255) || !ValidText(request.JobNonce, 128)) throw BadRequest("Agent job result is invalid.");
        if (request.Status is not (NodeOperationStatus.Succeeded or NodeOperationStatus.Failed or NodeOperationStatus.Cancelled))
            throw BadRequest("Job result status is invalid.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await AuthenticateAndConsumeNonce(db, agentId, certificate, request.RequestNonce, request.RequestedAt, ct);
        var job = await db.BackupAgentJobs.Include(x => x.Attempts).SingleOrDefaultAsync(x => x.Id == jobId && x.AgentId == agentId, ct)
            ?? throw new BackupAgentProtocolException(StatusCodes.Status404NotFound, "Agent job was not found.");
        var instance = await db.BackupAgentInstances.SingleOrDefaultAsync(
            x => x.AgentId == agentId && x.InstanceId == request.InstanceId, ct)
            ?? throw new BackupAgentProtocolException(StatusCodes.Status403Forbidden, "Agent instance binding is invalid.");
        ValidateIdentityPayloadBinding(job, instance);
        ValidateResult(job, instance, request.Status, request.Result, timeProvider.GetUtcNow());
        var resultJson = request.Result?.GetRawText();
        var safeError = SanitizeError(request.SafeError);
        if (job.Operation == BackupAgentOperation.DiscoverPostgresIdentity && safeError is not null)
            safeError = "Agent PostgreSQL identity discovery failed.";
        if (job.Status is NodeOperationStatus.Succeeded or NodeOperationStatus.Failed or NodeOperationStatus.Cancelled)
        {
            if (job.LeaseOwner == request.InstanceId && FixedEquals(job.Nonce, request.JobNonce) &&
                job.Status == request.Status && job.ResultJson == resultJson && job.SafeError == safeError)
                return;
            throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Job already has a different terminal result.");
        }
        ValidateLeaseBinding(job, request.InstanceId, request.JobNonce);
        var now = timeProvider.GetUtcNow();
        if (job.LeaseExpiresAt <= now) throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Job lease has expired.");
        job.Status = request.Status;
        job.Version++;
        job.ResultJson = resultJson;
        job.SafeError = safeError;
        job.LeaseExpiresAt = null;
        var attempt = job.Attempts.OrderByDescending(x => x.AttemptNumber).First();
        attempt.Status = request.Status;
        attempt.ResultJson = job.ResultJson;
        attempt.SafeError = job.SafeError;
        attempt.CompletedAt = now;
        if (job.Operation == BackupAgentOperation.DiscoverPostgresIdentity &&
            request.Status == NodeOperationStatus.Succeeded)
        {
            // Result validation above proved exact registered agent/instance/data-directory binding.
            // Persist discovery freshness only; identity replacement requires explicit registration.
            instance.LastDiscoveredAt = now;
        }
        if (job.Operation == BackupAgentOperation.CaptureWalCoverageProbe && request.Status == NodeOperationStatus.Succeeded)
        {
            var typed = request.Result!.Value.Deserialize<CaptureWalCoverageProbeResultV1>(JsonOptions)!;
            var node = await db.BackupRunNodes.SingleAsync(x => x.Id == typed.BackupRunNodeId, ct);
            if (node.AgentId != agentId || !FixedEquals(node.InstanceId, instance.InstanceId) ||
                !FixedEquals(node.SystemIdentifier, typed.SystemIdentifier) || node.TimelineId != typed.TimelineId ||
                node.PostgresMajor != typed.PostgresMajor)
                throw new BackupAgentProtocolException(StatusCodes.Status409Conflict,
                    "WAL coverage target binding changed before evidence persistence.");
            await RequireWalRepositoryBindingAsync(db, node, typed.RepositoryId, typed.Stanza, ct);
            using var payloadDocument = JsonDocument.Parse(job.PayloadJson);
            var coordinatorRestorePointLsn = payloadDocument.RootElement
                .GetProperty("coordinatorRestorePointLsn").GetString()!.ToUpperInvariant();
            // Historical BR-0505 probes re-read an immutable dependency. Keep the original BR-0502
            // run-node evidence untouched; the reconciliation result is recorded on the recovery point.
            if (!payloadDocument.RootElement.TryGetProperty("requiredArchiveSegment", out _))
            {
                node.WalCoverageProbeLsn = typed.ProbeLsn;
                node.WalCoverageSegment = typed.ProbeSegment;
                node.HeartbeatAt = now;
                node.DiagnosticJson = JsonSerializer.Serialize(new
                {
                    kind = "WalCoverageProbeEvidenceV1",
                    jobId = job.Id,
                    typed.RepositoryId,
                    typed.Stanza,
                    coordinatorRestorePointLsn,
                    typed.ProbeLsn,
                    typed.ProbeSegment,
                    typed.SystemIdentifier,
                    typed.TimelineId,
                    typed.PostgresMajor,
                    typed.SwitchRequested,
                    typed.SwitchLsn,
                    typed.ArchiveMin,
                    typed.ArchiveMax,
                    typed.CoveredAt,
                    typed.Attempts
                }, JsonOptions);
            }
        }
        await db.SaveChangesAsync(ct);
        completionSignal.Pulse(job.Id);
    }

    public async Task<Guid> QueueAsync(QueueBackupAgentJobRequest request, CancellationToken ct)
    {
        RejectUnknown(request.UnknownFields);
        ValidateQueueRequest(request);
        ValidatePayload(request.Operation, request.PayloadSchemaVersion, request.Payload);
        var now = timeProvider.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var scopedGate = scope.ServiceProvider.GetRequiredService<IRecoveryFeatureGate>();
        try { await scopedGate.EnsureAgentsNewWorkAllowedAsync(ct); }
        catch (RecoveryFeatureRejectedException)
        {
            if (!await IsNarrowSafetyContinuationAsync(db, request, ct)) throw;
        }
        var agent = await db.BackupAgentRegistrations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.AgentId, ct);
        if (agent is null || agent.IsRevoked) throw new BackupAgentProtocolException(StatusCodes.Status404NotFound, "Eligible agent was not found.");
        if (request.Operation == BackupAgentOperation.CaptureWalCoverageProbe && request.AgentInstanceId is null)
            throw BadRequest("A WAL coverage job requires one exact registered PostgreSQL instance.");
        if (request.AgentInstanceId is { } instanceId)
        {
            var selectedInstance = await db.BackupAgentInstances.AsNoTracking().SingleOrDefaultAsync(
                x => x.Id == instanceId && x.AgentId == request.AgentId, ct)
                ?? throw BadRequest("Agent instance does not belong to the selected agent.");
            if (!BackupAgentProtocolRules.CanExecute(selectedInstance.CapabilitiesJson, request.Operation))
                throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Agent instance does not declare the required operation capability.");
            if (request.Operation == BackupAgentOperation.PgBackRestBackup &&
                (!FixedEquals(selectedInstance.SystemIdentifier, request.Payload.GetProperty("expectedSystemIdentifier").GetString()!) ||
                 selectedInstance.TimelineId != request.Payload.GetProperty("expectedTimelineId").GetInt32() ||
                 selectedInstance.PostgresMajor != request.Payload.GetProperty("expectedPostgresMajor").GetInt32()))
                throw new BackupAgentProtocolException(StatusCodes.Status409Conflict,
                    "Agent instance identity does not match the immutable physical backup binding.");
            if (request.Operation == BackupAgentOperation.CaptureWalCoverageProbe)
            {
                var declared = JsonSerializer.Deserialize<BackupAgentCapability[]>(selectedInstance.CapabilitiesJson, JsonOptions) ?? [];
                if (request.Payload.GetProperty("allowForceWalSwitch").GetBoolean() &&
                    !declared.Contains(BackupAgentCapability.WalSwitch))
                    throw new BackupAgentProtocolException(StatusCodes.Status409Conflict,
                        "Agent instance does not declare the required WAL switch capability.");
                var nodeId = request.Payload.GetProperty("backupRunNodeId").GetInt64();
                var node = await db.BackupRunNodes.AsNoTracking().SingleOrDefaultAsync(x => x.Id == nodeId, ct)
                    ?? throw BadRequest("Physical backup run node was not found.");
                if (!FixedEquals(request.Payload.GetProperty("expectedSystemIdentifier").GetString()!, selectedInstance.SystemIdentifier) ||
                    request.Payload.GetProperty("expectedTimelineId").GetInt32() != selectedInstance.TimelineId ||
                    request.Payload.GetProperty("expectedPostgresMajor").GetInt32() != selectedInstance.PostgresMajor ||
                    node.AgentId != request.AgentId || !FixedEquals(node.InstanceId, selectedInstance.InstanceId) ||
                    !FixedEquals(node.SystemIdentifier, selectedInstance.SystemIdentifier) ||
                    node.TimelineId != selectedInstance.TimelineId || node.PostgresMajor != selectedInstance.PostgresMajor)
                    throw new BackupAgentProtocolException(StatusCodes.Status409Conflict,
                        "WAL coverage target does not match the immutable physical node binding.");
                await RequireWalRepositoryBindingAsync(db, node,
                    request.Payload.GetProperty("repositoryId").GetString()!,
                    request.Payload.GetProperty("stanza").GetString()!, ct);
            }
        }
        else if (!BackupAgentProtocolRules.CanExecute(agent.CapabilitiesJson, request.Operation))
            throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Agent does not declare the required operation capability.");
        var prior = await db.BackupAgentJobs.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == request.AgentId && x.IdempotencyKey == request.IdempotencyKey, ct);
        if (prior is not null) return prior.Id;
        var job = new BackupAgentJob
        {
            AgentId = request.AgentId,
            AgentInstanceId = request.AgentInstanceId,
            BackupRunNodeId = request.Operation == BackupAgentOperation.CaptureWalCoverageProbe
                ? request.Payload.GetProperty("backupRunNodeId").GetInt64() : null,
            Operation = request.Operation,
            PayloadSchemaVersion = request.PayloadSchemaVersion,
            PayloadJson = request.Payload.GetRawText(),
            IdempotencyKey = request.IdempotencyKey,
            Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
            IssuedAt = now,
            ExpiresAt = now.AddMinutes(Math.Clamp(request.LifetimeMinutes, 1, 1440))
        };
        db.BackupAgentJobs.Add(job);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            var concurrent = await db.BackupAgentJobs.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == request.AgentId && x.IdempotencyKey == request.IdempotencyKey, ct);
            if (concurrent is not null) return concurrent.Id;
            throw;
        }
        signal.Pulse(request.AgentId);
        return job.Id;
    }

    private async Task EnsureAgentsNewWorkAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecoveryFeatureGate>().EnsureAgentsNewWorkAllowedAsync(ct);
    }

    private static async Task<bool> IsNarrowSafetyContinuationAsync(ControlDbContext db,
        QueueBackupAgentJobRequest request, CancellationToken ct)
    {
        if (request.Operation == BackupAgentOperation.RestoreDrillCleanup &&
            request.Payload.TryGetProperty("drillRunId", out var drillValue) && drillValue.TryGetGuid(out var drillId))
            return await db.RestoreDrillRuns.AsNoTracking().AnyAsync(x => x.Id == drillId && x.MutationStarted &&
                (x.Status == RestoreDrillStatus.CleaningUp || x.Status == RestoreDrillStatus.RecoveryRequired), ct);

        var recoveryOperations = new[] { BackupAgentOperation.StopPostgres, BackupAgentOperation.StartPostgresRecovery,
            BackupAgentOperation.PromoteOrResumeRecovery, BackupAgentOperation.PrepareDataDirectory,
            BackupAgentOperation.RestoreBackupSet, BackupAgentOperation.ConfigureRecovery,
            BackupAgentOperation.StartIsolated, BackupAgentOperation.ObserveRecoveryTarget,
            BackupAgentOperation.Promote, BackupAgentOperation.Resume, BackupAgentOperation.StopInstance,
            BackupAgentOperation.SnapshotValidateAndStartIsolated };
        if (!recoveryOperations.Contains(request.Operation) ||
            !request.Payload.TryGetProperty("restoreRunId", out var runValue) || !runValue.TryGetGuid(out var restoreId))
            return false;
        var prefix = $"restore:{restoreId:N}:";
        return await db.RestoreRuns.AsNoTracking().AnyAsync(x => x.Id == restoreId && x.Status == RestoreRunStatus.RecoveryRequired, ct) ||
               await db.BackupAgentJobs.AsNoTracking().AnyAsync(x => x.IdempotencyKey.StartsWith(prefix) &&
                   x.Operation != BackupAgentOperation.ObserveRecoveryTarget, ct);
    }

    public async Task RevokeAgentAsync(Guid agentId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var agent = await db.BackupAgentRegistrations.Include(x => x.Certificates).SingleOrDefaultAsync(x => x.Id == agentId, ct)
            ?? throw new BackupAgentProtocolException(StatusCodes.Status404NotFound, "Agent was not found.");
        var now = timeProvider.GetUtcNow();
        agent.IsRevoked = true;
        foreach (var certificate in agent.Certificates.Where(x => x.RevokedAt is null)) certificate.RevokedAt = now;
        await db.SaveChangesAsync(ct);
        signal.Pulse(agentId);
    }

    public async Task RevokeCertificateAsync(string thumbprint, CancellationToken ct)
    {
        var normalized = ConfiguredBackupAgentCertificateIssuer.NormalizeThumbprint(thumbprint);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var certificate = await db.BackupAgentCertificates.SingleOrDefaultAsync(x => x.Thumbprint == normalized, ct)
            ?? throw new BackupAgentProtocolException(StatusCodes.Status404NotFound, "Agent certificate was not found.");
        certificate.RevokedAt ??= timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private async Task<BackupAgentJobEnvelopeV1?> TryAcquire(Guid agentId, X509Certificate2? certificate, string instanceId, string? nonce, DateTimeOffset requestedAt, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        if (nonce is not null) await AuthenticateAndConsumeNonce(db, agentId, certificate, nonce, requestedAt, ct);
        else await Authenticate(db, agentId, certificate, ct);
        var instance = await db.BackupAgentInstances.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == agentId && x.InstanceId == instanceId, ct)
            ?? throw new BackupAgentProtocolException(StatusCodes.Status403Forbidden, "Agent instance binding is invalid.");
        var allowedOperations = BackupAgentProtocolRules.AllowedOperations(instance.CapabilitiesJson);
        var gate = scope.ServiceProvider.GetRequiredService<IRecoveryFeatureGate>();
        var agentsEnabled = (await gate.GetAsync(RecoveryFeatures.Agents, null, ct)).Effective;
        if (!agentsEnabled)
            allowedOperations = allowedOperations.Where(IsRecoveryContinuationOperation).ToArray();
        var now = timeProvider.GetUtcNow();
        BackupAgentJob? job;
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            var bounded = await db.BackupAgentJobs.Include(x => x.Attempts)
                .Where(x => x.AgentId == agentId && allowedOperations.Contains(x.Operation) &&
                    (x.AgentInstanceId == null || x.AgentInstanceId == instance.Id) &&
                    (x.Status == NodeOperationStatus.Pending || x.Status == NodeOperationStatus.Leased ||
                     x.Status == NodeOperationStatus.Running))
                .OrderBy(x => x.Id).Take(101).ToArrayAsync(ct);
            if (bounded.Length > 100)
                throw new InvalidOperationException("Agent pending-job scan exceeds its bounded safety limit.");
            job = bounded.Where(x => x.ExpiresAt > now &&
                    (x.Status == NodeOperationStatus.Pending || x.LeaseExpiresAt <= now))
                .OrderBy(x => x.IssuedAt).FirstOrDefault();
        }
        else
        {
            job = await db.BackupAgentJobs.Include(x => x.Attempts)
                .Where(x => x.AgentId == agentId && x.ExpiresAt > now &&
                    allowedOperations.Contains(x.Operation) &&
                    (x.AgentInstanceId == null || x.AgentInstanceId == instance.Id) &&
                    (x.Status == NodeOperationStatus.Pending ||
                     ((x.Status == NodeOperationStatus.Leased || x.Status == NodeOperationStatus.Running) && x.LeaseExpiresAt <= now)))
                .OrderBy(x => x.IssuedAt).FirstOrDefaultAsync(ct);
        }
        if (job is null) return null;
        if (!agentsEnabled)
        {
            using var safetyPayload = JsonDocument.Parse(job.PayloadJson);
            if (!await IsNarrowSafetyContinuationAsync(db, new QueueBackupAgentJobRequest(job.AgentId,
                    job.AgentInstanceId, job.Operation, job.PayloadSchemaVersion, safetyPayload.RootElement,
                    job.IdempotencyKey), ct))
                return null;
        }
        using (var payloadDocument = JsonDocument.Parse(job.PayloadJson))
            ValidatePayload(job.Operation, job.PayloadSchemaVersion, payloadDocument.RootElement);
        ValidateIdentityPayloadBinding(job, instance);
        var abandoned = job.Attempts.OrderByDescending(x => x.AttemptNumber).FirstOrDefault(x => x.CompletedAt is null);
        if (abandoned is not null)
        {
            abandoned.Status = NodeOperationStatus.Orphaned;
            abandoned.CompletedAt = now;
            abandoned.SafeError = "Lease expired before completion.";
        }
        job.Status = NodeOperationStatus.Leased;
        job.Version++;
        job.LeaseOwner = instanceId;
        job.LeaseExpiresAt = now.AddSeconds(Math.Clamp(options.Value.LeaseSeconds, 15, 300));
        var attempt = new BackupAgentJobAttempt
        {
            AttemptNumber = job.Attempts.Count == 0 ? 1 : job.Attempts.Max(x => x.AttemptNumber) + 1,
            Status = NodeOperationStatus.Leased,
            StartedAt = now
        };
        job.Attempts.Add(attempt);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return null; }
        return new(CurrentSchemaVersion, job.Id, job.Operation, job.IdempotencyKey, job.Nonce,
            job.IssuedAt, job.ExpiresAt, job.LeaseExpiresAt.Value, JsonDocument.Parse(job.PayloadJson).RootElement.Clone());
    }

    private async Task AuthenticateAndConsumeNonce(ControlDbContext db, Guid agentId, X509Certificate2? certificate, string nonce, DateTimeOffset requestedAt, CancellationToken ct)
    {
        await Authenticate(db, agentId, certificate, ct);
        var now = timeProvider.GetUtcNow();
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length > 128 || !BackupAgentProtocolRules.IsRequestTimeAcceptable(requestedAt, now))
            throw BadRequest("Request nonce or timestamp is invalid.");
        db.BackupAgentRequestNonces.Add(new()
        {
            AgentId = agentId,
            NonceHash = Hash(nonce),
            SeenAt = now,
            ExpiresAt = now.AddMinutes(10)
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { throw new BackupAgentProtocolException(StatusCodes.Status409Conflict, "Request nonce was already used."); }
        await MaybeCleanupExpiredNonces(db, now, ct);
    }

    private static bool IsRecoveryContinuationOperation(BackupAgentOperation operation) => operation is
        BackupAgentOperation.RestoreDrillCleanup or BackupAgentOperation.StopPostgres or
        BackupAgentOperation.StartPostgresRecovery or BackupAgentOperation.PromoteOrResumeRecovery or
        BackupAgentOperation.PrepareDataDirectory or BackupAgentOperation.RestoreBackupSet or
        BackupAgentOperation.ConfigureRecovery or BackupAgentOperation.StartIsolated or
        BackupAgentOperation.ObserveRecoveryTarget or BackupAgentOperation.Promote or BackupAgentOperation.Resume or
        BackupAgentOperation.StopInstance or BackupAgentOperation.SnapshotValidateAndStartIsolated;

    private async Task Authenticate(ControlDbContext db, Guid agentId, X509Certificate2? certificate, CancellationToken ct)
    {
        if (certificate is null) throw new BackupAgentProtocolException(StatusCodes.Status401Unauthorized, "A client certificate is required.");
        var now = timeProvider.GetUtcNow();
        var thumbprint = ConfiguredBackupAgentCertificateIssuer.NormalizeThumbprint(certificate.Thumbprint);
        var row = await db.BackupAgentCertificates.Include(x => x.Agent).SingleOrDefaultAsync(x => x.Thumbprint == thumbprint, ct);
        if (!BackupAgentProtocolRules.IsCertificateAuthorized(row, agentId, thumbprint, certificate, now))
            throw new BackupAgentProtocolException(StatusCodes.Status401Unauthorized, "Agent certificate is invalid, expired, revoked, or not bound to this agent.");
    }

    private async Task<BackupAgentJob> BoundLeasedJob(ControlDbContext db, Guid agentId, Guid jobId, string instanceId, string jobNonce, CancellationToken ct)
    {
        var job = await db.BackupAgentJobs.Include(x => x.Attempts).SingleOrDefaultAsync(x => x.Id == jobId && x.AgentId == agentId, ct)
            ?? throw new BackupAgentProtocolException(StatusCodes.Status404NotFound, "Agent job was not found.");
        ValidateLeaseBinding(job, instanceId, jobNonce);
        return job;
    }

    private static void ValidateLeaseBinding(BackupAgentJob job, string instanceId, string jobNonce)
    {
        if (job.LeaseOwner != instanceId || !FixedEquals(job.Nonce, jobNonce) || job.Status is not (NodeOperationStatus.Leased or NodeOperationStatus.Running))
            throw new BackupAgentProtocolException(StatusCodes.Status403Forbidden, "Agent job lease binding is invalid.");
    }

    internal static void ValidatePayload(BackupAgentOperation operation, int schemaVersion, JsonElement payload)
    {
        if (schemaVersion != CurrentSchemaVersion) throw BadRequest("Agent job schema version is unsupported.");
        if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 1_048_576)
            throw BadRequest("Agent job payload exceeds the resource limit.");
        if (operation == BackupAgentOperation.DiscoverPostgresIdentity)
        {
            RequireExactObject(payload, "instanceId", "expectedDataDirectoryHash");
            if (payload.GetProperty("instanceId").ValueKind != JsonValueKind.String || payload.GetProperty("expectedDataDirectoryHash").ValueKind != JsonValueKind.String)
                throw BadRequest("Agent job payload is invalid.");
            if (!ValidText(payload.GetProperty("instanceId").GetString(), 255) ||
                !IsSha256(payload.GetProperty("expectedDataDirectoryHash").GetString()!))
                throw BadRequest("Agent job payload identity is invalid.");
            return;
        }
        if (operation == BackupAgentOperation.CaptureWalCoverageProbe)
        {
            var baseFields = new[] { "instanceId", "repositoryId", "stanza", "expectedSystemIdentifier",
                "expectedTimelineId", "expectedPostgresMajor", "coordinatorRestorePointLsn", "backupRunNodeId",
                "allowForceWalSwitch", "timeoutSeconds", "pollIntervalMilliseconds" };
            var historical = payload.TryGetProperty("requiredProbeLsn", out _) || payload.TryGetProperty("requiredArchiveSegment", out _);
            var interval = payload.TryGetProperty("requiredIntervalStartLsn", out _);
            RequireExactObject(payload, historical ? (interval ? [.. baseFields, "requiredProbeLsn", "requiredArchiveSegment", "requiredIntervalStartLsn"] :
                [.. baseFields, "requiredProbeLsn", "requiredArchiveSegment"]) : baseFields);
            CaptureWalCoverageProbePayloadV1 typed;
            try { typed = payload.Deserialize<CaptureWalCoverageProbePayloadV1>(JsonOptions) ?? throw new JsonException(); }
            catch (JsonException) { throw BadRequest("Agent WAL coverage payload is invalid."); }
            if (!ValidText(typed.InstanceId, 255) || !ValidText(typed.RepositoryId, 128) ||
                !ValidPgBackRestName(typed.RepositoryId, 128) || !ValidText(typed.Stanza, 64) ||
                !ValidPgBackRestName(typed.Stanza, 64) ||
                !ulong.TryParse(typed.ExpectedSystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var sid) || sid == 0 ||
                typed.ExpectedTimelineId <= 0 || typed.ExpectedPostgresMajor is < 14 or > 18 ||
                !ValidLsn(typed.CoordinatorRestorePointLsn.ToUpperInvariant()) || typed.BackupRunNodeId <= 0 ||
                (typed.RequiredProbeLsn is null) != (typed.RequiredArchiveSegment is null) ||
                typed.RequiredProbeLsn is not null && (!ValidLsn(typed.RequiredProbeLsn.ToUpperInvariant()) ||
                    !ValidWalSegment(typed.RequiredArchiveSegment!) ||
                    !int.TryParse(typed.RequiredArchiveSegment![..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var requiredTimeline) ||
                    requiredTimeline != typed.ExpectedTimelineId || typed.AllowForceWalSwitch) ||
                typed.RequiredIntervalStartLsn is not null && (!historical || !ValidLsn(typed.RequiredIntervalStartLsn.ToUpperInvariant())) ||
                typed.TimeoutSeconds is < 5 or > 3600 || typed.PollIntervalMilliseconds is < 100 or > 30_000)
                throw BadRequest("Agent WAL coverage payload binding is invalid.");
            return;
        }
        if (operation == BackupAgentOperation.SnapshotValidateAndStartIsolated)
        {
            RequireExactObject(payload, "schemaVersion", "restoreRunId", "planHash", "targetAgentId",
                "agentInstanceId", "providerInstanceId", "expectedTargetIdentityHash",
                "expectedPgDataLocationHash", "expectedWalLocationHash", "bindings");
            SnapshotAgentRestorePayloadV1 typed;
            try { typed = payload.Deserialize<SnapshotAgentRestorePayloadV1>(JsonOptions) ?? throw new JsonException(); }
            catch (JsonException) { throw BadRequest("Agent snapshot restore payload is invalid."); }
            if (typed.SchemaVersion != 1 || typed.RestoreRunId == Guid.Empty || typed.TargetAgentId == Guid.Empty ||
                !IsSha256(typed.PlanHash) || !ValidText(typed.AgentInstanceId, 255) ||
                !ValidText(typed.ProviderInstanceId, 128) || !IsSha256(typed.ExpectedTargetIdentityHash) ||
                !IsSha256(typed.ExpectedPgDataLocationHash) || !IsSha256(typed.ExpectedWalLocationHash) ||
                typed.Bindings.Count is < 1 or > 64 ||
                typed.Bindings.Select(x => x.CloneVolumeId).Distinct(StringComparer.Ordinal).Count() != typed.Bindings.Count ||
                typed.Bindings.Select(x => x.DeviceName).Distinct(StringComparer.Ordinal).Count() != typed.Bindings.Count ||
                typed.Bindings.Any(x => !ValidText(x.CloneVolumeId, 128) || !ValidText(x.DeviceName, 128) ||
                    x.Roles.Count == 0 || x.Roles.Any(role => role is not ("PgData" or "Wal" or "Tablespace" or "Root")) ||
                    x.Tablespaces.Any(space => space.Oid == 0 || !IsSha256(space.LocationHash))))
                throw BadRequest("Agent snapshot restore payload binding is invalid.");
            return;
        }
        if (operation == BackupAgentOperation.RestoreDrillCleanup)
        {
            RequireExactObject(payload, "schemaVersion", "drillRunId", "restoreRunId", "planHash",
                "targetAgentId", "agentInstanceId", "serviceId", "expectedDataDirectoryHash",
                "resetDataDirectory", "unmountSnapshotStorage", "authorization");
            var typed = payload.Deserialize<RestoreDrillCleanupAgentPayloadV1>(JsonOptions)
                ?? throw BadRequest("Agent cleanup payload is invalid.");
            if (typed.SchemaVersion != 1 || typed.DrillRunId == Guid.Empty || typed.RestoreRunId == Guid.Empty ||
                typed.TargetAgentId == Guid.Empty || !IsSha256(typed.PlanHash) || !ValidText(typed.AgentInstanceId, 255) ||
                !ValidText(typed.ServiceId, 255) || !IsSha256(typed.ExpectedDataDirectoryHash) || !typed.ResetDataDirectory ||
                typed.Authorization is null || typed.Authorization.Purpose != "restore-drill-cleanup" ||
                typed.Authorization.Operation != BackupAgentOperation.RestoreDrillCleanup.ToString() ||
                !IsSha256(typed.Authorization.BindingDigest) || !ValidText(typed.Authorization.TokenId, 255))
                throw BadRequest("Agent cleanup payload binding is invalid.");
            return;
        }
        if (IsPhysicalRestoreOperation(operation))
        {
            RequireExactObject(payload, "schemaVersion", "restoreRunId", "nodeId", "recoveryPointId", "groupId",
                "planHash", "targetAgentId", "instanceId", "serviceId", "dataDirectoryHash",
                "preRestoreSystemIdentifier", "preRestoreTimelineId", "preRestorePostgresMajor",
                "restoredSystemIdentifier", "restoredTimelineId", "restoredPostgresMajor", "repositoryId", "stanza",
                "backupSet", "recoveryTargetName", "tablespaceMappingIds", "authorization");
            if (!payload.GetProperty("schemaVersion").TryGetInt32(out var physicalSchema) || physicalSchema != 1 ||
                !Guid.TryParse(payload.GetProperty("restoreRunId").GetString(), out var restoreRunId) || restoreRunId == Guid.Empty ||
                !Guid.TryParse(payload.GetProperty("nodeId").GetString(), out var nodeId) || nodeId == Guid.Empty ||
                !Guid.TryParse(payload.GetProperty("targetAgentId").GetString(), out var targetAgentId) || targetAgentId == Guid.Empty ||
                !ValidText(payload.GetProperty("instanceId").GetString(), 255) ||
                !IsSha256(payload.GetProperty("planHash").GetString() ?? string.Empty) ||
                !IsSha256(payload.GetProperty("dataDirectoryHash").GetString() ?? string.Empty) ||
                !ValidRestorePointName(payload.GetProperty("recoveryTargetName").GetString()))
                throw BadRequest("Agent physical restore payload binding is invalid.");
            return;
        }
        if (operation is not (BackupAgentOperation.PgBackRestCheck or BackupAgentOperation.PgBackRestInfo or
            BackupAgentOperation.PgBackRestBackup or BackupAgentOperation.PgBackRestVerify or BackupAgentOperation.PgBackRestExpire))
            throw BadRequest("Agent job operation has no installed typed handler schema.");
        var fields = operation switch
        {
            BackupAgentOperation.PgBackRestBackup => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption", "backupType", "expectedSystemIdentifier", "expectedTimelineId", "expectedPostgresMajor" },
            BackupAgentOperation.PgBackRestVerify => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption", "expectedBackupLabels" },
            BackupAgentOperation.PgBackRestExpire => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption", "exactBackupSetIds", "planHash", "inventoryFingerprint", "authorizationHash", "authorization" },
            _ => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption" }
        };
        RequireExactObject(payload, fields);
        if (!ValidText(payload.GetProperty("instanceId").GetString(), 255) ||
            !ValidText(payload.GetProperty("repositoryId").GetString(), 128) ||
            !ValidPgBackRestName(payload.GetProperty("repositoryId").GetString()!, 128) ||
            !ValidText(payload.GetProperty("stanza").GetString(), 64) ||
            !ValidPgBackRestName(payload.GetProperty("stanza").GetString()!, 64) ||
            payload.GetProperty("requiredEncryption").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw BadRequest("Agent pgBackRest payload is invalid.");
        var minimumText = payload.GetProperty("minimumProviderVersion");
        if (minimumText.ValueKind != JsonValueKind.Null &&
            (minimumText.ValueKind != JsonValueKind.String || !ValidText(minimumText.GetString(), 32) ||
             !Version.TryParse(minimumText.GetString(), out var minimum) || minimum.Major < 1))
            throw BadRequest("Agent pgBackRest minimum version is invalid.");
        if (operation == BackupAgentOperation.PgBackRestBackup &&
            (payload.GetProperty("backupType").ValueKind != JsonValueKind.String ||
             payload.GetProperty("backupType").GetString() is not ("full" or "diff" or "incr") ||
             payload.GetProperty("expectedSystemIdentifier").ValueKind != JsonValueKind.String ||
             !ulong.TryParse(payload.GetProperty("expectedSystemIdentifier").GetString(), NumberStyles.None,
                 CultureInfo.InvariantCulture, out var systemIdentifier) || systemIdentifier == 0 ||
             !payload.GetProperty("expectedTimelineId").TryGetInt32(out var timelineId) || timelineId <= 0 ||
             !payload.GetProperty("expectedPostgresMajor").TryGetInt32(out var postgresMajor) || postgresMajor < 10))
            throw BadRequest("Agent pgBackRest backup type is invalid.");
        if (operation == BackupAgentOperation.PgBackRestVerify)
        {
            var labels = payload.GetProperty("expectedBackupLabels");
            if (labels.ValueKind != JsonValueKind.Array || labels.GetArrayLength() > 10_000 ||
                labels.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !ValidBackupLabel(x.GetString()!)) ||
                labels.EnumerateArray().Select(x => x.GetString()).Distinct(StringComparer.Ordinal).Count() != labels.GetArrayLength())
                throw BadRequest("Agent pgBackRest expected inventory is invalid.");
        }
        if (operation == BackupAgentOperation.PgBackRestExpire)
        {
            var labels = payload.GetProperty("exactBackupSetIds");
            if (labels.ValueKind != JsonValueKind.Array || labels.GetArrayLength() is < 1 or > 100 ||
                labels.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !ValidBackupLabel(x.GetString()!)) ||
                labels.EnumerateArray().Select(x => x.GetString()).Distinct(StringComparer.Ordinal).Count() != labels.GetArrayLength() ||
                !IsSha256(payload.GetProperty("planHash").GetString() ?? string.Empty) ||
                !IsSha256(payload.GetProperty("inventoryFingerprint").GetString() ?? string.Empty) ||
                !IsSha256(payload.GetProperty("authorizationHash").GetString() ?? string.Empty))
                throw BadRequest("Agent pgBackRest expiration binding is invalid.");
            var auth = payload.GetProperty("authorization");
            RequireExactObject(auth, "keyId", "keyVersion", "purpose", "bindingDigest", "issuedAt", "expiresAt", "signatureBase64");
            if (!IsSha256(auth.GetProperty("keyId").GetString() ?? string.Empty) ||
                !auth.GetProperty("keyVersion").TryGetInt32(out var keyVersion) || keyVersion <= 0 ||
                auth.GetProperty("purpose").GetString() != "retention-expiration" ||
                !IsSha256(auth.GetProperty("bindingDigest").GetString() ?? string.Empty) ||
                !auth.GetProperty("issuedAt").TryGetDateTimeOffset(out var issued) ||
                !auth.GetProperty("expiresAt").TryGetDateTimeOffset(out var expires) || expires <= issued ||
                !ValidText(auth.GetProperty("signatureBase64").GetString(), 1024))
                throw BadRequest("Agent pgBackRest expiration authorization is invalid.");
        }
    }

    internal static void ValidateQueueRequest(QueueBackupAgentJobRequest request)
    {
        if (request.AgentId == Guid.Empty || !Enum.IsDefined(request.Operation) ||
            !ValidText(request.IdempotencyKey, 255)) throw BadRequest("Agent job request is invalid.");
    }

    internal static void ValidateResult(
        BackupAgentJob job, BackupAgentInstance instance, NodeOperationStatus status,
        JsonElement? result, DateTimeOffset now)
    {
        if (status != NodeOperationStatus.Succeeded)
        {
            if (result is not null) throw BadRequest("Failed or cancelled jobs cannot submit a typed result.");
            return;
        }
        if (result is null)
            throw BadRequest("A successful agent job requires its typed result.");
        var raw = result.Value.GetRawText();
        var maximumResultBytes = job.Operation == BackupAgentOperation.DiscoverPostgresIdentity ? 65_536 : 8_388_608;
        if (Encoding.UTF8.GetByteCount(raw) > maximumResultBytes || result.Value.ValueKind != JsonValueKind.Object)
            throw BadRequest("Agent job result is invalid.");
        RejectDangerousFields(result.Value);
        if (job.Operation == BackupAgentOperation.CaptureWalCoverageProbe)
        {
            ValidateWalCoverageResult(job, instance, result.Value, now);
            return;
        }
        if (job.Operation == BackupAgentOperation.SnapshotValidateAndStartIsolated)
        {
            RequireExactObject(result.Value, "schemaVersion", "restoreRunId", "planHash", "targetAgentId",
                "agentInstanceId", "providerInstanceId", "valid", "targetIdentityHash", "pgDataLocationHash",
                "walLocationHash", "tablespaces", "evidenceCode");
            SnapshotAgentRestoreResultV1 snapshotResult;
            try { snapshotResult = result.Value.Deserialize<SnapshotAgentRestoreResultV1>(JsonOptions) ?? throw new JsonException(); }
            catch (JsonException) { throw BadRequest("Agent snapshot restore result is invalid."); }
            if (snapshotResult.SchemaVersion != 1 || !snapshotResult.Valid || snapshotResult.AgentInstanceId != instance.InstanceId ||
                !IsSha256(snapshotResult.PlanHash) || !IsSha256(snapshotResult.TargetIdentityHash) ||
                !IsSha256(snapshotResult.PgDataLocationHash) || !IsSha256(snapshotResult.WalLocationHash) ||
                snapshotResult.EvidenceCode != "SNAPSHOT_STORAGE_VALIDATED_AND_STARTED" || snapshotResult.Tablespaces.Count > 1024 ||
                snapshotResult.Tablespaces.GroupBy(x => x.Oid).Any(x => x.Count() != 1) ||
                snapshotResult.Tablespaces.Any(x => x.Oid == 0 || !IsSha256(x.LocationHash)))
                throw BadRequest("Agent snapshot restore result binding is invalid.");
            return;
        }
        if (job.Operation == BackupAgentOperation.RestoreDrillCleanup)
        {
            RequireExactObject(result.Value, "schemaVersion", "drillRunId", "restoreRunId", "planHash",
                "targetAgentId", "agentInstanceId", "serviceId", "dataDirectoryHash", "serviceStopped",
                "storageUnmounted", "dataReset", "evidenceCode", "observedAt");
            var cleanupResult = result.Value.Deserialize<RestoreDrillCleanupAgentResultV1>(JsonOptions)
                ?? throw BadRequest("Agent cleanup result is invalid.");
            using var cleanupPayloadDocument = JsonDocument.Parse(job.PayloadJson);
            var cleanupPayload = cleanupPayloadDocument.RootElement.Deserialize<RestoreDrillCleanupAgentPayloadV1>(JsonOptions)
                ?? throw BadRequest("Agent cleanup payload is invalid.");
            if (cleanupResult.SchemaVersion != 1 || cleanupResult.AgentInstanceId != instance.InstanceId ||
                cleanupResult.DataDirectoryHash != instance.DataDirectoryHash || !cleanupResult.ServiceStopped || !cleanupResult.DataReset ||
                cleanupResult.DrillRunId != cleanupPayload.DrillRunId || cleanupResult.RestoreRunId != cleanupPayload.RestoreRunId ||
                cleanupResult.PlanHash != cleanupPayload.PlanHash || cleanupResult.TargetAgentId != cleanupPayload.TargetAgentId ||
                cleanupResult.ServiceId != cleanupPayload.ServiceId ||
                cleanupPayload.UnmountSnapshotStorage && !cleanupResult.StorageUnmounted ||
                cleanupResult.EvidenceCode != "RESTORE_DRILL_TARGET_STOPPED_AND_RESET" ||
                cleanupResult.ObservedAt < job.IssuedAt.AddMinutes(-2) || cleanupResult.ObservedAt > now.AddMinutes(2))
                throw BadRequest("Agent cleanup result binding is invalid.");
            return;
        }
        if (IsPhysicalRestoreOperation(job.Operation))
        {
            ValidatePhysicalRestoreResult(job, instance, result.Value, now);
            return;
        }
        if (job.Operation != BackupAgentOperation.DiscoverPostgresIdentity)
        {
            ValidatePgBackRestResult(job, instance, result.Value, now);
            return;
        }
        RequireExactObject(result.Value, "schemaVersion", "instanceId", "dataDirectoryHash",
            "systemIdentifier", "timelineId", "postgresMajor", "isInRecovery", "serverPort",
            "tablespaces", "acceptingQueries", "observedAt", "replicationLagBytes");
        DiscoverPostgresIdentityResultV1 typed;
        try
        {
            typed = result.Value.Deserialize<DiscoverPostgresIdentityResultV1>(JsonOptions)
                ?? throw BadRequest("Agent identity result is invalid.");
        }
        catch (JsonException) { throw BadRequest("Agent identity result is invalid."); }
        if (typed.SchemaVersion != CurrentSchemaVersion ||
            !FixedEquals(typed.InstanceId, instance.InstanceId) ||
            !FixedEquals(typed.DataDirectoryHash, instance.DataDirectoryHash) ||
            !FixedEquals(typed.SystemIdentifier, instance.SystemIdentifier) ||
            typed.TimelineId != instance.TimelineId || typed.PostgresMajor != instance.PostgresMajor ||
            typed.ServerPort != instance.Port || !typed.AcceptingQueries ||
            typed.ReplicationLagBytes is < 0 || !typed.IsInRecovery && typed.ReplicationLagBytes is not null ||
            typed.ObservedAt < job.IssuedAt.AddMinutes(-5) || typed.ObservedAt > now.AddMinutes(5) ||
            typed.Tablespaces is null || typed.Tablespaces.Count > 1024 ||
            typed.Tablespaces.GroupBy(x => x.Oid).Any(x => x.Count() != 1))
            throw BadRequest("Agent identity result does not match its registered instance binding.");
        var tableElements = result.Value.GetProperty("tablespaces");
        if (tableElements.ValueKind != JsonValueKind.Array || tableElements.GetArrayLength() != typed.Tablespaces.Count)
            throw BadRequest("Agent identity tablespace result is invalid.");
        var tableIndex = 0;
        foreach (var space in typed.Tablespaces)
        {
            RequireExactObject(tableElements[tableIndex++], "oid", "name", "locationHash");
            if (!ValidText(space.Name, 255) || !IsSha256(space.LocationHash))
                throw BadRequest("Agent identity tablespace result is invalid.");
        }
        if (!ulong.TryParse(typed.SystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var systemIdentifier) || systemIdentifier == 0 ||
            !IsSha256(typed.DataDirectoryHash))
            throw BadRequest("Agent identity result is invalid.");
    }

    private static bool IsPhysicalRestoreOperation(BackupAgentOperation operation) => operation is
        BackupAgentOperation.StopPostgres or BackupAgentOperation.StopInstance or BackupAgentOperation.PgBackRestRestore or
        BackupAgentOperation.StartPostgresRecovery or BackupAgentOperation.PromoteOrResumeRecovery or
        BackupAgentOperation.PrepareDataDirectory or BackupAgentOperation.RestoreBackupSet or
        BackupAgentOperation.ConfigureRecovery or BackupAgentOperation.StartIsolated or
        BackupAgentOperation.ObserveRecoveryTarget or BackupAgentOperation.Promote or BackupAgentOperation.Resume;

    private static void ValidatePhysicalRestoreResult(BackupAgentJob job, BackupAgentInstance instance,
        JsonElement value, DateTimeOffset now)
    {
        RequireExactObject(value, "schemaVersion", "operation", "instanceId", "dataDirectoryHash", "planHash",
            "restoreRunId", "nodeId", "mutationCommitted", "recoveryRequired", "evidenceCode", "observedAt",
            "bindingDigest", "recoveryTargetName", "preRestoreSystemIdentifier", "preRestoreTimelineId",
            "preRestorePostgresMajor", "restoredSystemIdentifier",
            "restoredTimelineId", "restoredPostgresMajor", "targetReached", "paused", "systemIdentifier", "timelineId", "postgresMajor");
        if (!value.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 1 ||
            value.GetProperty("operation").GetString() != job.Operation.ToString() ||
            value.GetProperty("instanceId").GetString() != instance.InstanceId ||
            value.GetProperty("dataDirectoryHash").GetString() != instance.DataDirectoryHash ||
            !DateTimeOffset.TryParse(value.GetProperty("observedAt").GetString(), out var observed) ||
            observed < job.IssuedAt.AddMinutes(-2) || observed > now.AddMinutes(2) ||
            !IsSha256(value.GetProperty("bindingDigest").GetString() ?? string.Empty) ||
            !ValidRestorePointName(value.GetProperty("recoveryTargetName").GetString()) ||
            value.GetProperty("mutationCommitted").GetBoolean() == (job.Operation == BackupAgentOperation.ObserveRecoveryTarget) ||
            value.GetProperty("recoveryRequired").GetBoolean())
            throw BadRequest("Agent physical restore result binding is invalid.");
    }

    internal static void ValidateIdentityPayloadBinding(BackupAgentJob job, BackupAgentInstance instance)
    {
        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            ValidatePayload(job.Operation, job.PayloadSchemaVersion, document.RootElement);
            var instanceProperty = job.Operation is BackupAgentOperation.SnapshotValidateAndStartIsolated or BackupAgentOperation.RestoreDrillCleanup
                ? "agentInstanceId" : "instanceId";
            if (!FixedEquals(document.RootElement.GetProperty(instanceProperty).GetString()!, instance.InstanceId) ||
                job.Operation == BackupAgentOperation.DiscoverPostgresIdentity &&
                !FixedEquals(document.RootElement.GetProperty("expectedDataDirectoryHash").GetString()!, instance.DataDirectoryHash) ||
                job.Operation == BackupAgentOperation.SnapshotValidateAndStartIsolated &&
                !FixedEquals(document.RootElement.GetProperty("expectedTargetIdentityHash").GetString()!, instance.DataDirectoryHash) ||
                job.Operation == BackupAgentOperation.RestoreDrillCleanup &&
                !FixedEquals(document.RootElement.GetProperty("expectedDataDirectoryHash").GetString()!, instance.DataDirectoryHash))
                throw new JsonException();
        }
        catch (JsonException)
        {
            throw new BackupAgentProtocolException(StatusCodes.Status403Forbidden, "Agent job payload binding is invalid.");
        }
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static void ValidatePgBackRestResult(BackupAgentJob job, BackupAgentInstance instance,
        JsonElement result, DateTimeOffset now)
    {
        if (job.Operation is not (BackupAgentOperation.PgBackRestCheck or BackupAgentOperation.PgBackRestInfo or
            BackupAgentOperation.PgBackRestBackup or BackupAgentOperation.PgBackRestVerify or BackupAgentOperation.PgBackRestExpire))
            throw BadRequest("Agent job operation has no installed typed result schema.");
        RequireExactObject(result, "schemaVersion", "instanceId", "repositoryId", "stanza", "providerVersion",
            "encryptionEnabled", "operation", "healthy", "verified", "createdBackupLabel", "createdBackupType",
            "progressPercent", "inventory", "missingExpected", "unknownExternal", "observedAt");
        PgBackRestJobResultV1 typed;
        try { typed = result.Deserialize<PgBackRestJobResultV1>(JsonOptions) ?? throw new JsonException(); }
        catch (JsonException) { throw BadRequest("Agent pgBackRest result is invalid."); }
        using var payloadDocument = JsonDocument.Parse(job.PayloadJson);
        var payload = payloadDocument.RootElement;
        if (typed.SchemaVersion != 1 || !FixedEquals(typed.InstanceId, instance.InstanceId) ||
            !FixedEquals(typed.RepositoryId, payload.GetProperty("repositoryId").GetString()!) ||
            !FixedEquals(typed.Stanza, payload.GetProperty("stanza").GetString()!) ||
            typed.Operation != job.Operation.ToString() ||
            job.Operation != BackupAgentOperation.PgBackRestInfo && !typed.Healthy ||
            !Version.TryParse(typed.ProviderVersion, out var installed) ||
            payload.GetProperty("requiredEncryption").GetBoolean() && !typed.EncryptionEnabled ||
            typed.ObservedAt < job.IssuedAt.AddMinutes(-5) || typed.ObservedAt > now.AddMinutes(5) ||
            typed.Inventory is null || typed.Inventory.Count > 100_000 || typed.MissingExpected is null ||
            typed.UnknownExternal is null || typed.MissingExpected.Count > 10_000 || typed.UnknownExternal.Count > 100_000 ||
            typed.ProgressPercent is < 0 or > 100)
            throw BadRequest("Agent pgBackRest result does not match its immutable job binding.");
        var minimumText = payload.GetProperty("minimumProviderVersion");
        if (minimumText.ValueKind != JsonValueKind.Null &&
            (!Version.TryParse(minimumText.GetString(), out var minimum) || installed < minimum))
            throw BadRequest("Agent pgBackRest result does not meet the immutable provider minimum.");
        ValidateStringArray(result.GetProperty("missingExpected"), typed.MissingExpected, 10_000);
        ValidateStringArray(result.GetProperty("unknownExternal"), typed.UnknownExternal, 100_000);
        var inventory = result.GetProperty("inventory");
        if (inventory.ValueKind != JsonValueKind.Array || inventory.GetArrayLength() != typed.Inventory.Count ||
            typed.Inventory.Select(x => x.Label).Distinct(StringComparer.Ordinal).Count() != typed.Inventory.Count)
            throw BadRequest("Agent pgBackRest inventory result is invalid.");
        for (var i = 0; i < typed.Inventory.Count; i++)
        {
            var itemFields = inventory[i].TryGetProperty("priorBackupLabel", out _)
                ? new[] { "label", "type", "startedAtUnixSeconds", "stoppedAtUnixSeconds", "archiveStart", "archiveStop", "lsnStart", "lsnStop", "hasError", "priorBackupLabel" }
                : new[] { "label", "type", "startedAtUnixSeconds", "stoppedAtUnixSeconds", "archiveStart", "archiveStop", "lsnStart", "lsnStop", "hasError" };
            RequireExactObject(inventory[i], itemFields);
            var item = typed.Inventory[i];
            if (!ValidBackupLabel(item.Label) || item.Type is not ("full" or "diff" or "incr") ||
                item.StartedAtUnixSeconds <= 0 || item.StoppedAtUnixSeconds < item.StartedAtUnixSeconds || item.HasError ||
                (item.ArchiveStart is null) != (item.ArchiveStop is null) ||
                (item.LsnStart is null) != (item.LsnStop is null) ||
                item.ArchiveStart is not null && (!ValidWalSegment(item.ArchiveStart) || !ValidWalSegment(item.ArchiveStop!)) ||
                item.LsnStart is not null && (!ValidLsn(item.LsnStart) || !ValidLsn(item.LsnStop!)) ||
                item.PriorBackupLabel is not null && !ValidBackupLabel(item.PriorBackupLabel) ||
                item.Type == "full" && item.PriorBackupLabel is not null)
                throw BadRequest("Agent pgBackRest inventory result is invalid.");
        }
        var inventoryLabels = typed.Inventory.Select(x => x.Label).ToHashSet(StringComparer.Ordinal);
        var expectedLabels = job.Operation == BackupAgentOperation.PgBackRestVerify
            ? payload.GetProperty("expectedBackupLabels").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (!typed.MissingExpected.Order(StringComparer.Ordinal).SequenceEqual(
                expectedLabels.Except(inventoryLabels).Order(StringComparer.Ordinal), StringComparer.Ordinal) ||
            !typed.UnknownExternal.Order(StringComparer.Ordinal).SequenceEqual(
                inventoryLabels.Except(expectedLabels).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw BadRequest("Agent pgBackRest inventory reconciliation result is inconsistent.");
        if (job.Operation == BackupAgentOperation.PgBackRestBackup)
        {
            var expectedType = payload.GetProperty("backupType").GetString();
            if (!FixedEquals(instance.SystemIdentifier, payload.GetProperty("expectedSystemIdentifier").GetString()!) ||
                instance.TimelineId != payload.GetProperty("expectedTimelineId").GetInt32() ||
                instance.PostgresMajor != payload.GetProperty("expectedPostgresMajor").GetInt32() ||
                !ValidBackupLabel(typed.CreatedBackupLabel ?? string.Empty) || typed.CreatedBackupType != expectedType || typed.ProgressPercent != 100 ||
                !typed.Inventory.Any(x => x.Label == typed.CreatedBackupLabel && x.Type == expectedType))
                throw BadRequest("Agent pgBackRest backup result is not proven complete.");
        }
        else if (typed.CreatedBackupLabel is not null || typed.CreatedBackupType is not null || typed.ProgressPercent is not null)
            throw BadRequest("Agent pgBackRest result contains operation-inapplicable fields.");
        if (job.Operation == BackupAgentOperation.PgBackRestVerify && (!typed.Verified || typed.MissingExpected.Count != 0))
            throw BadRequest("Agent pgBackRest verification did not reconcile the expected inventory.");
        if (job.Operation == BackupAgentOperation.PgBackRestExpire)
        {
            var expired = payload.GetProperty("exactBackupSetIds").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
            if (!typed.Verified || typed.Inventory.Any(x => expired.Contains(x.Label)))
                throw BadRequest("Agent pgBackRest expiration readback is incomplete.");
        }
        if (job.Operation is not (BackupAgentOperation.PgBackRestVerify or BackupAgentOperation.PgBackRestExpire) && typed.Verified)
            throw BadRequest("Agent pgBackRest result contains operation-inapplicable verification state.");
    }

    private static void ValidateWalCoverageResult(BackupAgentJob job, BackupAgentInstance instance,
        JsonElement result, DateTimeOffset now)
    {
        RequireExactObject(result, "schemaVersion", "instanceId", "repositoryId", "stanza", "backupRunNodeId",
            "coordinatorRestorePointLsn",
            "probeLsn", "probeSegment", "timelineId", "systemIdentifier", "postgresMajor", "switchRequested",
            "switchLsn", "archiveMin", "archiveMax", "coveredAt", "attempts", "coverageProven",
            "intervalStartSegment", "intervalStopSegment", "intervalSegmentCount", "intervalEvidenceSha256", "archiveId");
        CaptureWalCoverageProbeResultV1 typed;
        try { typed = result.Deserialize<CaptureWalCoverageProbeResultV1>(JsonOptions) ?? throw new JsonException(); }
        catch (JsonException) { throw BadRequest("Agent WAL coverage result is invalid."); }
        using var document = JsonDocument.Parse(job.PayloadJson);
        var payload = document.RootElement;
        var requiredProbe = payload.TryGetProperty("requiredProbeLsn", out var requiredProbeElement)
            ? requiredProbeElement.GetString()?.ToUpperInvariant() : null;
        var requiredSegment = payload.TryGetProperty("requiredArchiveSegment", out var requiredSegmentElement)
            ? requiredSegmentElement.GetString()?.ToUpperInvariant() : null;
        if (typed.SchemaVersion != 1 || !FixedEquals(typed.InstanceId, instance.InstanceId) ||
            !FixedEquals(typed.RepositoryId, payload.GetProperty("repositoryId").GetString()!) ||
            !FixedEquals(typed.Stanza, payload.GetProperty("stanza").GetString()!) ||
            typed.BackupRunNodeId != payload.GetProperty("backupRunNodeId").GetInt64() ||
            !FixedEquals(typed.CoordinatorRestorePointLsn,
                payload.GetProperty("coordinatorRestorePointLsn").GetString()!.ToUpperInvariant()) ||
            !ValidLsn(typed.CoordinatorRestorePointLsn) ||
            !FixedEquals(payload.GetProperty("expectedSystemIdentifier").GetString()!, instance.SystemIdentifier) ||
            payload.GetProperty("expectedTimelineId").GetInt32() != instance.TimelineId ||
            payload.GetProperty("expectedPostgresMajor").GetInt32() != instance.PostgresMajor ||
            !FixedEquals(typed.SystemIdentifier, instance.SystemIdentifier) || typed.TimelineId != instance.TimelineId ||
            typed.PostgresMajor != instance.PostgresMajor || !ValidLsn(typed.ProbeLsn) ||
            requiredProbe is not null && (!FixedEquals(typed.ProbeLsn, requiredProbe) ||
                !FixedEquals(typed.ProbeSegment, requiredSegment!)) ||
            !typed.CoverageProven && requiredProbe is null ||
            !ValidWalSegment(typed.ProbeSegment) || !ValidWalSegment(typed.ArchiveMin) || !ValidWalSegment(typed.ArchiveMax) ||
            !int.TryParse(typed.ProbeSegment[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var segmentTimeline) ||
            segmentTimeline != typed.TimelineId ||
            string.CompareOrdinal(typed.ArchiveMin, typed.ProbeSegment) > 0 ||
            string.CompareOrdinal(typed.ProbeSegment, typed.ArchiveMax) > 0 ||
            typed.SwitchRequested && !payload.GetProperty("allowForceWalSwitch").GetBoolean() ||
            typed.SwitchRequested != (typed.SwitchLsn is not null) || typed.SwitchLsn is not null && !ValidLsn(typed.SwitchLsn) ||
            typed.CoveredAt < job.IssuedAt.AddMinutes(-5) || typed.CoveredAt > now.AddMinutes(5) ||
            typed.Attempts is < 1 or > 100_000)
            throw BadRequest("Agent WAL coverage result does not match its immutable binding.");
        if (typed.CoverageProven && (typed.IntervalSegmentCount is < 1 or > 100 ||
            !ValidWalSegment(typed.IntervalStartSegment ?? "") || !ValidWalSegment(typed.IntervalStopSegment ?? "") ||
            !IsSha256(typed.IntervalEvidenceSha256 ?? "") || !ValidText(typed.ArchiveId, 64)))
            throw BadRequest("Agent WAL interval evidence is invalid.");
    }

    private static void ValidateStringArray(JsonElement element, IReadOnlyList<string> values, int maximum)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != values.Count || values.Count > maximum ||
            values.Distinct(StringComparer.Ordinal).Count() != values.Count || values.Any(x => !ValidBackupLabel(x)))
            throw BadRequest("Agent pgBackRest inventory reconciliation result is invalid.");
    }

    private static async Task RequireWalRepositoryBindingAsync(ControlDbContext db, BackupRunNode node,
        string repositoryId, string stanza, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(node.ProviderBackupSetId) ||
            !FixedEquals(node.ProviderStanza ?? string.Empty, stanza))
            throw new BackupAgentProtocolException(StatusCodes.Status409Conflict,
                "WAL coverage repository is not bound to the physical backup run node.");
        var run = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == node.BackupRunId, ct);
        NodeBackupSet[] sets = run is null ? [] : await db.NodeBackupSets.AsNoTracking().Where(x =>
            x.ClusterId == run.ClusterId && x.CitusGroupId == node.CitusGroupId &&
            x.ProviderBackupSetId == node.ProviderBackupSetId).ToArrayAsync(ct);
        var matched = run is not null && sets.Any(set =>
            WalRepositoryBindingMatches(node, run, set, repositoryId, stanza));
        if (!matched)
            throw new BackupAgentProtocolException(StatusCodes.Status409Conflict,
                "WAL coverage repository does not match the immutable physical backup set.");
    }

    internal static bool WalRepositoryBindingMatches(BackupRunNode node, BackupRun run, NodeBackupSet set,
        string repositoryId, string stanza) =>
        node.BackupRunId == run.Id && run.ClusterId == set.ClusterId &&
        node.CitusGroupId == set.CitusGroupId && set.Provider == "PgBackRest" &&
        node.ProviderBackupSetId == set.ProviderBackupSetId && node.ProviderStanza == set.ProviderStanza &&
        set.ProviderRepositoryId == repositoryId && set.ProviderStanza == stanza &&
        node.SystemIdentifier == set.SystemIdentifier && node.TimelineId == set.TimelineId &&
        node.PostgresMajor == set.PostgresMajor && set.IsCurrentlyAvailable;

    private static bool ValidPgBackRestName(string value, int maximum) => value.Length <= maximum &&
        value.All(x => char.IsLetterOrDigit(x) || x is '.' or '_' or '-');
    private static bool ValidBackupLabel(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[0-9]{8}-[0-9]{6}F(?:_[0-9]{8}-[0-9]{6}[DI])?\\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool ValidWalSegment(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[0-9A-F]{24}\\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool ValidLsn(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[0-9A-F]+/[0-9A-F]+\\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool ValidRestorePointName(string? value) => value is { Length: > 0 and <= 63 } &&
        Encoding.UTF8.GetByteCount(value) <= 63 && value.All(x => x is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static void RequireExactObject(JsonElement value, params string[] properties)
    {
        if (value.ValueKind != JsonValueKind.Object) throw BadRequest("Agent job payload is invalid.");
        var actual = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != properties.Length || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length ||
            actual.Except(properties, StringComparer.Ordinal).Any() || properties.Except(actual, StringComparer.Ordinal).Any())
            throw BadRequest("Agent job payload contains unknown fields.");
        RejectDangerousFields(value);
    }

    private static void RejectDangerousFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name is "command" or "shell" or "arguments" or "executable" or "workingDirectory")
                    throw BadRequest("Arbitrary process fields are forbidden.");
                RejectDangerousFields(property.Value);
            }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray()) RejectDangerousFields(child);
    }

    private static void RejectUnknown(Dictionary<string, JsonElement>? fields)
    {
        if (fields?.Count > 0) throw BadRequest("Request contains unknown fields.");
    }

    private async Task MaybeCleanupExpiredNonces(ControlDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var nowTimestamp = now.ToUnixTimeSeconds();
        var observed = Interlocked.Read(ref _nextNonceCleanupTimestamp);
        if (observed > nowTimestamp || Interlocked.CompareExchange(ref _nextNonceCleanupTimestamp, nowTimestamp + 300, observed) != observed)
            return;
        long[] expiredIds;
        if (db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            var bounded = await db.BackupAgentRequestNonces.AsNoTracking().OrderBy(x => x.Id)
                .Select(x => new { x.Id, x.ExpiresAt }).Take(500).ToArrayAsync(ct);
            expiredIds = bounded.Where(x => x.ExpiresAt < now).Select(x => x.Id).ToArray();
        }
        else
        {
            expiredIds = await db.BackupAgentRequestNonces.AsNoTracking()
                .Where(x => x.ExpiresAt < now).OrderBy(x => x.Id).Select(x => x.Id).Take(500).ToArrayAsync(ct);
        }
        if (expiredIds.Length > 0)
            await db.BackupAgentRequestNonces.Where(x => expiredIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
    }

    private static bool ValidText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && value == value.Trim();

    private static string? SanitizeError(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var safe = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safe.Length <= 2000 ? safe : safe[..2000];
    }

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static bool FixedEquals(string left, string right) => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));
    private static BackupAgentProtocolException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);
}

internal static class BackupAgentProtocolRules
{
    public static bool CanExecute(string capabilitiesJson, BackupAgentOperation operation) =>
        AllowedOperations(capabilitiesJson).Contains(operation);

    public static BackupAgentOperation[] AllowedOperations(string capabilitiesJson)
    {
        BackupAgentCapability[] capabilities;
        try
        {
            capabilities = JsonSerializer.Deserialize<BackupAgentCapability[]>(capabilitiesJson) ?? [];
        }
        catch (JsonException) { return []; }
        var set = capabilities.Where(Enum.IsDefined).ToHashSet();
        var operations = new List<BackupAgentOperation>();
        if (set.Contains(BackupAgentCapability.PostgreSqlIdentityRead))
            operations.Add(BackupAgentOperation.DiscoverPostgresIdentity);
        if (set.Contains(BackupAgentCapability.PgBackRestRead))
        {
            operations.Add(BackupAgentOperation.PgBackRestCheck);
            operations.Add(BackupAgentOperation.PgBackRestInfo);
            operations.Add(BackupAgentOperation.PgBackRestVerify);
        }
        if (set.Contains(BackupAgentCapability.PgBackRestBackup))
            operations.Add(BackupAgentOperation.PgBackRestBackup);
        if (set.Contains(BackupAgentCapability.WalCoverageRead))
            operations.Add(BackupAgentOperation.CaptureWalCoverageProbe);
        if (set.Contains(BackupAgentCapability.StorageSnapshot))
            operations.Add(BackupAgentOperation.SnapshotValidateAndStartIsolated);
        if (set.Contains(BackupAgentCapability.RestoreDrillCleanup))
            operations.Add(BackupAgentOperation.RestoreDrillCleanup);
        if (set.Contains(BackupAgentCapability.PgBackRestExpire))
            operations.Add(BackupAgentOperation.PgBackRestExpire);
        return operations.ToArray();
    }

    public static bool IsRequestTimeAcceptable(DateTimeOffset requestedAt, DateTimeOffset now) =>
        requestedAt >= now.AddMinutes(-5) && requestedAt <= now.AddMinutes(5);

    public static bool IsCertificateAuthorized(BackupAgentCertificate? row, Guid agentId, string presentedThumbprint,
        X509Certificate2 presented, DateTimeOffset now)
    {
        if (row is null || !BackupAgentProtocolService.FixedEquals(row.Thumbprint, presentedThumbprint) ||
            row.AgentId != agentId || row.Agent?.IsRevoked != false || row.RevokedAt is not null ||
            row.NotBefore > now || row.ExpiresAt <= now ||
            new DateTimeOffset(presented.NotBefore.ToUniversalTime()) > now ||
            new DateTimeOffset(presented.NotAfter.ToUniversalTime()) <= now)
            return false;
        return ConfiguredBackupAgentCertificateIssuer.TryReadBinding(presented,
                   ConfiguredBackupAgentCertificateIssuer.AgentIdExtensionOid, out var encodedAgentId) &&
               Guid.TryParse(encodedAgentId, out var boundAgentId) && boundAgentId == agentId &&
               ConfiguredBackupAgentCertificateIssuer.TryReadBinding(presented,
                   ConfiguredBackupAgentCertificateIssuer.HostIdExtensionOid, out var boundHostId) &&
               BackupAgentProtocolService.FixedEquals(
                   Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(boundHostId))),
                   Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Agent.HostId))));
    }

    public static bool IsAcquirable(BackupAgentJob job, Guid agentId, long instanceId, DateTimeOffset now) =>
        job.AgentId == agentId && job.ExpiresAt > now &&
        (job.AgentInstanceId is null || job.AgentInstanceId == instanceId) &&
        (job.Status == NodeOperationStatus.Pending ||
         (job.Status is NodeOperationStatus.Leased or NodeOperationStatus.Running && job.LeaseExpiresAt <= now));
}
