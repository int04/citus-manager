using System.Security.Claims;
using CitusManager.Services;
using Microsoft.AspNetCore.Antiforgery;

namespace CitusManager.Endpoints;

public sealed record ActivateRecoveryFeatureRequest(string ProofHash, int ProofVersion);

public static class RecoveryFeatureEndpoints
{
    public static IEndpointRouteBuilder MapRecoveryFeatureEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/admin/recovery-features")
            .RequireAuthorization("Admin").WithTags("Recovery feature gates");
        group.MapGet("/", async (Guid? clusterId, IRecoveryFeatureGate gates, CancellationToken ct) =>
                TypedResults.Ok(await gates.ListAsync(clusterId, ct)))
            .WithName("ListRecoveryFeatureStates")
            .WithSummary("Read deployment and durable activation state for recovery engines and agents");
        group.MapPost("/{feature}/preflight", async (string feature, Guid? clusterId, ClaimsPrincipal user,
                IRecoveryFeatureGate gates, IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await gates.PreflightAsync(feature, clusterId, EndpointUser.Id(user), ct));
            }).WithName("PreflightRecoveryFeature")
            .WithSummary("Create a short-lived proof bound to current cluster capability/profile evidence");
        group.MapPost("/{feature}/activate", async (string feature, Guid? clusterId, ActivateRecoveryFeatureRequest request,
                ClaimsPrincipal user, IRecoveryFeatureGate gates, IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await gates.ActivateAsync(feature, clusterId, request.ProofHash,
                    request.ProofVersion, EndpointUser.Id(user), ct));
            }).WithName("ActivateRecoveryFeature")
            .WithSummary("Activate a deployment-enabled recovery feature using the exact current preflight proof");
        group.MapPost("/{feature}/deactivate", async (string feature, Guid? clusterId, ClaimsPrincipal user,
                IRecoveryFeatureGate gates, IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await gates.DeactivateAsync(feature, clusterId, EndpointUser.Id(user), ct));
            }).WithName("DeactivateRecoveryFeature")
            .WithSummary("Block new work while preserving recovery and cleanup of existing mutations");
        return endpoints;
    }
}
