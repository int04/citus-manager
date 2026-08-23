using CitusManager.Contracts;
using CitusManager.Services;
using Microsoft.AspNetCore.Antiforgery;

namespace CitusManager.Endpoints;

public static class BackupAgentEndpoints
{
    public static IEndpointRouteBuilder MapBackupAgentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var bootstrap = endpoints.MapGroup("/api/backup-agents").WithTags("Backup agents");
        bootstrap.MapPost("/enroll", async (EnrollBackupAgentRequest request, IBackupAgentProtocolService service, CancellationToken ct) =>
            await Invoke(() => service.EnrollAsync(request, ct), value => Results.Ok(value)))
            .AllowAnonymous().RequireRateLimiting("agent-enrollment").WithName("EnrollBackupAgent");

        var agent = endpoints.MapGroup("/api/backup-agents/{agentId:guid}").WithTags("Backup agents");
        agent.MapPut("/instances", async (Guid agentId, RegisterBackupAgentInstanceRequest request, HttpContext context, IBackupAgentProtocolService service, CancellationToken ct) =>
            await Invoke(async () => { await service.RegisterInstanceAsync(agentId, await context.Connection.GetClientCertificateAsync(ct), request, ct); return true; }, _ => Results.NoContent()))
            .AllowAnonymous().RequireRateLimiting("backup-agent").WithName("RegisterBackupAgentInstance");
        agent.MapPost("/certificates/renew", async (Guid agentId, RenewBackupAgentCertificateRequest request, HttpContext context, IBackupAgentProtocolService service, CancellationToken ct) =>
        {
            var certificate = await context.Connection.GetClientCertificateAsync(ct);
            return await Invoke(() => service.RenewCertificateAsync(agentId, certificate, request, ct), Results.Ok);
        }).AllowAnonymous().RequireRateLimiting("backup-agent").WithName("RenewBackupAgentCertificate");
        agent.MapPost("/jobs/acquire", async (Guid agentId, AcquireBackupAgentJobRequest request, HttpContext context, IBackupAgentProtocolService service, CancellationToken ct) =>
        {
            var certificate = await context.Connection.GetClientCertificateAsync(ct);
            return await Invoke(() => service.AcquireAsync(agentId, certificate, request, ct),
                value => value is null ? Results.NoContent() : Results.Ok(value));
        })
            .AllowAnonymous().RequireRateLimiting("backup-agent").WithName("AcquireBackupAgentJob");
        agent.MapPost("/jobs/{jobId:guid}/heartbeat", async (Guid agentId, Guid jobId, BackupAgentJobHeartbeatRequest request, HttpContext context, IBackupAgentProtocolService service, CancellationToken ct) =>
            await Invoke(async () => { await service.HeartbeatAsync(agentId, jobId, await context.Connection.GetClientCertificateAsync(ct), request, ct); return true; }, _ => Results.NoContent()))
            .AllowAnonymous().RequireRateLimiting("backup-agent").WithName("HeartbeatBackupAgentJob");
        agent.MapPost("/jobs/{jobId:guid}/result", async (Guid agentId, Guid jobId, BackupAgentJobResultRequest request, HttpContext context, IBackupAgentProtocolService service, CancellationToken ct) =>
            await Invoke(async () => { await service.CompleteAsync(agentId, jobId, await context.Connection.GetClientCertificateAsync(ct), request, ct); return true; }, _ => Results.NoContent()))
            .AllowAnonymous().RequireRateLimiting("backup-agent").WithName("CompleteBackupAgentJob");

        var admin = endpoints.MapGroup("/api/admin/backup-agents").RequireAuthorization("Admin").WithTags("Backup agents");
        admin.MapPost("/enrollment-tokens", async (CreateAgentEnrollmentTokenRequest request, HttpContext context, IAntiforgery antiforgery, IBackupAgentProtocolService service, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return await Invoke(() => service.CreateEnrollmentTokenAsync(EndpointUser.Id(context.User), request.LifetimeMinutes, ct), Results.Ok);
        }).RequireRateLimiting("agent-administration").WithName("CreateBackupAgentEnrollmentToken");
        admin.MapPost("/jobs", async (QueueBackupAgentJobRequest request, HttpContext context, IAntiforgery antiforgery, IBackupAgentProtocolService service, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return await Invoke(() => service.QueueAsync(request, ct), id => Results.Accepted($"/api/admin/backup-agents/jobs/{id}", new { id }));
        }).RequireRateLimiting("agent-administration").WithName("QueueBackupAgentJob");
        admin.MapPost("/{agentId:guid}/revoke", async (Guid agentId, HttpContext context, IAntiforgery antiforgery, IBackupAgentProtocolService service, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return await Invoke(async () => { await service.RevokeAgentAsync(agentId, ct); return true; }, _ => Results.NoContent());
        }).RequireRateLimiting("agent-administration").WithName("RevokeBackupAgent");
        admin.MapPost("/certificates/{thumbprint}/revoke", async (string thumbprint, HttpContext context, IAntiforgery antiforgery, IBackupAgentProtocolService service, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return await Invoke(async () => { await service.RevokeCertificateAsync(thumbprint, ct); return true; }, _ => Results.NoContent());
        }).RequireRateLimiting("agent-administration").WithName("RevokeBackupAgentCertificate");
        return endpoints;
    }

    private static async Task<IResult> Invoke<T>(Func<Task<T>> action, Func<T, IResult> success)
    {
        try { return success(await action()); }
        catch (BackupAgentProtocolException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
    }
}
