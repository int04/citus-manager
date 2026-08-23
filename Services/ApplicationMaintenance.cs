using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CitusManager.Domain;
using CitusManager.Data;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed class ApplicationMaintenanceOptions
{
    public const string SectionName = "Backup:Maintenance";
    public bool Enabled { get; set; }
    public string ProviderId { get; set; } = "configured-webhook";
    public string Endpoint { get; set; } = string.Empty;
    public string[] AllowedHosts { get; set; } = [];
    public string? BearerToken { get; set; }
    public int EnterTimeoutSeconds { get; set; } = 30;
    public int ExitTimeoutSeconds { get; set; } = 30;
}

public sealed record ApplicationMaintenanceRequest(Guid RunId, Guid ClusterId, string ProviderId);
public sealed record ApplicationMaintenanceLease(string ProviderId, string LeaseId, string EvidenceId, DateTimeOffset EnteredAt);
public sealed record ApplicationMaintenanceWebhookRequest(string Action, Guid RunId, Guid ClusterId, string? LeaseId);
public sealed record ApplicationMaintenanceWebhookResponse(bool Accepted, string? LeaseId, string? EvidenceId);
public sealed record ApplicationMaintenanceRunState(
    string ProviderId, string LeaseId, string EvidenceId, DateTimeOffset EnteredAt,
    DateTimeOffset? ReleasedAt = null, int ReleaseAttemptCount = 0, string? SafeReleaseError = null);

public interface IApplicationMaintenanceProvider
{
    bool IsConfigured { get; }
    string ProviderId { get; }
    Task<ApplicationMaintenanceLease> EnterAsync(ApplicationMaintenanceRequest request, CancellationToken cancellationToken);
    Task ExitAsync(ApplicationMaintenanceRequest request, ApplicationMaintenanceLease lease, CancellationToken cancellationToken);
}

public sealed class ConfiguredWebhookMaintenanceProvider(
    IHttpClientFactory clients,
    Microsoft.Extensions.Options.IOptions<ApplicationMaintenanceOptions> configured) : IApplicationMaintenanceProvider
{
    private readonly ApplicationMaintenanceOptions _options = configured.Value;
    public bool IsConfigured => _options.Enabled && TryEndpoint(out _);
    public string ProviderId => string.IsNullOrWhiteSpace(_options.ProviderId) ? "configured-webhook" : _options.ProviderId.Trim();

    public async Task<ApplicationMaintenanceLease> EnterAsync(ApplicationMaintenanceRequest request, CancellationToken cancellationToken)
    {
        EnsureRequest(request);
        var response = await SendAsync(new("enter", request.RunId, request.ClusterId, null),
            _options.EnterTimeoutSeconds, cancellationToken);
        if (!response.Accepted || string.IsNullOrWhiteSpace(response.LeaseId) || string.IsNullOrWhiteSpace(response.EvidenceId))
            throw new InvalidOperationException("Maintenance provider did not return accepted write-quiesce evidence.");
        return new(ProviderId, response.LeaseId.Trim(), response.EvidenceId.Trim(), DateTimeOffset.UtcNow);
    }

    public async Task ExitAsync(ApplicationMaintenanceRequest request, ApplicationMaintenanceLease lease, CancellationToken cancellationToken)
    {
        EnsureRequest(request);
        if (!string.Equals(lease.ProviderId, ProviderId, StringComparison.Ordinal))
            throw new InvalidOperationException("Maintenance lease does not belong to the configured provider.");
        // A null lease is an intentional crash-recovery request: providers must reconcile by RunId.
        var response = await SendAsync(new("exit", request.RunId, request.ClusterId,
                string.IsNullOrWhiteSpace(lease.LeaseId) ? null : lease.LeaseId),
            _options.ExitTimeoutSeconds, cancellationToken);
        if (!response.Accepted) throw new InvalidOperationException("Maintenance provider did not confirm write release.");
    }

    private async Task<ApplicationMaintenanceWebhookResponse> SendAsync(
        ApplicationMaintenanceWebhookRequest payload, int timeoutSeconds, CancellationToken cancellationToken)
    {
        if (!TryEndpoint(out var endpoint))
            throw new InvalidOperationException("A safe application-maintenance webhook is not configured.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        { Content = JsonContent.Create(payload, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        if (!string.IsNullOrWhiteSpace(_options.BearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.BearerToken);
        using var response = await clients.CreateClient("backup-maintenance").SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ApplicationMaintenanceWebhookResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web), timeout.Token)
            ?? throw new InvalidDataException("Maintenance provider returned an empty response.");
    }

    private void EnsureRequest(ApplicationMaintenanceRequest request)
    {
        if (!string.Equals(request.ProviderId, ProviderId, StringComparison.Ordinal))
            throw new InvalidOperationException("Maintenance provider identity changed after the backup was queued.");
    }

    private bool TryEndpoint(out Uri endpoint)
    {
        endpoint = null!;
        if (!Uri.TryCreate(_options.Endpoint, UriKind.Absolute, out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttps || candidate.IsDefaultPort is false && candidate.Port is not 443)
            return false;
        if (_options.AllowedHosts.Length == 0 || !_options.AllowedHosts.Any(x =>
                string.Equals(x?.Trim(), candidate.IdnHost, StringComparison.OrdinalIgnoreCase))) return false;
        if (!string.IsNullOrEmpty(candidate.UserInfo) || !string.IsNullOrEmpty(candidate.Fragment)) return false;
        endpoint = candidate;
        return true;
    }
}

internal static class ApplicationMaintenanceAlerts
{
    public static async Task SetReleaseFailureAsync(ControlDbContext db, BackupRun run, bool active, CancellationToken cancellationToken)
    {
        var fingerprint = $"backup-maintenance-release-{run.Id:N}";
        var alert = await db.Alerts.SingleOrDefaultAsync(x => x.ClusterId == run.ClusterId &&
            x.Fingerprint == fingerprint && x.State != AlertState.Resolved, cancellationToken);
        if (active)
        {
            if (alert is null)
                db.Alerts.Add(new AlertRecord
                {
                    ClusterId = run.ClusterId,
                    Fingerprint = fingerprint,
                    Title = "Application maintenance release failed",
                    Detail = $"Backup {run.Id} may still have writes quiesced. Reconcile the configured maintenance provider immediately.",
                    Severity = AlertSeverity.Critical
                });
            else alert.LastSeenAt = DateTimeOffset.UtcNow;
        }
        else if (alert is not null)
        {
            alert.State = AlertState.Resolved;
            alert.ResolvedAt = DateTimeOffset.UtcNow;
            alert.LastSeenAt = DateTimeOffset.UtcNow;
        }
    }
}
