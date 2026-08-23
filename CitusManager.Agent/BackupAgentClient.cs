using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CitusManager.Agent;

public sealed class BackupAgentClientOptions
{
    public required Uri ManagerUri { get; init; }
    public required string HostId { get; init; }
    public required string HostIdentity { get; init; }
    public required string AgentVersion { get; init; }
    public required string StatePath { get; init; }
    public required string CertificatePfxPath { get; init; }
    public required string CertificatePasswordEnvironmentVariable { get; init; }
    public string? EnrollmentTokenPath { get; init; }
    public int LongPollSeconds { get; init; } = 25;
    public int IdleDelaySeconds { get; init; } = 2;
    public required IReadOnlyList<AgentPostgresInstance> Instances { get; init; }
    public AgentProcessSafetyOptions? ProcessSafety { get; init; }
}

public sealed class BackupAgentClient
{
    internal static readonly TimeSpan JobHeartbeatInterval = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly BackupAgentClientOptions _options;
    private readonly TimeProvider _time;
    private readonly AgentDurableIdempotencyStore _receipts;

    public BackupAgentClient(BackupAgentClientOptions options, TimeProvider? timeProvider = null)
    {
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
        ValidateOptions(options);
        _receipts = new(options.StatePath + ".receipts");
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var state = await EnsureEnrollmentAsync(cancellationToken);
        using (var enrolledCertificate = LoadClientCertificate()) ValidateCertificateState(state, enrolledCertificate);
        while (!cancellationToken.IsCancellationRequested)
        {
            state = await RenewIfNeededAsync(state, cancellationToken);
            using var certificate = LoadClientCertificate();
            ValidateCertificateState(state, certificate);
            using var client = CreateClient(certificate);
            foreach (var instance in _options.Instances)
                await RegisterAsync(client, state.AgentId, instance, cancellationToken);
            var polls = _options.Instances.Select(instance => PollOnceAsync(client, state.AgentId, instance, cancellationToken));
            await Task.WhenAll(polls);
            await Task.Delay(TimeSpan.FromSeconds(_options.IdleDelaySeconds), cancellationToken);
        }
    }

    private async Task<ClientState> EnsureEnrollmentAsync(CancellationToken ct)
    {
        if (File.Exists(_options.StatePath) && File.Exists(_options.CertificatePfxPath))
        {
            var existing = await ReadStateAsync(ct);
            await _receipts.ValidateAsync(ct);
            using (var certificate = LoadClientCertificate()) ValidateCertificateState(existing, certificate);
            DeleteEnrollmentTokenIfPresent();
            return existing;
        }
        if (string.IsNullOrWhiteSpace(_options.EnrollmentTokenPath) || !Path.IsPathFullyQualified(_options.EnrollmentTokenPath) ||
            !File.Exists(_options.EnrollmentTokenPath))
            throw new AgentJobValidationException("Agent enrollment token is unavailable.");
        await _receipts.InitializeAsync(ct);
        var token = (await File.ReadAllTextAsync(_options.EnrollmentTokenPath, ct)).Trim();
        if (token.Length is < 16 or > 512) throw new AgentJobValidationException("Agent enrollment token is invalid.");
        using var key = RSA.Create(3072);
        var csr = CreateCsr(key);
        using var client = CreateClient(null);
        var response = await PostAsync<EnrollResponse>(client, "api/backup-agents/enroll", new
        {
            hostId = _options.HostId,
            hostIdentity = _options.HostIdentity,
            agentVersion = _options.AgentVersion,
            operatingSystem = Environment.OSVersion.Platform.ToString(),
            capabilities = Capabilities(_options.ProcessSafety),
            certificateSigningRequestPem = csr,
            enrollmentToken = token
        }, ct);
        SaveCertificate(response.CertificatePem, key);
        var state = new ClientState(response.AgentId, response.CertificateThumbprint, response.ExpiresAt);
        await WriteStateAsync(state, ct);
        using (var certificate = LoadClientCertificate()) ValidateCertificateState(state, certificate);
        DeleteEnrollmentTokenIfPresent();
        return state;
    }

