using System.Security.Claims;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Endpoints;

public sealed record CreateRetentionPolicyV1(Guid RepositoryProfileId, string RepositoryId, string Stanza,
    int MinimumPoints, int MaximumAgeDays, RepositoryManagementMode ManagementMode, bool ManagerExpirationEnabled);
public sealed record RetentionInventoryRequestV1(string? ExpectedInventoryFingerprint = null);
public sealed record RetentionApprovalRequestV1(int ExpectedVersion);
public sealed record RetentionProtectionRequestV1(RecoveryPointProtectionKind Kind, string Reason, DateTimeOffset? ExpiresAt, int ExpectedPointVersion);
public sealed record RetentionReleaseRequestV1(string Reason, int ExpectedVersion);
public sealed record RetentionResumeRequestV1(int ExpectedVersion, string ExpectedInventoryFingerprint);

public static class RetentionEndpoints
{
    public static IEndpointRouteBuilder MapRetentionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/clusters/{clusterId:guid}/retention").RequireAuthorization("Admin")
            .RequireRateLimiting("backup-administration").WithTags("Retention");
        group.MapPost("/policies", CreatePolicy).WithName("CreateRetentionPolicy");
        group.MapPost("/policies/{policyId:guid}/dry-run", DryRun).WithName("DryRunRetentionPlan");
        group.MapPost("/policies/{policyId:guid}/reconcile-now", ReconcileNow).WithName("ReconcileExternalRetentionNow");
        group.MapPost("/plans/{planId:guid}/approve", Approve).WithName("ApproveRetentionPlan");
        group.MapPost("/plans/{planId:guid}/execute", Execute).WithName("ExecuteRetentionPlan");
        group.MapPost("/plans/{planId:guid}/reconcile-resume", Resume).WithName("ResumeRetentionRecovery");
        group.MapGet("/plans/{planId:guid}", Status).WithName("GetRetentionPlan");
        group.MapPost("/points/{pointId:guid}/protection", Protect).WithName("ProtectRecoveryPoint");
        group.MapPost("/protections/{protectionId:guid}/release", Release).WithName("ReleaseRecoveryPointProtection");
        return endpoints;
    }

    private static async Task<IResult> CreatePolicy(Guid clusterId, CreateRetentionPolicyV1 request, ClaimsPrincipal user,
        ControlDbContext db, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        if (request.MinimumPoints is < 1 or > 1000 || request.MaximumAgeDays is < 1 or > 3650 ||
            request.RepositoryId.Length is < 1 or > 255 || request.Stanza.Length is < 1 or > 255)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["policy"] = ["Invalid retention policy."] });
        var profile = await db.PhysicalRepositoryProfiles.SingleOrDefaultAsync(x => x.Id == request.RepositoryProfileId, ct);
        if (profile is null || profile.RepositoryId != request.RepositoryId || profile.ManagementMode != request.ManagementMode)
            return Results.BadRequest(new { code = "RepositoryOwnershipMismatch" });
        var revision = (await db.RecoveryRetentionPolicies.Where(x => x.ClusterId == clusterId &&
            x.RepositoryProfileId == request.RepositoryProfileId && x.Stanza == request.Stanza).MaxAsync(x => (int?)x.Revision, ct) ?? 0) + 1;
        var actor = EndpointUser.Id(user);
        var row = new RecoveryRetentionPolicy { ClusterId = clusterId, RepositoryProfileId = request.RepositoryProfileId,
            RepositoryId = request.RepositoryId, Stanza = request.Stanza, Revision = revision, MinimumPoints = request.MinimumPoints,
            MaximumAgeDays = request.MaximumAgeDays, ManagementMode = request.ManagementMode,
            ManagerExpirationEnabled = request.ManagerExpirationEnabled, CreatedBy = actor, CreatedAt = DateTimeOffset.UtcNow };
        row.PolicyHash = ClusterAwareRetentionPlanner.Hash(ClusterAwareRetentionPlanner.Canonical(new { row.ClusterId,
            row.RepositoryProfileId, row.RepositoryId, row.Stanza, row.Revision, row.MinimumPoints, row.MaximumAgeDays,
            row.ManagementMode, row.ManagerExpirationEnabled }));
        db.Add(row); db.AuditEvents.Add(ClusterService.Audit(actor, "retention.policy-create", "retention-policy", row.Id,
            new { row.Revision, row.ManagementMode, row.ManagerExpirationEnabled })); await db.SaveChangesAsync(ct);
        return Results.Created($"/api/clusters/{clusterId}/retention/policies/{row.Id}", row);
    }

    private static async Task<IResult> DryRun(Guid clusterId, Guid policyId, RetentionInventoryRequestV1 request,
        ClaimsPrincipal user, RetentionPlanService service, ControlDbContext db, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        var policy = await db.RecoveryRetentionPolicies.SingleAsync(x => x.Id == policyId && x.ClusterId == clusterId, ct);
        return Results.Ok(await service.CreateDryRunAsync(policy, request.ExpectedInventoryFingerprint, EndpointUser.Id(user), ct));
    }

    private static async Task<IResult> ReconcileNow(Guid clusterId, Guid policyId, ExternalRetentionDriftService service,
        IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    { await antiforgery.ValidateRequestAsync(context); return Results.Ok(new { affected = await service.ApplyAsync(policyId, ct) }); }

    private static async Task<IResult> Approve(Guid clusterId, Guid planId, RetentionApprovalRequestV1 request,
        ClaimsPrincipal user, RetentionPlanService service, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    { await antiforgery.ValidateRequestAsync(context); return Results.Ok(await service.ApproveAsync(planId, EndpointUser.Id(user), request.ExpectedVersion, ct)); }

    private static async Task<IResult> Execute(Guid clusterId, Guid planId, RetentionInventoryRequestV1 request,
        ClaimsPrincipal user, RetentionPlanService service, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    { await antiforgery.ValidateRequestAsync(context); await service.ExecuteAsync(planId, request.ExpectedInventoryFingerprint, EndpointUser.Id(user), ct); return Results.Accepted(); }

    private static async Task<IResult> Status(Guid clusterId, Guid planId, ControlDbContext db, CancellationToken ct) =>
        Results.Ok(await db.RecoveryRetentionPlans.AsNoTracking().SingleAsync(x => x.Id == planId && x.ClusterId == clusterId, ct));

    private static async Task<IResult> Resume(Guid clusterId, Guid planId, RetentionResumeRequestV1 request,
        ClaimsPrincipal user, RetentionPlanService service, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    { await antiforgery.ValidateRequestAsync(context); await service.ResumeRecoveryAsync(planId, request.ExpectedInventoryFingerprint,
        EndpointUser.Id(user), request.ExpectedVersion, ct); return Results.Accepted(); }

    private static async Task<IResult> Protect(Guid clusterId, Guid pointId, RetentionProtectionRequestV1 request,
        ClaimsPrincipal user, ControlDbContext db, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context); var point = await db.ClusterRecoveryPoints.SingleAsync(x => x.Id == pointId && x.ClusterId == clusterId, ct);
        if (point.Version != request.ExpectedPointVersion || request.Reason.Trim().Length is < 3 or > 1000) throw new DbUpdateConcurrencyException("RecoveryPointChanged");
        var row = new RecoveryPointProtection { RecoveryPointId = pointId, Kind = request.Kind, Reason = request.Reason.Trim(),
            CreatedBy = EndpointUser.Id(user), CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = request.ExpiresAt }; db.Add(row);
        db.AuditEvents.Add(ClusterService.Audit(row.CreatedBy, "retention.protection-create", "recovery-point-protection", row.Id,
            new { row.Kind, row.ExpiresAt })); await db.SaveChangesAsync(ct); return Results.Created($"protections/{row.Id}", row);
    }

    private static async Task<IResult> Release(Guid clusterId, Guid protectionId, RetentionReleaseRequestV1 request,
        ClaimsPrincipal user, ControlDbContext db, IAntiforgery antiforgery, HttpContext context, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context); var row = await db.RecoveryPointProtections.SingleAsync(x => x.Id == protectionId, ct);
        if (row.Version != request.ExpectedVersion || row.ReleasedAt is not null || request.Reason.Trim().Length is < 3 or > 1000) throw new DbUpdateConcurrencyException("ProtectionChanged");
        row.ReleasedBy = EndpointUser.Id(user); row.ReleasedAt = DateTimeOffset.UtcNow; row.ReleaseReason = request.Reason.Trim(); row.Version++;
        db.AuditEvents.Add(ClusterService.Audit(row.ReleasedBy, "retention.protection-release", "recovery-point-protection", row.Id,
            new { row.Kind })); await db.SaveChangesAsync(ct); return Results.Ok(row);
    }
}
