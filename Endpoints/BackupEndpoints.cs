using CitusManager.Contracts;
using CitusManager.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using System.Security.Claims;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Endpoints;

public static class BackupEndpoints
{
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var clusterRuns = endpoints.MapGroup("/api/clusters/{clusterId:guid}").RequireAuthorization().WithTags("Backups");
        clusterRuns.MapPost("/backup-runs", async Task<Accepted<BackupRunResponse>> (
                Guid clusterId, CreateBackupRunRequest request, ClaimsPrincipal user, IBackupService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                var run = await service.CreateAsync(clusterId, request, EndpointUser.Id(user), cancellationToken);
                return TypedResults.Accepted($"/api/backup-runs/{run.Id}/progress", run);
            }).RequireAuthorization("Operator").WithName("CreateBackupRun").WithSummary("Queue an immediate backup using the configured engine");

        clusterRuns.MapPost("/physical-base-backup-runs", async Task<Accepted<BackupRunResponse>> (
                Guid clusterId, CreateBackupRunRequest request, ClaimsPrincipal user, IBackupService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                var run = await service.CreatePhysicalAsync(clusterId, request, EndpointUser.Id(user), cancellationToken);
                return TypedResults.Accepted($"/api/backup-runs/{run.Id}/progress", run);
            }).RequireAuthorization("Operator").RequireRateLimiting("backup-administration")
            .WithName("CreatePhysicalBaseBackupRefresh")
            .WithSummary("Queue a full, differential, or incremental physical base-backup refresh for every mandatory Citus group");