    private async Task<ClientState> RenewIfNeededAsync(ClientState state, CancellationToken ct)
    {
        if (state.ExpiresAt > _time.GetUtcNow().AddDays(7)) return state;
        using var oldCertificate = LoadClientCertificate();
        using var key = RSA.Create(3072);
        using var client = CreateClient(oldCertificate);
        var response = await PostAsync<EnrollResponse>(client,
            $"api/backup-agents/{state.AgentId:D}/certificates/renew", new
            {
                certificateSigningRequestPem = CreateCsr(key),
                requestNonce = Nonce(),
                requestedAt = _time.GetUtcNow()
            }, ct);
        SaveCertificate(response.CertificatePem, key);
        var renewed = new ClientState(response.AgentId, response.CertificateThumbprint, response.ExpiresAt);
        await WriteStateAsync(renewed, ct);
        return renewed;
    }

    private async Task RegisterAsync(HttpClient client, Guid agentId, AgentPostgresInstance instance, CancellationToken ct)
    {
        var observed = await new NpgsqlPostgresIdentityProbe().ReadAsync(instance, ct);
        await PutAsync(client, $"api/backup-agents/{agentId:D}/instances", new
        {
            instanceId = instance.InstanceId,
            port = observed.ServerPort,
            dataDirectoryHash = PostgresIdentityJobHandler.HashPath(observed.DataDirectory),
            systemIdentifier = observed.SystemIdentifier,
            postgresMajor = observed.PostgresMajor,
            timelineId = observed.TimelineId,
            capabilities = Capabilities(_options.ProcessSafety),
            requestNonce = Nonce(),
            requestedAt = _time.GetUtcNow()
        }, ct);
    }

    private async Task PollOnceAsync(HttpClient client, Guid agentId, AgentPostgresInstance instance, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync($"api/backup-agents/{agentId:D}/jobs/acquire", new
        {
            instanceId = instance.InstanceId,
            requestNonce = Nonce(),
            requestedAt = _time.GetUtcNow(),
            waitSeconds = _options.LongPollSeconds
        }, JsonOptions, ct);
        await EnsureSuccess(response);
        if (response.StatusCode == HttpStatusCode.NoContent) return;
        var job = await response.Content.ReadFromJsonAsync<AgentJobEnvelopeV1>(JsonOptions, ct)
            ?? throw new AgentJobValidationException("Manager returned an invalid agent job.");
        await ExecuteAsync(client, agentId, instance, job, ct);
    }

