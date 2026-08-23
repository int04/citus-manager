using System.Security.Claims;
using System.Text.Json;
using System.Data;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Endpoints;

public sealed record RestoreDrillProfileRequestV1(string Name, Guid TargetClusterId, BackupEngine Engine,
    Guid BackupRunId, Guid RecoveryPointId, string ManifestSha256, string TopologyFingerprint,
    JsonElement EnginePlan, string CleanupAdapter, string CleanupConfigurationProfileId,
    BackupScheduleUnit ScheduleUnit, int ScheduleInterval, int MinuteOfHour, TimeOnly RunAtLocalTime,
    DayOfWeek RunOnDayOfWeek, int RunOnDayOfMonth, string TimeZoneId, int MaxEvidenceAgeDays);
public sealed record UpdateRestoreDrillProfileRequestV1(int ExpectedVersion, RestoreDrillProfileRequestV1 Profile);
public sealed record RestoreDrillProfileActionV1(int ExpectedVersion, string ConfirmationPhrase);
public sealed record RestoreDrillProfileResponseV1(Guid Id, int ProfileVersion, int Version, bool Enabled,
    bool Acknowledged, Guid SourceClusterId, Guid TargetClusterId, BackupEngine Engine, Guid BackupRunId,
    Guid? RecoveryPointId, string ManifestSha256, string TopologyFingerprint, string CleanupAdapter,
    DateTimeOffset? NextRunAt, DateTimeOffset? LastScheduledAt);
public sealed record RestoreDrillRunResponseV1(Guid Id, Guid ProfileId, string Status, string Phase,
    string CleanupStatus, Guid BackupRunId, Guid? RecoveryPointId, Guid? RestoreRunId,
    DateTimeOffset ScheduledFor, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
    string? SafeErrorCode, string? ReportSha256, JsonElement? Report);