        clusterRuns.MapPost("/cluster-restore-points", async Task<Ok<ClusterRestorePointCaptureResponse>> (
                Guid clusterId, CreateClusterRestorePointRequest request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] ICitusRecoveryPointService service,
                IAntiforgery antiforgery,
                HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                var capture = await service.CreateAsync(clusterId, request.RequestId,
                    request.TypedConfirmation, EndpointUser.Id(user), cancellationToken);
                return TypedResults.Ok(new ClusterRestorePointCaptureResponse(
                    capture.OperationId, capture.RequestId, capture.Status.ToString(), capture.Name,
                    capture.CoordinatorLsn, capture.DurationMilliseconds, capture.SafeError));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("CreateClusterRestorePoint")
            .WithSummary("Explicitly create one high-impact Citus restore point and retain capture evidence only");

        clusterRuns.MapGet("/physical-backup-inventory", async Task<Ok<PhysicalBackupInventoryResponse>> (
                Guid clusterId, int? page, int? pageSize, IBackupService service, CancellationToken cancellationToken) =>
            TypedResults.Ok(await service.GetPhysicalInventoryAsync(clusterId, page ?? 1, pageSize ?? 50, cancellationToken)))
            .WithName("GetPhysicalBackupInventory")
            .WithSummary("List bounded, sanitized physical base-backup inventory and latest stanza health");

        clusterRuns.MapGet("/recovery-points", async Task<Ok<PhysicalRecoveryPointListResponseV1>> (
                Guid clusterId, int? page, int? pageSize,
                [Microsoft.AspNetCore.Mvc.FromServices] IPhysicalRecoveryPointManifestService service,
                CancellationToken cancellationToken) =>
            TypedResults.Ok(await service.ListAsync(clusterId, page ?? 1, pageSize ?? 50, cancellationToken)))
            .WithName("ListPhysicalRecoveryPoints")
            .WithSummary("List only committed cluster recovery points with exact group coverage, age, and RPO");

        clusterRuns.MapGet("/snapshot-block/status", async Task<Ok<ClusterChangesBlockStatus>> (
                Guid clusterId, [Microsoft.AspNetCore.Mvc.FromServices] ICitusClusterChangesBlockService service,
                CancellationToken cancellationToken) => TypedResults.Ok(await service.StatusAsync(clusterId, cancellationToken)))
            .RequireAuthorization("Admin").WithName("GetSnapshotBlockStatus")
            .WithSummary("Read exact Citus cluster-change block status without changing it");

        clusterRuns.MapPost("/snapshot-block/emergency/prepare", async Task<Ok<SnapshotBlockEmergencyPrepared>> (
                Guid clusterId, PrepareSnapshotBlockEmergencyRequest request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] ICitusClusterChangesBlockService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                context.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(await service.PrepareEmergencyAsync(clusterId, request.RunId,
                    EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("PrepareEmergencySnapshotUnblock")
            .WithSummary("Create a short-lived status-bound emergency unblock confirmation");

        clusterRuns.MapPost("/snapshot-block/emergency/confirm", async Task<Ok<ClusterChangesBlockStatus>> (
                Guid clusterId, ConfirmSnapshotBlockEmergencyRequest request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] ICitusClusterChangesBlockService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await service.ConfirmEmergencyAsync(clusterId, request.ChallengeId,
                    request.TypedConfirmation, request.AcknowledgeUnownedBlock, EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("ConfirmEmergencySnapshotUnblock")
            .WithSummary("Consume the bound confirmation and prove the cluster block inactive");

        clusterRuns.MapPost("/physical-restore-plans", async Task<Ok<PhysicalRestorePlanResponseV1>> (
                Guid clusterId, CreatePhysicalRestorePlanRequestV1 request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] IPhysicalRestorePlanService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                if (request.TargetClusterId != clusterId)
                    throw new ArgumentException("Route target cluster does not match the immutable restore plan request.");
                return TypedResults.Ok(await service.CreateAsync(request, EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("CreatePhysicalRestorePlan")
            .WithSummary("Validate and freeze a physical PITR mapping without executing destructive restore work");

        clusterRuns.MapPost("/physical-restore-runs/{runId:guid}/confirm", async Task<Accepted> (
                Guid clusterId, Guid runId, StartPhysicalRestoreRequestV1 request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] IPhysicalRestoreOrchestrator service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                await service.QueueConfirmedAsync(runId, clusterId, request.ConfirmationPhrase, EndpointUser.Id(user), cancellationToken);
                return TypedResults.Accepted($"/api/clusters/{clusterId}/physical-restore-runs/{runId}");
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("ConfirmPhysicalRestoreRun")
            .WithSummary("Consume the one-time plan confirmation and queue physical restore execution");

        clusterRuns.MapGet("/physical-restore-runs/{runId:guid}", async Task<Results<Ok<PhysicalRestoreProgressV1>, NotFound>> (
                Guid clusterId, Guid runId, [Microsoft.AspNetCore.Mvc.FromServices] IPhysicalRestoreOrchestrator service,
                CancellationToken cancellationToken) =>
            {
                var result = await service.GetAsync(runId, clusterId, cancellationToken);
                return result is null ? TypedResults.NotFound() : TypedResults.Ok(result);
            }).WithName("GetPhysicalRestoreRun")
            .WithSummary("Read sanitized multi-node physical restore progress");

        clusterRuns.MapPost("/physical-restore-runs/{runId:guid}/traffic-release/prepare", async Task<Ok<TrafficReleaseChallengeV1>> (
                Guid clusterId, Guid runId, PrepareTrafficReleaseRequestV1 request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] ITrafficReleaseService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                context.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(await service.PrepareAsync(runId, clusterId, request,
                    EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("PreparePhysicalRestoreTrafficRelease")
            .WithSummary("Create a short-lived one-time traffic release challenge; plaintext is returned once only");

        clusterRuns.MapPost("/physical-restore-runs/{runId:guid}/traffic-release/confirm", async Task<Ok<TrafficReleaseStatusV1>> (
                Guid clusterId, Guid runId, ConfirmTrafficReleaseRequestV1 request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] ITrafficReleaseService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                context.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(await service.ConfirmAsync(runId, clusterId, request,
                    EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("ConfirmPhysicalRestoreTrafficRelease")
            .WithSummary("Atomically consume a bound challenge and explicitly apply and verify traffic release");

        clusterRuns.MapPost("/physical-restore-runs/{runId:guid}/traffic-release/verify", async Task<Ok<TrafficReleaseStatusV1>> (
                Guid clusterId, Guid runId, VerifyTrafficReleaseRequestV1 request, ClaimsPrincipal user,
                [Microsoft.AspNetCore.Mvc.FromServices] ITrafficReleaseService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await service.VerifyExistingAsync(runId, clusterId, request,
                    EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("VerifyPhysicalRestoreTrafficRelease")
            .WithSummary("Explicitly read back the same immutable release id after an uncertain adapter outcome");

        clusterRuns.MapGet("/physical-restore-runs/{runId:guid}/traffic-release", async Task<Results<Ok<TrafficReleaseStatusV1>, NotFound>> (
                Guid clusterId, Guid runId, [Microsoft.AspNetCore.Mvc.FromServices] ITrafficReleaseService service,
                CancellationToken cancellationToken) =>
            {
                var status = await service.GetAsync(runId, clusterId, cancellationToken);
                return status is null ? TypedResults.NotFound() : TypedResults.Ok(status);
            }).RequireAuthorization("Admin").WithName("GetPhysicalRestoreTrafficRelease")
            .WithSummary("Read sanitized target-scoped traffic release status and endpoint set");

        clusterRuns.MapPut("/backup-policy", async Task<Ok<BackupPolicyResponse>> (
                Guid clusterId, SaveBackupPolicyRequest request, ClaimsPrincipal user, IBackupService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await service.SavePolicyAsync(clusterId, request, EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Operator").RequireRateLimiting("backup-administration")
            .WithName("SaveBackupPolicy").WithSummary("Save the coordinator backup schedule and profile selection");

        var runs = endpoints.MapGroup("/api/backup-runs/{id:guid}").RequireAuthorization().WithTags("Backups");
        runs.MapGet("/progress", async Task<Results<Ok<BackupProgressResponse>, NotFound>> (
                Guid id, IBackupService service, CancellationToken cancellationToken) =>
            {
                var progress = await service.GetProgressAsync(id, cancellationToken);
                return progress is null ? TypedResults.NotFound() : TypedResults.Ok(progress);
            }).WithName("GetBackupProgress").WithSummary("Poll exact backup phases, bytes, throughput, retries, and destinations");
        runs.MapGet("/manifest", async (Guid id, ControlDbContext db, CancellationToken ct) =>
        {
            var row = await db.BackupRuns.AsNoTracking().Where(x => x.Id == id)
                .Select(x => new { x.ManifestJson, x.CitusMetadataJson, x.ConsistencyClass, x.Restorability }).SingleOrDefaultAsync(ct);
            if (row is null || string.IsNullOrWhiteSpace(row.ManifestJson)) return Results.NotFound();
            var manifest = JsonSerializer.Deserialize<BackupArtifactManifest>(row.ManifestJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (manifest is null) return Results.NotFound();
            CitusBackupTopology? topology = null;
            if (!string.IsNullOrWhiteSpace(row.CitusMetadataJson))
                topology = JsonSerializer.Deserialize<CitusBackupTopology>(row.CitusMetadataJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return Results.Ok(new
            {
                manifest.FormatVersion, manifest.CreatedAt, manifest.Encrypted,
                ConsistencyClass = row.ConsistencyClass.ToString(), Restorability = row.Restorability.ToString(),
                ApplicationConsistent = row.ConsistencyClass == CitusManager.Domain.BackupConsistencyClass.QuiescedLogical,
                manifest.FrameSizeBytes, manifest.ObjectSizeBytes, manifest.ArchivePlaintextLength,
                manifest.ArchiveSha256,
                Objects = manifest.Objects.Select(x => new { x.Index, x.Key, x.PlaintextLength, x.StoredLength, x.Sha256, FrameCount = x.Frames.Count }),
                Citus = topology is null ? null : new { topology.Database, topology.PostgreSqlVersion, topology.CitusVersion,
                    topology.DatabaseSizeBytes, NodeCount = topology.Nodes.Count, TableCount = topology.Tables.Count,
                    topology.DistributedSchemas, topology.Fingerprint, topology.CapturedAt }
            });
        }).WithName("GetSanitizedBackupManifest").WithSummary("Get checksums and sanitized Citus metadata without secrets or encryption keys");

        runs.MapGet("/snapshot-status", async Task<Results<Ok<CoordinatedSnapshotStatusV1>, NotFound>> (
                Guid id, [Microsoft.AspNetCore.Mvc.FromServices] ICoordinatedSnapshotOrchestrator service,
                ControlDbContext db, CancellationToken cancellationToken) =>
            {
                if (!await db.BackupRuns.AsNoTracking().AnyAsync(x => x.Id == id &&
                        x.Engine == CitusManager.Domain.BackupEngine.CoordinatedSnapshot, cancellationToken))
                    return TypedResults.NotFound();
                return TypedResults.Ok(await service.StatusAsync(id, cancellationToken));
            }).WithName("GetCoordinatedSnapshotStatus")
            .WithSummary("Read sanitized coordinated snapshot age, exact group coverage, block safety, and restorability");

        runs.MapPost("/commit-recovery-point", async Task<Ok<PhysicalRecoveryPointResponseV1>> (
                Guid id, CommitPhysicalRecoveryPointRequestV1 request,
                [Microsoft.AspNetCore.Mvc.FromServices] IPhysicalRecoveryPointManifestService service,
                IAntiforgery antiforgery,
                HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                if (request.BackupRunId != id)
                    throw new ArgumentException("Route backup run does not match the immutable commit request.");
                return TypedResults.Ok(await service.CommitAsync(request, cancellationToken));
            }).RequireAuthorization("Admin").RequireRateLimiting("backup-administration")
            .WithName("CommitPhysicalRecoveryPoint")
            .WithSummary("Commit signed physical manifest v2 and advertise the recovery point only after required readback verification");

        runs.MapPost("/cancel", async Task<Ok<BackupRunResponse>> (
                Guid id, ClaimsPrincipal user, IBackupService service, IAntiforgery antiforgery,
                HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await service.CancelAsync(id, EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Operator").WithName("CancelBackupRun").WithSummary("Request cancellation of a backup process tree and uploads");

        runs.MapPut("/pin", async Task<Ok<BackupRunResponse>> (
                Guid id, SetBackupPinnedRequest request, ClaimsPrincipal user, IBackupService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await service.SetPinnedAsync(id, request.Pinned, EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Admin").WithName("SetBackupPinned").WithSummary("Protect or release a backup from retention cleanup");

        runs.MapDelete("", async Task<NoContent> (
                Guid id, ClaimsPrincipal user, IBackupService service, IAntiforgery antiforgery,
                HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                await service.DeleteAsync(id, EndpointUser.Id(user), cancellationToken);
                return TypedResults.NoContent();
            }).RequireAuthorization("Admin").WithName("DeleteBackupRun")
            .WithSummary("Delete every local/cloud artifact copy and then remove the backup record");

        runs.MapPost("/restores", async Task<Accepted<RestoreRunResponse>> (
                Guid id, CreateRestoreRunRequest request, ClaimsPrincipal user, IRestoreService service,
                IAntiforgery antiforgery, HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                var run = await service.CreateAsync(id, request, EndpointUser.Id(user), cancellationToken);
                return TypedResults.Accepted($"/api/restore-runs/{run.Id}/progress", run);
            }).RequireAuthorization("Operator").WithName("CreateRestoreRun").WithSummary("Validate and queue a multi-phase Citus logical restore");

        var restores = endpoints.MapGroup("/api/restore-runs/{id:guid}").RequireAuthorization().WithTags("Backups");
        restores.MapGet("/progress", async Task<Results<Ok<RestoreProgressResponse>, NotFound>> (
                Guid id, IRestoreService service, CancellationToken cancellationToken) =>
            {
                var progress = await service.GetProgressAsync(id, cancellationToken);
                return progress is null ? TypedResults.NotFound() : TypedResults.Ok(progress);
            }).WithName("GetRestoreProgress").WithSummary("Poll exact restore phases, bytes, and safe errors");

        restores.MapPost("/cancel", async Task<Ok<RestoreRunResponse>> (
                Guid id, ClaimsPrincipal user, IRestoreService service, IAntiforgery antiforgery,
                HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                return TypedResults.Ok(await service.CancelAsync(id, EndpointUser.Id(user), cancellationToken));
            }).RequireAuthorization("Operator").WithName("CancelRestoreRun").WithSummary("Cancel a restore or mark mutated work as recovery required");

        restores.MapPost("/resolve-recovery", async Task<Ok<RestoreRunResponse>> (
                Guid id, ResolveRestoreRecoveryRequest request, ClaimsPrincipal user,
                IRestoreService service, IAntiforgery antiforgery,
                HttpContext context, CancellationToken cancellationToken) =>
            {
                await antiforgery.ValidateRequestAsync(context);
                try
                {
                    return TypedResults.Ok(await service.ResolveRecoveryAsync(
                        id, request, EndpointUser.Id(user), cancellationToken));
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException &&
                                                  exception is not RestoreRecoveryRejectedException)
                {
                    throw new RestoreRecoveryRejectedException(exception.Message, exception);
                }
            }).RequireAuthorization("Admin")
            .WithName("ResolveRestoreRecovery")
            .WithSummary("Close a manual-recovery gate after fresh Citus health validation and Admin attestation")
            .Produces<RestoreRunResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var storageProfiles = endpoints.MapGroup("/api/backup-storage-profiles").RequireAuthorization("Operator").WithTags("Backup profiles");
        storageProfiles.MapPost("/", async (SaveStorageProfileRequest request, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.SaveStorageAsync(null, request, EndpointUser.Id(user), ct));
        }).WithName("CreateBackupStorageProfile");
        storageProfiles.MapPut("/{id:guid}", async (Guid id, SaveStorageProfileRequest request, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.SaveStorageAsync(id, request, EndpointUser.Id(user), ct));
        }).WithName("UpdateBackupStorageProfile");
        storageProfiles.MapPost("/{id:guid}/test", async (Guid id, IBackupProfileService service, IAntiforgery antiforgery,
            HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context); await service.TestStorageAsync(id, ct); return TypedResults.NoContent();
        }).WithName("TestBackupStorageProfile");
        storageProfiles.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context); await service.DisableStorageAsync(id, EndpointUser.Id(user), ct); return TypedResults.NoContent();
        }).RequireAuthorization("Admin").WithName("DisableBackupStorageProfile");
        storageProfiles.MapGet("/{id:guid}/google/authorize", async (Guid id, string? returnUrl, ClaimsPrincipal user,
            IBackupProfileService service, HttpRequest request, CancellationToken ct) =>
        {
            var callback = $"{request.Scheme}://{request.Host}{request.PathBase}/api/backup-google-oauth/callback";
            var uri = await service.CreateGoogleAuthorizeUriAsync(id, EndpointUser.Id(user), callback, returnUrl, ct);
            return Results.Redirect(uri.ToString());
        }).WithName("AuthorizeGoogleDriveBackup");

        endpoints.MapGet("/api/backup-google-oauth/callback", async (string code, string state,
            IBackupProfileService service, HttpRequest request, CancellationToken ct) =>
        {
            var callback = $"{request.Scheme}://{request.Host}{request.PathBase}/api/backup-google-oauth/callback";
            var returnUrl = await service.CompleteGoogleOAuthAsync(code, state, callback, ct);
            return Results.Redirect(returnUrl);
        }).AllowAnonymous().WithTags("Backup profiles").WithName("CompleteGoogleDriveBackupOAuth");

        var notificationProfiles = endpoints.MapGroup("/api/backup-notification-profiles").RequireAuthorization("Operator").WithTags("Backup profiles");
        notificationProfiles.MapPost("/", async (SaveNotificationProfileRequest request, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.SaveNotificationAsync(null, request, EndpointUser.Id(user), ct));
        }).WithName("CreateBackupNotificationProfile");
        notificationProfiles.MapPut("/{id:guid}", async (Guid id, SaveNotificationProfileRequest request, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.SaveNotificationAsync(id, request, EndpointUser.Id(user), ct));
        }).WithName("UpdateBackupNotificationProfile");
        notificationProfiles.MapPost("/{id:guid}/test", async (Guid id, IBackupProfileService service, IAntiforgery antiforgery,
            HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context); await service.TestNotificationAsync(id, ct); return TypedResults.NoContent();
        }).WithName("TestBackupNotificationProfile");
        notificationProfiles.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context); await service.DisableNotificationAsync(id, EndpointUser.Id(user), ct); return TypedResults.NoContent();
        }).RequireAuthorization("Admin").WithName("DisableBackupNotificationProfile");

        var physicalRepositories = endpoints.MapGroup("/api/physical-repository-profiles")
            .RequireAuthorization("Admin")
            .RequireRateLimiting("backup-administration")
            .WithTags("Physical repository profiles");
        physicalRepositories.MapGet("/", async (bool? includeDisabled,
            IPhysicalRepositoryProfileService service, CancellationToken ct) =>
            TypedResults.Ok(await service.ListAsync(includeDisabled == true, ct)))
            .WithName("ListPhysicalRepositoryProfiles")
            .WithSummary("List safe pgBackRest repository metadata without credentials or raw configuration");
        physicalRepositories.MapGet("/{id:guid}", async (Guid id,
            IPhysicalRepositoryProfileService service, CancellationToken ct) =>
            TypedResults.Ok(await service.GetAsync(id, ct)))
            .WithName("GetPhysicalRepositoryProfile")
            .WithSummary("Get one safe pgBackRest repository metadata profile");
        physicalRepositories.MapPost("/", async (SavePhysicalRepositoryProfileRequest request,
            ClaimsPrincipal user, IPhysicalRepositoryProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.CreateAsync(request, EndpointUser.Id(user), ct));
        }).WithName("CreatePhysicalRepositoryProfile")
            .WithSummary("Create a pgBackRest repository metadata reference");
        physicalRepositories.MapPut("/{id:guid}", async (Guid id,
            SavePhysicalRepositoryProfileRequest request, ClaimsPrincipal user,
            IPhysicalRepositoryProfileService service, IAntiforgery antiforgery,
            HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.UpdateAsync(id, request, EndpointUser.Id(user), ct));
        }).WithName("UpdatePhysicalRepositoryProfile")
            .WithSummary("Update repository metadata using optimistic concurrency");
        physicalRepositories.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user,
            IPhysicalRepositoryProfileService service, IAntiforgery antiforgery,
            HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            await service.DeleteAsync(id, EndpointUser.Id(user), ct);
            return TypedResults.NoContent();
        }).WithName("DeletePhysicalRepositoryProfile")
            .WithSummary("Delete an unreferenced physical repository metadata profile");

        var templates = endpoints.MapGroup("/api/backup-templates").RequireAuthorization("Operator").WithTags("Backup profiles");
        templates.MapPost("/", async (SaveBackupTemplateRequest request, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.SaveTemplateAsync(null, request, EndpointUser.Id(user), ct));
        }).WithName("CreateBackupTemplate");
        templates.MapPut("/{id:guid}", async (Guid id, SaveBackupTemplateRequest request, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            return TypedResults.Ok(await service.SaveTemplateAsync(id, request, EndpointUser.Id(user), ct));
        }).WithName("UpdateBackupTemplate");
        templates.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, IBackupProfileService service,
            IAntiforgery antiforgery, HttpContext context, CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(context); await service.DisableTemplateAsync(id, EndpointUser.Id(user), ct); return TypedResults.NoContent();
        }).RequireAuthorization("Admin").WithName("DisableBackupTemplate");

        return endpoints;
    }
}