    private async Task ExecuteAsync(HttpClient client, Guid agentId, AgentPostgresInstance instance,
        AgentJobEnvelopeV1 job, CancellationToken ct)
    {
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? leaseFailure = null;
        Task heartbeats = Task.CompletedTask;
        try
        {
            await SendHeartbeatAsync(client, agentId, instance.InstanceId, job, ct);
            heartbeats = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(JobHeartbeatInterval, _time, lease.Token);
                        await SendHeartbeatAsync(client, agentId, instance.InstanceId, job, lease.Token);
                    }
                }
                catch (OperationCanceledException) when (lease.IsCancellationRequested) { }
                catch (Exception exception)
                {
                    leaseFailure = exception;
                    lease.Cancel();
                }
            }, CancellationToken.None);
            object result;
            if (string.Equals(job.Operation, "DiscoverPostgresIdentity", StringComparison.Ordinal))
            {
                var handler = new PostgresIdentityJobHandler(new()
                {
                    AgentId = agentId,
                    DurableStorePath = _options.StatePath + ".receipts",
                    Instances = _options.Instances
                }, new NpgsqlPostgresIdentityProbe(), _time, _receipts);
                result = await handler.HandleAsync(agentId, instance.InstanceId, job, lease.Token);
            }
            else if (job.Operation is "PgBackRestCheck" or "PgBackRestInfo" or "PgBackRestBackup" or "PgBackRestVerify" or "PgBackRestExpire" &&
                     _options.ProcessSafety is not null)
            {
                var handler = new PgBackRestJobHandler(agentId, new SafeAgentProcessRunner(_options.ProcessSafety),
                    _options.ProcessSafety, _receipts, _time);
                result = await handler.HandleAsync(agentId, instance.InstanceId, job, lease.Token);
            }
            else if (job.Operation == "CaptureWalCoverageProbe" && _options.ProcessSafety is not null)
            {
                var handler = new WalCoverageProbeJobHandler(agentId, _options.Instances,
                    new SafeAgentProcessRunner(_options.ProcessSafety), _options.ProcessSafety, _receipts, _time);
                result = await handler.HandleAsync(agentId, instance.InstanceId, job, lease.Token);
            }
            else if (Enum.TryParse<PhysicalRestoreAgentOperation>(job.Operation, false, out _) &&
                     _options.ProcessSafety is not null)
            {
                var runner = new SafeAgentProcessRunner(_options.ProcessSafety);
                var handler = new PhysicalRestoreJobHandler(agentId, _options.ProcessSafety, _receipts,
                    new PhysicalRestoreMutationExecutor(runner), _time);
                result = await handler.HandleAsync(agentId, instance.InstanceId, job, lease.Token);
            }
            else if (job.Operation == "SnapshotValidateAndStartIsolated" && _options.ProcessSafety is not null)
            {
                var runner = new SafeAgentProcessRunner(_options.ProcessSafety);
                var handler = new SnapshotRestoreJobHandler(agentId, _options.ProcessSafety, _receipts,
                    new SnapshotRestoreHostExecutor(runner));
                result = await handler.HandleAsync(agentId, instance.InstanceId, job, lease.Token);
            }
            else if (job.Operation == "RestoreDrillCleanup" && _options.ProcessSafety is not null)
            {
                var handler = new RestoreDrillCleanupJobHandler(agentId, _options.ProcessSafety, _receipts,
                    new RestoreDrillCleanupHostExecutor(new SafeAgentProcessRunner(_options.ProcessSafety)), _time);
                result = await handler.HandleAsync(agentId, instance.InstanceId, job, lease.Token);
            }
            else throw new AgentJobValidationException("Agent operation is not installed.");
            lease.Cancel();
            await heartbeats;
            if (leaseFailure is not null)
                throw new AgentJobValidationException("Agent job lease was lost during execution.");
            await CompleteAsync(client, agentId, instance.InstanceId, job, "Succeeded", result, null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // Provider details, local paths and credentials never cross the host boundary.
            await CompleteAsync(client, agentId, instance.InstanceId, job, "Failed", null,
                exception is PhysicalRestoreRecoveryRequiredException ? "RecoveryRequired" :
                job.Operation == "SnapshotValidateAndStartIsolated" ? "Agent snapshot restore operation failed." :
                Enum.TryParse<PhysicalRestoreAgentOperation>(job.Operation, false, out _) ? "Agent physical restore operation failed." :
                job.Operation.StartsWith("PgBackRest", StringComparison.Ordinal) || job.Operation == "CaptureWalCoverageProbe"
                    ? "Agent pgBackRest operation failed." : "Agent PostgreSQL identity discovery failed.", ct);
        }
        finally
        {
            lease.Cancel();
            try { await heartbeats; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task SendHeartbeatAsync(HttpClient client, Guid agentId, string instanceId,
        AgentJobEnvelopeV1 job, CancellationToken ct) =>
        await PostNoContentAsync(client, $"api/backup-agents/{agentId:D}/jobs/{job.JobId:D}/heartbeat", new
        {
            instanceId,
            requestNonce = Nonce(),
            jobNonce = job.Nonce,
            requestedAt = _time.GetUtcNow(),
            processedBytes = 0,
            totalBytes = (long?)null
        }, ct);

    private async Task CompleteAsync(HttpClient client, Guid agentId, string instanceId, AgentJobEnvelopeV1 job,
        string status, object? result, string? safeError, CancellationToken ct) =>
        await PostNoContentAsync(client, $"api/backup-agents/{agentId:D}/jobs/{job.JobId:D}/result", new
        {
            instanceId,
            requestNonce = Nonce(),
            jobNonce = job.Nonce,
            requestedAt = _time.GetUtcNow(),
            status,
            result,
            safeError
        }, ct);

    private HttpClient CreateClient(X509Certificate2? certificate)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (certificate is not null) handler.ClientCertificates.Add(certificate);
        // No permissive validation callback: platform chain and hostname verification fail closed.
        return new HttpClient(handler) { BaseAddress = _options.ManagerUri, Timeout = TimeSpan.FromSeconds(_options.LongPollSeconds + 30) };
    }

    private X509Certificate2 LoadClientCertificate() => X509CertificateLoader.LoadPkcs12FromFile(
        _options.CertificatePfxPath, CertificatePassword(), X509KeyStorageFlags.EphemeralKeySet);

    private static void ValidateCertificateState(ClientState state, X509Certificate2 certificate)
    {
        var thumbprint = string.Concat(certificate.Thumbprint.Where(Uri.IsHexDigit)).ToUpperInvariant();
        if (!certificate.HasPrivateKey || !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(thumbprint),
                System.Text.Encoding.ASCII.GetBytes(state.CertificateThumbprint)) ||
            Math.Abs((new DateTimeOffset(certificate.NotAfter.ToUniversalTime()) - state.ExpiresAt).TotalMinutes) > 1)
            throw new AgentJobValidationException("Agent certificate state binding is invalid.");
    }

    private void SaveCertificate(string certificatePem, RSA key)
    {
        using var certificate = X509Certificate2.CreateFromPem(certificatePem, key.ExportPkcs8PrivateKeyPem());
        var bytes = certificate.Export(X509ContentType.Pfx, CertificatePassword());
        AtomicWrite(_options.CertificatePfxPath, bytes);
        CryptographicOperations.ZeroMemory(bytes);
    }

    private async Task<ClientState> ReadStateAsync(CancellationToken ct)
    {
        try
        {
            var state = JsonSerializer.Deserialize<ClientState>(await File.ReadAllBytesAsync(_options.StatePath, ct), JsonOptions);
            if (state is null || state.AgentId == Guid.Empty) throw new JsonException();
            return state;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        { throw new AgentJobValidationException("Agent local state is unavailable or invalid."); }
    }

    private Task WriteStateAsync(ClientState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AtomicWrite(_options.StatePath, JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions));
        return Task.CompletedTask;
    }

    private static string CreateCsr(RSA key)
    {
        var request = new CertificateRequest("CN=citus-manager-backup-agent", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSigningRequestPem();
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object value, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(path, value, JsonOptions, ct);
        await EnsureSuccess(response);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
            ?? throw new AgentJobValidationException("Manager returned an invalid response.");
    }
    private static async Task PutAsync(HttpClient client, string path, object value, CancellationToken ct)
    {
        using var response = await client.PutAsJsonAsync(path, value, JsonOptions, ct);
        await EnsureSuccess(response);
    }
    private static async Task PostNoContentAsync(HttpClient client, string path, object value, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(path, value, JsonOptions, ct);
        await EnsureSuccess(response);
    }
    private static Task EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return Task.CompletedTask;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AgentJobValidationException("Agent authorization was rejected.");
        throw new AgentJobValidationException($"Manager request failed with HTTP {(int)response.StatusCode}.");
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temporary = full + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temporary, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, full, true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private string CertificatePassword()
    {
        var value = Environment.GetEnvironmentVariable(_options.CertificatePasswordEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(value) || value.Length < 16)
            throw new AgentJobValidationException("Agent certificate password is unavailable.");
        return value;
    }
    private void DeleteEnrollmentTokenIfPresent()
    {
        if (string.IsNullOrWhiteSpace(_options.EnrollmentTokenPath)) return;
        try
        {
            var path = Path.GetFullPath(_options.EnrollmentTokenPath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new AgentJobValidationException("Used agent enrollment token could not be removed."); }
    }
    private static string Nonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private static void ValidateOptions(BackupAgentClientOptions options)
    {
        if (!options.ManagerUri.IsAbsoluteUri || options.ManagerUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(options.ManagerUri.UserInfo) || options.ManagerUri.Fragment.Length != 0 ||
            options.ManagerUri.Query.Length != 0 || options.ManagerUri.AbsolutePath != "/" || !SafeName(options.HostId, 255) ||
            string.IsNullOrWhiteSpace(options.HostIdentity) || options.HostIdentity.Length > 1024 ||
            !SafeName(options.AgentVersion, 64) || !Path.IsPathFullyQualified(options.StatePath) ||
            !Path.IsPathFullyQualified(options.CertificatePfxPath) || !SafeName(options.CertificatePasswordEnvironmentVariable, 128) ||
            options.LongPollSeconds is < 10 or > 30 || options.IdleDelaySeconds is < 1 or > 60 || options.Instances.Count is 0 or > 128)
            throw new AgentJobValidationException("Agent client configuration is invalid.");
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var reservedPaths = new[]
        {
            Path.GetFullPath(options.StatePath), Path.GetFullPath(options.CertificatePfxPath),
            Path.GetFullPath(options.StatePath + ".receipts"), Path.GetFullPath(options.StatePath + ".receipts.key"),
            Path.GetFullPath(options.StatePath + ".receipts.initialized")
        };
        if (reservedPaths.Distinct(comparison).Count() != reservedPaths.Length ||
            options.EnrollmentTokenPath is { Length: > 0 } tokenPath &&
            (!Path.IsPathFullyQualified(tokenPath) || reservedPaths.Contains(Path.GetFullPath(tokenPath), comparison)))
            throw new AgentJobValidationException("Agent local credential paths must be distinct and absolute.");
        AgentAllowlistRules.ValidateNames(options.Instances.Select(x => x.InstanceId).ToArray(), "instance");
        if (options.ProcessSafety is not null)
        {
            _ = new SafeAgentProcessRunner(options.ProcessSafety);
            if (options.ProcessSafety.AllowedInstanceIds.Except(options.Instances.Select(x => x.InstanceId), StringComparer.Ordinal).Any())
                throw new AgentJobValidationException("Agent process instance allowlist is invalid.");
        }
    }
    internal static string[] Capabilities(AgentProcessSafetyOptions? options)
    {
        var result = new List<string> { "PostgreSqlIdentityRead" };
        if (options?.AllowPgBackRestRead == true) result.Add("PgBackRestRead");
        if (options?.AllowPgBackRestBackup == true) result.Add("PgBackRestBackup");
        if (options?.AllowWalCoverageRead == true) result.Add("WalCoverageRead");
        if (options?.AllowWalSwitch == true) result.Add("WalSwitch");
        if (options?.AllowSnapshotRestore == true) result.Add("StorageSnapshot");
        if (options?.AllowRestoreDrillCleanup == true) result.Add("RestoreDrillCleanup");
        if (options?.AllowPgBackRestExpire == true) result.Add("PgBackRestExpire");
        if (options?.AllowPhysicalStop == true) result.Add("PhysicalRestoreStop");
        if (options?.AllowPhysicalPrepare == true) result.Add("PhysicalRestorePrepare");
        if (options?.AllowPhysicalRestore == true) result.Add("PhysicalRestoreExecute");
        if (options?.AllowPhysicalConfigureRecovery == true) result.Add("PhysicalRestoreConfigureRecovery");
        if (options?.AllowPhysicalStartIsolated == true) result.Add("PhysicalRestoreStartIsolated");
        if (options?.AllowPhysicalObserve == true) result.Add("PhysicalRestoreObserve");
        if (options?.AllowPhysicalPromoteResume == true) result.Add("PhysicalRestorePromoteResume");
        return result.ToArray();
    }
    private static bool SafeName(string? value, int length) => !string.IsNullOrWhiteSpace(value) && value.Length <= length &&
        value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    private sealed record EnrollResponse(Guid AgentId, string CertificatePem, string CertificateThumbprint,
        DateTimeOffset ExpiresAt, int ProtocolSchemaVersion);
    private sealed record ClientState(Guid AgentId, string CertificateThumbprint, DateTimeOffset ExpiresAt);
}