public static class RestoreDrillEndpoints
{
    private const string Acknowledgement = "ACKNOWLEDGE-ISOLATED-RESTORE-DRILL";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapRestoreDrillEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/clusters/{clusterId:guid}/restore-drills")
            .RequireAuthorization("Admin").RequireRateLimiting("backup-administration").WithTags("Restore Drills");
        group.MapGet("/profiles", ListAsync).WithName("ListRestoreDrillProfiles");
        group.MapPost("/profiles", CreateAsync).WithName("CreateRestoreDrillProfile");
        group.MapPut("/profiles/{profileId:guid}", UpdateAsync).WithName("UpdateRestoreDrillProfile");
        group.MapPost("/profiles/{profileId:guid}/acknowledge", AcknowledgeAsync).WithName("AcknowledgeRestoreDrillProfile");
        group.MapPost("/profiles/{profileId:guid}/enable", EnableAsync).WithName("EnableRestoreDrillProfile");
        group.MapPost("/profiles/{profileId:guid}/disable", DisableAsync).WithName("DisableRestoreDrillProfile");
        group.MapPost("/profiles/{profileId:guid}/run-now", RunNowAsync).WithName("RunRestoreDrillNow");
        group.MapGet("/runs", ListRunsAsync).WithName("ListRestoreDrillRuns");
        group.MapGet("/runs/{runId:guid}", GetRunAsync).WithName("GetRestoreDrillReport");
        return endpoints;
    }

    private static async Task<Ok<IReadOnlyList<RestoreDrillProfileResponseV1>>> ListAsync(Guid clusterId,
        ControlDbContext db, CancellationToken ct)
    {
        var rows = await db.RestoreDrillEnvironmentProfiles.AsNoTracking().Where(x => x.SourceClusterId == clusterId)
            .OrderBy(x => x.Name).ToListAsync(ct);
        return TypedResults.Ok<IReadOnlyList<RestoreDrillProfileResponseV1>>(rows.Select(Response).ToArray());
    }

    private static async Task<Created<RestoreDrillProfileResponseV1>> CreateAsync(Guid clusterId,
        RestoreDrillProfileRequestV1 request, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        await PreflightAsync(clusterId, request, db, adapters, gates, false, ct);
        var now = time.GetUtcNow();
        var profile = Build(clusterId, request, now); profile.NextRunAt = BackupScheduleCalculator.CalculateNext(Schedule(profile), now);
        db.RestoreDrillEnvironmentProfiles.Add(profile);
        db.AuditEvents.Add(ClusterService.Audit(EndpointUser.Id(user), "restore-drill.profile-create", "restore-drill-profile", profile.Id,
            new { clusterId, profile.TargetClusterId, profile.BackupRunId, profile.RecoveryPointId, profile.ManifestSha256 }));
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/clusters/{clusterId}/restore-drills/profiles/{profile.Id}", Response(profile));
    }

    private static async Task<Ok<RestoreDrillProfileResponseV1>> UpdateAsync(Guid clusterId, Guid profileId,
        UpdateRestoreDrillProfileRequestV1 request, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        var row = await db.RestoreDrillEnvironmentProfiles.SingleAsync(x => x.Id == profileId && x.SourceClusterId == clusterId, ct);
        if (row.Version != request.ExpectedVersion || row.IsEnabled || await ActiveAsync(profileId, db, ct))
            throw new DbUpdateConcurrencyException("Disabled profile version changed or has an active drill.");
        await PreflightAsync(clusterId, request.Profile, db, adapters, gates, false, ct);
        var replacement = Build(clusterId, request.Profile, time.GetUtcNow());
        var nextProfileVersion = row.ProfileVersion + 1; var createdAt = row.CreatedAt;
        db.Entry(row).CurrentValues.SetValues(replacement); row.Id = profileId; row.ProfileVersion = nextProfileVersion;
        row.CreatedAt = createdAt; row.Version = request.ExpectedVersion + 1;
        row.AcknowledgedAt = null; row.AcknowledgedBy = null; row.IsEnabled = false;
        row.NextRunAt = BackupScheduleCalculator.CalculateNext(Schedule(row), time.GetUtcNow());
        db.AuditEvents.Add(ClusterService.Audit(EndpointUser.Id(user), "restore-drill.profile-update", "restore-drill-profile", row.Id,
            new { clusterId, row.ProfileVersion, row.BackupRunId, row.RecoveryPointId }));
        await db.SaveChangesAsync(ct); return TypedResults.Ok(Response(row));
    }

    private static async Task<Ok<RestoreDrillProfileResponseV1>> AcknowledgeAsync(Guid clusterId, Guid profileId,
        RestoreDrillProfileActionV1 request, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        if (request.ConfirmationPhrase != Acknowledgement) throw new InvalidOperationException("Explicit isolated-drill acknowledgement is required.");
        var row = await db.RestoreDrillEnvironmentProfiles.SingleAsync(x => x.Id == profileId && x.SourceClusterId == clusterId, ct);
        if (row.Version != request.ExpectedVersion || row.IsEnabled) throw new DbUpdateConcurrencyException("Profile version changed.");
        await PreflightAsync(clusterId, ToRequest(row), db, adapters, gates, true, ct);
        row.AcknowledgedBy = EndpointUser.Id(user); row.AcknowledgedAt = time.GetUtcNow(); row.Version++;
        await db.SaveChangesAsync(ct); return TypedResults.Ok(Response(row));
    }

    private static Task<Ok<RestoreDrillProfileResponseV1>> EnableAsync(Guid clusterId, Guid profileId,
        RestoreDrillProfileActionV1 request, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct) => SetEnabledAsync(clusterId, profileId, request, true, user, db, adapters, antiforgery, context, time, gates, ct);
    private static Task<Ok<RestoreDrillProfileResponseV1>> DisableAsync(Guid clusterId, Guid profileId,
        RestoreDrillProfileActionV1 request, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct) => SetEnabledAsync(clusterId, profileId, request, false, user, db, adapters, antiforgery, context, time, gates, ct);

    private static async Task<Ok<RestoreDrillProfileResponseV1>> SetEnabledAsync(Guid clusterId, Guid profileId,
        RestoreDrillProfileActionV1 request, bool enabled, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        var row = await db.RestoreDrillEnvironmentProfiles.SingleAsync(x => x.Id == profileId && x.SourceClusterId == clusterId, ct);
        if (row.Version != request.ExpectedVersion) throw new DbUpdateConcurrencyException("Profile version changed.");
        if (enabled)
        {
            if (row.AcknowledgedAt is null || row.AcknowledgedBy is null || request.ConfirmationPhrase != Acknowledgement)
                throw new InvalidOperationException("Acknowledged profile confirmation is required.");
            await PreflightAsync(clusterId, ToRequest(row), db, adapters, gates, true, ct);
            row.NextRunAt ??= BackupScheduleCalculator.CalculateNext(Schedule(row), time.GetUtcNow());
        }
        row.IsEnabled = enabled; row.Version++; row.UpdatedAt = time.GetUtcNow();
        db.AuditEvents.Add(ClusterService.Audit(EndpointUser.Id(user), enabled ? "restore-drill.profile-enable" : "restore-drill.profile-disable",
            "restore-drill-profile", row.Id, new { clusterId, enabled, row.ProfileVersion }));
        await db.SaveChangesAsync(ct); return TypedResults.Ok(Response(row));
    }

    private static async Task<Accepted<RestoreDrillRunResponseV1>> RunNowAsync(Guid clusterId, Guid profileId,
        RestoreDrillProfileActionV1 request, ClaimsPrincipal user, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IAntiforgery antiforgery, HttpContext context,
        TimeProvider time, IRecoveryFeatureGate gates, CancellationToken ct)
    {
        await antiforgery.ValidateRequestAsync(context);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var profile = await db.RestoreDrillEnvironmentProfiles.SingleAsync(x => x.Id == profileId && x.SourceClusterId == clusterId, ct);
        if (profile.Version != request.ExpectedVersion || !profile.IsEnabled || request.ConfirmationPhrase != Acknowledgement ||
            await ActiveAsync(profileId, db, ct)) throw new InvalidOperationException("Profile is not eligible for an immediate non-overlapping drill.");
        await PreflightAsync(clusterId, ToRequest(profile), db, adapters, gates, true, ct);
        var run = Frozen(profile, time.GetUtcNow()); db.RestoreDrillRuns.Add(run);
        db.AuditEvents.Add(ClusterService.Audit(EndpointUser.Id(user), "restore-drill.run-now", "restore-drill-run", run.Id,
            new { clusterId, profileId, run.BackupRunId, run.RecoveryPointId }));
        profile.Version++; await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return TypedResults.Accepted($"/api/clusters/{clusterId}/restore-drills/runs/{run.Id}", RunResponse(run));
    }

    private static async Task<Ok<IReadOnlyList<RestoreDrillRunResponseV1>>> ListRunsAsync(Guid clusterId,
        ControlDbContext db, CancellationToken ct)
    {
        var rows = await db.RestoreDrillRuns.AsNoTracking().Where(x => x.SourceClusterId == clusterId)
            .OrderByDescending(x => x.CreatedAt).Take(200).ToListAsync(ct);
        return TypedResults.Ok<IReadOnlyList<RestoreDrillRunResponseV1>>(rows.Select(RunResponse).ToArray());
    }
    private static async Task<Results<Ok<RestoreDrillRunResponseV1>, NotFound>> GetRunAsync(Guid clusterId, Guid runId,
        ControlDbContext db, CancellationToken ct)
    {
        var row = await db.RestoreDrillRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == runId && x.SourceClusterId == clusterId, ct);
        return row is null ? TypedResults.NotFound() : TypedResults.Ok(RunResponse(row));
    }

    private static async Task PreflightAsync(Guid sourceId, RestoreDrillProfileRequestV1 request, ControlDbContext db,
        IRestoreDrillEnvironmentCleanupAdapterFactory adapters, IRecoveryFeatureGate gates, bool enabling, CancellationToken ct)
    {
        await gates.EnsureNewWorkAllowedAsync(request.Engine, sourceId, ct);
        await gates.EnsureAgentsNewWorkAllowedAsync(ct);
        if (sourceId == Guid.Empty || request.TargetClusterId == Guid.Empty || request.TargetClusterId == sourceId ||
            request.Engine is not (BackupEngine.PhysicalPitr or BackupEngine.CoordinatedSnapshot) ||
            !IsSha256(request.ManifestSha256) || !IsSha256(request.TopologyFingerprint) ||
            request.MaxEvidenceAgeDays is < 1 or > 3650 || string.IsNullOrWhiteSpace(request.Name)) throw new InvalidOperationException("Drill profile identity is invalid.");
        RestoreDrillService.ValidatePlan(request.EnginePlan.GetRawText());
        _ = BackupScheduleCalculator.CalculateNext(new BackupSchedule(request.ScheduleUnit, request.ScheduleInterval, request.MinuteOfHour,
            request.RunAtLocalTime, request.RunOnDayOfWeek, request.RunOnDayOfMonth, request.TimeZoneId), DateTimeOffset.UtcNow);
        var backup = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.BackupRunId &&
            x.ClusterId == sourceId && x.Engine == request.Engine && x.Status == BackupRunStatus.Succeeded, ct);
        var point = await db.ClusterRecoveryPoints.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.RecoveryPointId &&
            x.BackupRunId == request.BackupRunId && x.ClusterId == sourceId && x.Engine == request.Engine, ct);
        if (backup is null || point is null || point.Restorability is not (BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed) ||
            RestoreDrillService.Hash(point.ManifestJson) != request.ManifestSha256.ToLowerInvariant() ||
            point.TopologyFingerprint != request.TopologyFingerprint || !await db.Clusters.AnyAsync(x => x.Id == request.TargetClusterId && x.IsEnabled, ct))
            throw new InvalidOperationException("Exact backup, recovery point, manifest, topology, or isolated target preflight failed.");
        var adapter = adapters.GetRequired(request.CleanupAdapter);
        if (enabling && adapter.Name == "Disabled") throw new InvalidOperationException("A production cleanup adapter is required before enabling drills.");
        if (enabling) await adapter.ValidateConfigurationAsync(request.CleanupConfigurationProfileId,
            request.Engine, request.EnginePlan.GetRawText(), ct);
    }

    private static bool IsSha256(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static RestoreDrillEnvironmentProfile Build(Guid clusterId, RestoreDrillProfileRequestV1 r, DateTimeOffset now) => new()
    {
        Name = r.Name.Trim(),
        SourceClusterId = clusterId,
        TargetClusterId = r.TargetClusterId,
        Engine = r.Engine,
        BackupRunId = r.BackupRunId,
        RecoveryPointId = r.RecoveryPointId,
        ManifestSha256 = r.ManifestSha256.ToLowerInvariant(),
        TopologyFingerprint = r.TopologyFingerprint,
        EnginePlanJson = r.EnginePlan.GetRawText(),
        NetworkIsolated = true,
        CleanupAdapter = r.CleanupAdapter,
        CleanupConfigurationProfileId = r.CleanupConfigurationProfileId,
        ScheduleUnit = r.ScheduleUnit,
        ScheduleInterval = r.ScheduleInterval,
        MinuteOfHour = r.MinuteOfHour,
        RunAtLocalTime = r.RunAtLocalTime,
        RunOnDayOfWeek = r.RunOnDayOfWeek,
        RunOnDayOfMonth = r.RunOnDayOfMonth,
        TimeZoneId = r.TimeZoneId,
        MaxEvidenceAgeDays = r.MaxEvidenceAgeDays,
        IsEnabled = false,
        CreatedAt = now,
        UpdatedAt = now
    };
    private static RestoreDrillRun Frozen(RestoreDrillEnvironmentProfile p, DateTimeOffset slot) => new()
    {
        ProfileId = p.Id,
        ProfileVersion = p.ProfileVersion,
        SourceClusterId = p.SourceClusterId,
        TargetClusterId = p.TargetClusterId,
        Engine = p.Engine,
        BackupRunId = p.BackupRunId,
        RecoveryPointId = p.RecoveryPointId,
        ManifestSha256 = p.ManifestSha256,
        TopologyFingerprint = p.TopologyFingerprint,
        EnginePlanJson = p.EnginePlanJson,
        EnginePlanSha256 = RestoreDrillService.Hash(p.EnginePlanJson),
        CleanupAdapter = p.CleanupAdapter,
        CleanupConfigurationProfileId = p.CleanupConfigurationProfileId,
        ScheduledFor = slot,
        CreatedAt = slot
    };
    private static BackupSchedule Schedule(RestoreDrillEnvironmentProfile p) => new(p.ScheduleUnit, p.ScheduleInterval, p.MinuteOfHour,
        p.RunAtLocalTime, p.RunOnDayOfWeek, p.RunOnDayOfMonth, p.TimeZoneId);
    private static RestoreDrillProfileRequestV1 ToRequest(RestoreDrillEnvironmentProfile p) => new(p.Name, p.TargetClusterId, p.Engine,
        p.BackupRunId, p.RecoveryPointId!.Value, p.ManifestSha256, p.TopologyFingerprint, JsonDocument.Parse(p.EnginePlanJson).RootElement.Clone(),
        p.CleanupAdapter, p.CleanupConfigurationProfileId, p.ScheduleUnit, p.ScheduleInterval, p.MinuteOfHour, p.RunAtLocalTime,
        p.RunOnDayOfWeek, p.RunOnDayOfMonth, p.TimeZoneId, p.MaxEvidenceAgeDays);
    private static RestoreDrillProfileResponseV1 Response(RestoreDrillEnvironmentProfile x) => new(x.Id, x.ProfileVersion, x.Version, x.IsEnabled,
        x.AcknowledgedAt is not null, x.SourceClusterId, x.TargetClusterId, x.Engine, x.BackupRunId, x.RecoveryPointId, x.ManifestSha256,
        x.TopologyFingerprint, x.CleanupAdapter, x.NextRunAt, x.LastScheduledAt);
    private static RestoreDrillRunResponseV1 RunResponse(RestoreDrillRun x) => new(x.Id, x.ProfileId, x.Status.ToString(), x.CurrentPhase,
        x.CleanupStatus.ToString(), x.BackupRunId, x.RecoveryPointId, x.RestoreRunId, x.ScheduledFor, x.StartedAt, x.CompletedAt, x.SafeErrorCode,
        x.ReportSha256, x.ReportJson is null ? null : JsonDocument.Parse(x.ReportJson).RootElement.Clone());
    private static Task<bool> ActiveAsync(Guid id, ControlDbContext db, CancellationToken ct) => db.RestoreDrillRuns.AnyAsync(x =>
        x.ProfileId == id && (x.Status == RestoreDrillStatus.Queued || x.Status == RestoreDrillStatus.Running || x.Status == RestoreDrillStatus.CleaningUp), ct);
}
