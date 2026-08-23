using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed record BackupPolicySnapshot(
    Domain.BackupScheduleUnit ScheduleUnit, int ScheduleInterval, int RetryCount, int RetentionMaxAgeDays,
    int RetentionMinBackups, int RetentionMaxBackups, bool EncryptionEnabled, long ObjectSizeBytes,
    IReadOnlyList<VersionedProfileReference> Storages,
    IReadOnlyList<VersionedProfileReference> Notifications,
    Domain.LogicalArtifactMode LogicalArtifactMode = Domain.LogicalArtifactMode.CustomStream,
    int LogicalDumpJobs = 1,
    int LogicalRestoreJobs = 4,
    bool IncludeGlobals = false,
    bool IncludeRolePasswords = false,
    Domain.LogicalConsistencyMode LogicalConsistencyMode = Domain.LogicalConsistencyMode.OnlineBestEffort,
    string? MaintenanceProviderId = null,
    Domain.BackupEngine Engine = Domain.BackupEngine.LogicalPortable,
    PhysicalRepositoryProfileSnapshot? PhysicalRepository = null,
    Domain.BackupSourcePreference SourcePreference = Domain.BackupSourcePreference.PrimaryOnly,
    int MaxConcurrentNodeBackups = 2,
    int MaxConcurrentNodeBackupsPerHost = 1,
    long MaxStandbyLagBytes = 67_108_864,
    int MaxStandbyIdentityAgeSeconds = 300,
    Domain.PhysicalBackupType ScheduledPhysicalBackupType = Domain.PhysicalBackupType.Full);
public sealed record VersionedProfileReference(Guid Id, int Version, string Type, string Name);

public sealed class BackupService(
    ControlDbContext db,
    IBackupSecretProtector secrets,
    IBackupStorageProviderFactory storageFactory,
    IApplicationMaintenanceProvider maintenance,
    IRecoveryMetricsLedger recoveryMetrics,
    IControlPlaneLeaseProvider controlLeases,
    IRecoveryFeatureGate featureGate) : IBackupService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<BackupClusterPageResponse?> GetClusterPageAsync(Guid clusterId, CancellationToken cancellationToken)
    {
        var cluster = await db.Clusters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clusterId, cancellationToken);
        if (cluster is null) return null;
        var policy = await db.ClusterBackupPolicies.AsNoTracking().Include(x => x.Storages).Include(x => x.Notifications)
            .SingleOrDefaultAsync(x => x.ClusterId == clusterId, cancellationToken);
        var templates = await db.BackupTemplates.AsNoTracking().Include(x => x.Storages).Include(x => x.Notifications)
            .Where(x => x.IsEnabled).OrderBy(x => x.Name).ToListAsync(cancellationToken);
        var storages = await db.StorageProfiles.AsNoTracking().Include(x => x.Versions).Where(x => x.IsEnabled).OrderBy(x => x.Name).ToListAsync(cancellationToken);
        var notifications = await db.NotificationProfiles.AsNoTracking().Include(x => x.Versions).Where(x => x.IsEnabled).OrderBy(x => x.Name).ToListAsync(cancellationToken);
        var physicalRepositories = await db.PhysicalRepositoryProfiles.AsNoTracking()
            .OrderBy(x => x.Name).ToListAsync(cancellationToken);
        var runs = await db.BackupRuns.AsNoTracking().Include(x => x.Steps).Include(x => x.Nodes)
            .Include(x => x.DestinationCopies).ThenInclude(x => x.StorageProfile)
            .Where(x => x.ClusterId == clusterId).OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var restores = await db.RestoreRuns.AsNoTracking().Include(x => x.Steps)
            .Where(x => x.SourceClusterId == clusterId).OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var targets = await db.Clusters.AsNoTracking().Where(x => x.IsEnabled).OrderBy(x => x.Name).ToListAsync(cancellationToken);
        var mappedPolicy = MapPolicy(policy);
        if (mappedPolicy.StorageProfileIds.Count == 0)
        {
            var defaultLocal = storages.FirstOrDefault(IsDefaultLocal);
            if (defaultLocal is not null) mappedPolicy = mappedPolicy with { StorageProfileIds = [defaultLocal.Id] };
        }
        var physicalInventory = await GetPhysicalInventoryAsync(clusterId, 1, 50, cancellationToken);
        return new(MapCluster(cluster), mappedPolicy,
            templates.Select(x => new BackupTemplateSummaryResponse(
                x.Id, x.Name, x.Version, ScheduleSummary(x), (Contracts.BackupScheduleUnit)(int)x.ScheduleUnit,
                x.ScheduleInterval, x.MinuteOfHour, x.RunAtLocalTime.Hour, (int)x.RunOnDayOfWeek, x.RunOnDayOfMonth,
                x.TimeZoneId, x.RetryCount, x.RetentionMaxAgeDays, x.RetentionMinBackups, x.RetentionMaxBackups,
                x.EncryptionEnabled, x.Storages.Select(y => y.StorageProfileId).ToList(),
                x.Notifications.Select(y => y.NotificationProfileId).ToList())).ToList(),
            storages.Select(x => new BackupProfileSummaryResponse(x.Id, x.Name, x.Type.ToString(), x.CurrentVersion,
                x.Type == StorageType.Local ? "Local encrypted artifact storage" : x.Type == StorageType.S3Compatible ? "S3-compatible / R2" : "Google Drive OAuth", StorageReady(x))).ToList(),
            notifications.Select(x => new BackupProfileSummaryResponse(x.Id, x.Name, x.Type.ToString(), x.CurrentVersion,
                x.Type == NotificationType.Email ? "SMTP recipients" : "Telegram chats", NotificationReady(x))).ToList(),
            physicalRepositories.Select(PhysicalRepositoryProfileService.Map).ToList(),
            physicalInventory,
            targets.Select(MapCluster).ToList(), runs.Select(MapRun).ToList(), restores.Select(MapRestore).ToList());
    }

    public async Task<BackupRunResponse> CreateAsync(
        Guid clusterId, CreateBackupRunRequest request, Guid actorId, CancellationToken cancellationToken)
    {
        var run = await QueueAsync(clusterId, BackupTrigger.Manual, actorId, cancellationToken,
            request.PhysicalBackupType, request.ExpectedPolicyVersion);
        return MapRun(run);
    }

    public async Task<BackupRunResponse> CreatePhysicalAsync(
        Guid clusterId, CreateBackupRunRequest request, Guid actorId, CancellationToken cancellationToken)
    {
        ValidatePhysicalTriggerRequest(request);
        var engine = await db.ClusterBackupPolicies.AsNoTracking().Where(x => x.ClusterId == clusterId)
            .Select(x => (Domain.BackupEngine?)x.Engine).SingleOrDefaultAsync(cancellationToken);
        if (engine != Domain.BackupEngine.PhysicalPitr)
            throw new InvalidOperationException("The cluster is not configured for physical PITR base backups.");
        return MapRun(await QueueAsync(clusterId, BackupTrigger.Manual, actorId, cancellationToken,
            request.PhysicalBackupType, request.ExpectedPolicyVersion));
    }

    internal static void ValidatePhysicalTriggerRequest(CreateBackupRunRequest request)
    {
        if (!request.PhysicalBackupType.HasValue)
            throw new ArgumentException("A physical base-backup type is required.", nameof(request.PhysicalBackupType));
        if (!Enum.IsDefined(request.PhysicalBackupType.Value))
            throw new ArgumentException("Unknown physical backup type.", nameof(request.PhysicalBackupType));
        if (request.ExpectedPolicyVersion is < 0)
            throw new ArgumentException("Backup policy version cannot be negative.", nameof(request.ExpectedPolicyVersion));
    }

    public async Task<PhysicalBackupInventoryResponse> GetPhysicalInventoryAsync(
        Guid clusterId, int page, int pageSize, CancellationToken cancellationToken)
    {
        page = Math.Clamp(page, 1, 1_000_000);
        pageSize = Math.Clamp(pageSize, 1, 50);
        if (!await db.Clusters.AsNoTracking().AnyAsync(x => x.Id == clusterId, cancellationToken))
            throw new KeyNotFoundException("Cluster not found.");

        var query = db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == clusterId);
        var total = await query.CountAsync(cancellationToken);
        var sets = await query.OrderByDescending(x => x.CompletedAt).ThenBy(x => x.CitusGroupId)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        var setIds = sets.Select(x => x.Id).ToArray();
        var observations = setIds.Length == 0 ? [] : await db.NodeBackupSetReconciliationObservations.AsNoTracking()
            .Where(x => setIds.Contains(x.NodeBackupSetId)).GroupBy(x => x.NodeBackupSetId)
            .Select(x => x.OrderByDescending(y => y.ObservedAt).First()).ToListAsync(cancellationToken);
        var latest = observations.GroupBy(x => x.NodeBackupSetId).ToDictionary(x => x.Key, x => x.First());
        var repositories = await db.PhysicalRepositoryProfiles.AsNoTracking()
            .Select(x => new { x.Name, x.RepositoryId }).Take(200).ToListAsync(cancellationToken);
        var repositoryNames = repositories.GroupBy(x => x.RepositoryId, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.First().Name, StringComparer.Ordinal);

        var mapped = sets.Select(set =>
        {
            latest.TryGetValue(set.Id, out var observation);
            var reason = PhysicalUnavailableReason(set, observation);
            return new PhysicalBackupSetResponse(set.Id, set.CitusGroupId, set.Provider,
                repositoryNames.GetValueOrDefault(set.ProviderRepositoryId, "Configured repository"),
                set.ProviderStanza, set.ProviderBackupSetId, set.Type.ToString(), set.Origin.ToString(),
                set.IsCurrentlyAvailable ? "Available" : "Unavailable", reason, set.StartedAt,
                set.CompletedAt, set.RepositorySizeBytes, observation?.ObservedAt ?? set.LastReconciledAt);
        }).ToList();

        var health = mapped.GroupBy(x => new { x.CitusGroupId, x.Provider, x.RepositoryName, x.Stanza })
            .Select(group =>
            {
                var item = group.OrderByDescending(x => x.LastObservedAt).First();
                var status = item.Availability == "Available" ? "Healthy" :
                    item.UnavailableReason?.Contains("drift", StringComparison.OrdinalIgnoreCase) == true ? "Drifted" : "Unavailable";
                return new PhysicalStanzaHealthResponse(item.CitusGroupId, item.Provider,
                    item.RepositoryName, item.Stanza, status, item.UnavailableReason, item.LastObservedAt);
            }).OrderBy(x => x.CitusGroupId).Take(50).ToList();
        return new(clusterId, "PhysicalBaseBackupInventory",
            "NotClusterRestorableUntilRecoveryPointAndWalCoverage", page, pageSize, total,
            page * pageSize < total, mapped, health);
    }

    internal static string? PhysicalUnavailableReason(NodeBackupSet set,
        NodeBackupSetReconciliationObservation? observation)
    {
        if (set.IsCurrentlyAvailable) return null;
        if (observation is null) return "Provider availability has not been confirmed.";
        if (!observation.ExistsAtProvider) return "The provider no longer reports this backup set.";
        if (observation.SystemIdentifierDrifted) return "PostgreSQL system identity drift detected.";
        if (observation.TimelineDrifted) return "PostgreSQL timeline drift detected.";
        if (observation.PostgresMajorDrifted) return "PostgreSQL major-version drift detected.";
        if (observation.WalGapDetected) return "Provider inventory reports a WAL gap.";
        return "Provider evidence changed or is unavailable.";
    }

    internal async Task<BackupRun> QueueAsync(
        Guid clusterId, BackupTrigger trigger, Guid? actorId, CancellationToken cancellationToken,
        Contracts.PhysicalBackupType? requestedPhysicalType = null, int? expectedPolicyVersion = null)
    {
        var policy = await db.ClusterBackupPolicies.Include(x => x.Storages).ThenInclude(x => x.StorageProfile)
            .Include(x => x.Notifications).ThenInclude(x => x.NotificationProfile)
            .SingleOrDefaultAsync(x => x.ClusterId == clusterId, cancellationToken)
            ?? throw new InvalidOperationException("Backup policy is not configured.");
        await featureGate.EnsureNewWorkAllowedAsync(policy.Engine, clusterId, cancellationToken);
        if (policy.Engine is Domain.BackupEngine.PhysicalPitr or Domain.BackupEngine.CoordinatedSnapshot)
            await featureGate.EnsureAgentsNewWorkAllowedAsync(cancellationToken);
        if (expectedPolicyVersion.HasValue && policy.Version != expectedPolicyVersion.Value)
            throw new DbUpdateConcurrencyException("Backup policy changed. Reload before queueing a run.");
        if (requestedPhysicalType.HasValue && policy.Engine != Domain.BackupEngine.PhysicalPitr)
            throw new ArgumentException("A physical backup type can only be selected for a physical PITR policy.", nameof(requestedPhysicalType));
        var physicalType = requestedPhysicalType.HasValue
            ? (Domain.PhysicalBackupType)(int)requestedPhysicalType.Value
            : policy.ScheduledPhysicalBackupType;
        if (!Enum.IsDefined(physicalType))
            throw new ArgumentException("Unknown physical backup type.", nameof(requestedPhysicalType));
        if (policy.Engine == Domain.BackupEngine.LogicalPortable)
            EnsureMaintenanceAvailable(policy.LogicalConsistencyMode, maintenance.IsConfigured, trigger == BackupTrigger.Scheduled);
        if (policy.Storages.All(x => !x.IsEnabled || x.StorageProfile is not { IsEnabled: true }))
        {
            var defaultLocal = await FindDefaultLocalAsync(cancellationToken);
            policy.Storages.Add(new ClusterBackupPolicyStorage
            { Policy = policy, StorageProfileId = defaultLocal.Id, StorageProfile = defaultLocal });
        }
        var active = await db.BackupRuns.AnyAsync(x => x.ClusterId == clusterId &&
            (x.Status == BackupRunStatus.Queued || x.Status == BackupRunStatus.Running || x.Status == BackupRunStatus.Cancelling), cancellationToken);
        var activeRestore = await db.RestoreRuns.AnyAsync(x => (x.SourceClusterId == clusterId || x.TargetClusterId == clusterId) &&
            (x.Status == RestoreRunStatus.Queued || x.Status == RestoreRunStatus.Running || x.Status == RestoreRunStatus.Cancelling), cancellationToken);
        var coordinatorMigration = await db.Operations.AsNoTracking().Where(x => x.ClusterId == clusterId &&
            x.Kind == OperationKind.MigrateControlCoordinator &&
             (x.Status == OperationStatus.AwaitingApproval || x.Status == OperationStatus.Approved ||
              x.Status == OperationStatus.Running || x.Status == OperationStatus.Cancelling ||
             x.Status == OperationStatus.RecoveryRequired &&
             x.Steps.Any(step => step.Name == "source-write-fence" && step.Status == "Succeeded")))
            .OrderByDescending(x => x.RequestedAt)
            .Select(x => new { x.Id, x.Status })
            .FirstOrDefaultAsync(cancellationToken);
        if (coordinatorMigration?.Status == OperationStatus.RecoveryRequired)
            throw new CoordinatorMigrationRecoveryRequiredException(coordinatorMigration.Id,
                $"Coordinator migration {coordinatorMigration.Id} requires manual recovery resolution before backup can start.");
        if (active || activeRestore || coordinatorMigration is not null)
            throw new InvalidOperationException("Cluster already has active backup, restore, or coordinator-migration work.");

        var storageRefs = policy.Storages.Where(x => x.IsEnabled && x.StorageProfile is { IsEnabled: true })
            .Select(x => new VersionedProfileReference(x.StorageProfileId, x.StorageProfile!.CurrentVersion,
                x.StorageProfile.Type.ToString(), x.StorageProfile.Name)).ToList();
        var notificationRefs = policy.Notifications.Where(x => x.IsEnabled && x.NotificationProfile is { IsEnabled: true })
            .Select(x => new VersionedProfileReference(x.NotificationProfileId, x.NotificationProfile!.CurrentVersion,
                x.NotificationProfile.Type.ToString(), x.NotificationProfile.Name)).ToList();
        PhysicalRepositoryProfileSnapshot? physicalSnapshot = null;
        if (policy.Engine == Domain.BackupEngine.PhysicalPitr)
        {
            var profile = policy.PhysicalRepositoryProfileId is { } profileId
                ? await db.PhysicalRepositoryProfiles.AsNoTracking().SingleOrDefaultAsync(
                    x => x.Id == profileId && x.IsEnabled, cancellationToken)
                : null;
            if (profile is null) throw new InvalidOperationException("Physical repository profile is unavailable.");
            physicalSnapshot = PhysicalRepositoryProfileRules.CreateSnapshot(profile);
        }
        var snapshot = new BackupPolicySnapshot(policy.ScheduleUnit, policy.ScheduleInterval, policy.RetryCount,
            policy.RetentionMaxAgeDays, policy.RetentionMinBackups, policy.RetentionMaxBackups,
            policy.EncryptionEnabled, policy.ObjectSizeBytes, storageRefs, notificationRefs,
            policy.LogicalArtifactMode, policy.LogicalDumpJobs, policy.LogicalRestoreJobs,
            policy.IncludeGlobals, policy.IncludeRolePasswords, policy.LogicalConsistencyMode,
            policy.LogicalConsistencyMode == Domain.LogicalConsistencyMode.QuiescedWrites ? maintenance.ProviderId : null,
            policy.Engine, physicalSnapshot, policy.SourcePreference,
            Math.Clamp(policy.MaxConcurrentNodeBackups, 1, 50),
            Math.Clamp(policy.MaxConcurrentNodeBackupsPerHost, 1, 16),
            67_108_864, 300, physicalType);
        var run = new BackupRun
        {
            ClusterId = clusterId,
            PolicyId = policy.Id,
            Trigger = trigger,
            RequestedBy = actorId,
            Engine = policy.Engine,
            OperationKind = policy.Engine switch
            {
                Domain.BackupEngine.PhysicalPitr => BackupOperationKind.PhysicalBaseBackupRefresh,
                Domain.BackupEngine.CoordinatedSnapshot => BackupOperationKind.CoordinatedSnapshot,
                _ => BackupOperationKind.LogicalExport
            },
            ConsistencyClass = BackupConsistencyClass.BestEffortLogical,
            PolicySnapshotJson = JsonSerializer.Serialize(snapshot, JsonOptions),
            CurrentPhase = "Queued"
        };
        foreach (var storage in storageRefs)
        {
            var version = await db.StorageProfileVersions.AsNoTracking().SingleAsync(
                x => x.StorageProfileId == storage.Id && x.Version == storage.Version, cancellationToken);
            run.DestinationCopies.Add(new BackupDestinationCopy
            {
                StorageProfileId = storage.Id,
                StorageProfileVersion = storage.Version,
                ProtectedStorageSnapshot = secrets.Protect(JsonSerializer.Serialize(version, JsonOptions)),
                ObjectPrefix = $"clusters/{clusterId:N}/backups/{run.Id:N}"
            });
        }
        db.BackupRuns.Add(run);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.queue", "backup-run", run.Id,
            new { run.ClusterId, run.Trigger, StorageCount = storageRefs.Count }));
        await db.SaveChangesAsync(cancellationToken);
        return run;
    }

    public async Task<BackupRunResponse> CancelAsync(Guid runId, Guid actorId, CancellationToken cancellationToken)
    {
        var run = await LoadRunAsync(runId, cancellationToken);
        run.Status = run.Status switch
        {
            BackupRunStatus.Queued or BackupRunStatus.RetryScheduled => BackupRunStatus.Cancelled,
            BackupRunStatus.Running => BackupRunStatus.Cancelling,
            _ => throw new InvalidOperationException("Backup run cannot be cancelled in its current state.")
        };
        run.CompletedAt = run.Status == BackupRunStatus.Cancelled ? DateTimeOffset.UtcNow : null;
        run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.cancel", "backup-run", run.Id, new { run.Status }));
        await db.SaveChangesAsync(cancellationToken);
        return MapRun(run);
    }

    public async Task<BackupProgressResponse?> GetProgressAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = await db.BackupRuns.AsNoTracking().Include(x => x.Steps).Include(x => x.DestinationCopies).ThenInclude(x => x.StorageProfile)
            .SingleOrDefaultAsync(x => x.Id == runId, cancellationToken);
        return run is null ? null : MapProgress(run);
    }

    public async Task<BackupPolicyResponse> SavePolicyAsync(
        Guid clusterId, SaveBackupPolicyRequest request, Guid actorId, CancellationToken cancellationToken)
    {
        _ = await db.Clusters.SingleOrDefaultAsync(x => x.Id == clusterId, cancellationToken)
            ?? throw new KeyNotFoundException("Cluster not found.");
        if (request.RetentionMinimum > request.RetentionMaximum)
            throw new ArgumentException("Retention minimum cannot exceed maximum.");
        var engine = (Domain.BackupEngine)(int)request.Engine;
        if (!Enum.IsDefined(engine))
            throw new ArgumentException("Unknown backup engine.", nameof(request.Engine));
        if (request.Enabled)
            await featureGate.EnsureNewWorkAllowedAsync(engine, clusterId, cancellationToken);
        else
            featureGate.EnsureDeploymentEnabled(engine.ToString());
        var physicalBackupType = (Domain.PhysicalBackupType)(int)request.ScheduledPhysicalBackupType;
        var sourcePreference = (Domain.BackupSourcePreference)(int)request.SourcePreference;
        if (!Enum.IsDefined(physicalBackupType))
            throw new ArgumentException("Unknown physical backup type.", nameof(request.ScheduledPhysicalBackupType));
        if (!Enum.IsDefined(sourcePreference))
            throw new ArgumentException("Unknown physical backup source preference.", nameof(request.SourcePreference));
        var artifactMode = engine == Domain.BackupEngine.LogicalPortable
            ? ValidateLogicalPolicy(request)
            : Domain.LogicalArtifactMode.CustomStream;
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZone); }
        catch (TimeZoneNotFoundException) { throw new ArgumentException("Unknown IANA timezone.", nameof(request.TimeZone)); }
        var storageIds = request.StorageProfileIds.Distinct().ToList();
        var notificationIds = request.NotificationProfileIds.Distinct().ToList();
        if (storageIds.Count == 0) storageIds.Add((await FindDefaultLocalAsync(cancellationToken)).Id);
        if (await db.StorageProfiles.CountAsync(x => storageIds.Contains(x.Id) && x.IsEnabled, cancellationToken) != storageIds.Count)
            throw new ArgumentException("One or more storage profiles are unavailable.");
        if (await db.NotificationProfiles.CountAsync(x => notificationIds.Contains(x.Id) && x.IsEnabled, cancellationToken) != notificationIds.Count)
            throw new ArgumentException("One or more notification profiles are unavailable.");
        PhysicalRepositoryProfile? physicalRepository = null;
        SnapshotProviderProfile? snapshotProvider = null;
        if (engine == Domain.BackupEngine.PhysicalPitr)
        {
            if (!request.PhysicalRepositoryProfileId.HasValue)
                throw new ArgumentException("Physical PITR policies require an enabled physical repository profile.", nameof(request.PhysicalRepositoryProfileId));
            physicalRepository = await db.PhysicalRepositoryProfiles.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == request.PhysicalRepositoryProfileId.Value && x.IsEnabled, cancellationToken)
                ?? throw new ArgumentException("Physical repository profile is unavailable.", nameof(request.PhysicalRepositoryProfileId));
            _ = PhysicalRepositoryProfileRules.CreateSnapshot(physicalRepository);
        }
        else if (request.PhysicalRepositoryProfileId.HasValue)
        {
            throw new ArgumentException("Logical policies cannot reference a physical repository profile.", nameof(request.PhysicalRepositoryProfileId));
        }
        if (engine == Domain.BackupEngine.CoordinatedSnapshot)
        {
            if (!request.SnapshotProviderProfileId.HasValue)
                throw new ArgumentException("Coordinated snapshot policies require an enabled snapshot provider profile.", nameof(request.SnapshotProviderProfileId));
            snapshotProvider = await db.SnapshotProviderProfiles.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == request.SnapshotProviderProfileId.Value && x.IsEnabled, cancellationToken)
                ?? throw new ArgumentException("Snapshot provider profile is unavailable.", nameof(request.SnapshotProviderProfileId));
            if (request.SnapshotCreateSafetyMarginMilliseconds >= request.SnapshotBlockTimeoutMilliseconds)
                throw new ArgumentException("Snapshot safety margin must be smaller than block timeout.");
        }
        else if (request.SnapshotProviderProfileId.HasValue)
            throw new ArgumentException("Only coordinated snapshot policies may reference a snapshot provider profile.", nameof(request.SnapshotProviderProfileId));

        var policy = await db.ClusterBackupPolicies.Include(x => x.Storages).Include(x => x.Notifications)
            .SingleOrDefaultAsync(x => x.ClusterId == clusterId, cancellationToken);
        if (policy is null)
        {
            policy = new ClusterBackupPolicy { ClusterId = clusterId };
            db.ClusterBackupPolicies.Add(policy);
        }
        else if (request.Version.HasValue && request.Version.Value != policy.Version)
        {
            throw new DbUpdateConcurrencyException("Backup policy changed. Reload before saving.");
        }
        BackupTemplate? template = null;
        if (request.TemplateId.HasValue)
            template = await db.BackupTemplates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.TemplateId && x.IsEnabled, cancellationToken)
                ?? throw new ArgumentException("Backup template is unavailable.");
        policy.SourceTemplateId = template?.Id;
        policy.SourceTemplateVersion = template?.Version;
        policy.IsEnabled = request.Enabled;
        policy.Engine = engine;
        policy.PhysicalRepositoryProfileId = physicalRepository?.Id;
        policy.SnapshotProviderProfileId = snapshotProvider?.Id;
        policy.SnapshotBlockTimeoutMs = request.SnapshotBlockTimeoutMilliseconds;
        policy.SnapshotCreateSafetyMarginMs = request.SnapshotCreateSafetyMarginMilliseconds;
        policy.ScheduledPhysicalBackupType = physicalBackupType;
        policy.SourcePreference = sourcePreference;
        policy.MaxConcurrentNodeBackups = request.MaxConcurrentNodeBackups;
        policy.MaxConcurrentNodeBackupsPerHost = request.MaxConcurrentNodeBackupsPerHost;
        policy.PerNodeProcessMax = request.PerNodeProcessMax;
        policy.PerNodeBandwidthLimitBytesPerSecond = request.PerNodeBandwidthLimitBytesPerSecond;
        policy.WalArchiveWaitSeconds = request.WalArchiveWaitSeconds;
        policy.RecoveryPointIntervalMinutes = request.RecoveryPointIntervalMinutes;
        policy.ScheduleUnit = Enum.Parse<Domain.BackupScheduleUnit>(request.Unit.ToString());
        policy.ScheduleInterval = request.Interval;
        policy.MinuteOfHour = request.Minute;
        policy.RunAtLocalTime = new TimeOnly(request.Hour, request.Minute);
        policy.RunOnDayOfWeek = (DayOfWeek)(request.DayOfWeek ?? 0);
        policy.RunOnDayOfMonth = request.DayOfMonth ?? 1;
        policy.TimeZoneId = request.TimeZone;
        policy.RetryCount = request.RetryCount;
        policy.RetentionMaxAgeDays = request.RetentionDays;
        policy.RetentionMinBackups = request.RetentionMinimum;
        policy.RetentionMaxBackups = request.RetentionMaximum;
        policy.EncryptionEnabled = request.EncryptionEnabled;
        policy.LogicalArtifactMode = artifactMode;
        var consistencyMode = (Domain.LogicalConsistencyMode)(int)request.LogicalConsistencyMode;
        if (!Enum.IsDefined(consistencyMode))
            throw new ArgumentException("Unknown logical consistency mode.", nameof(request.LogicalConsistencyMode));
        if (request.Enabled && engine == Domain.BackupEngine.LogicalPortable)
            EnsureMaintenanceAvailable(consistencyMode, maintenance.IsConfigured, scheduled: true);
        policy.LogicalConsistencyMode = consistencyMode;
        policy.LogicalDumpJobs = request.LogicalDumpJobs;
        policy.LogicalRestoreJobs = request.LogicalRestoreJobs;
        policy.IncludeGlobals = request.IncludeGlobals;
        policy.IncludeRolePasswords = request.IncludeRolePasswords;
        policy.UpdatedAt = DateTimeOffset.UtcNow;
        policy.Version++;
        foreach (var item in policy.Storages.Where(x => !storageIds.Contains(x.StorageProfileId)).ToList())
            policy.Storages.Remove(item);
        foreach (var id in storageIds.Where(id => policy.Storages.All(x => x.StorageProfileId != id)))
            policy.Storages.Add(new() { Policy = policy, StorageProfileId = id });
        foreach (var item in policy.Notifications.Where(x => !notificationIds.Contains(x.NotificationProfileId)).ToList())
            policy.Notifications.Remove(item);
        foreach (var id in notificationIds.Where(id => policy.Notifications.All(x => x.NotificationProfileId != id)))
            policy.Notifications.Add(new() { Policy = policy, NotificationProfileId = id });
        policy.NextRunAt = policy.IsEnabled ? BackupScheduleCalculator.CalculateNext(policy, DateTimeOffset.UtcNow) : null;
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.policy.save", "cluster", clusterId,
            new { policy.IsEnabled, policy.Engine, policy.PhysicalRepositoryProfileId, policy.ScheduleUnit, policy.ScheduleInterval, policy.TimeZoneId, StorageCount = storageIds.Count }));
        await db.SaveChangesAsync(cancellationToken);
        return MapPolicy(policy);
    }

    public async Task<BackupRunResponse> SetPinnedAsync(Guid runId, bool pinned, Guid actorId, CancellationToken cancellationToken)
    {
        var run = await LoadRunAsync(runId, cancellationToken);
        if (run.Status is not (BackupRunStatus.Succeeded or BackupRunStatus.PartialSucceeded))
            throw new InvalidOperationException("Only valid backups can be pinned.");
        if (pinned && !run.DestinationCopies.Any(x => x.Status == BackupCopyStatus.Succeeded && x.ManifestCommitted))
            throw new InvalidOperationException("Expired backup without a committed destination cannot be pinned.");
        run.IsPinned = pinned; run.Version++;
        db.AuditEvents.Add(ClusterService.Audit(actorId, pinned ? "backup.pin" : "backup.unpin", "backup-run", run.Id, new { }));
        await db.SaveChangesAsync(cancellationToken);
        return MapRun(run);
    }

    public async Task DeleteAsync(Guid runId, Guid actorId, CancellationToken cancellationToken)
    {
        var run = await db.BackupRuns.Include(x => x.DestinationCopies).Include(x => x.RestoreRuns)
            .SingleOrDefaultAsync(x => x.Id == runId, cancellationToken)
            ?? throw new KeyNotFoundException("Backup run not found.");
        if (run.Status is BackupRunStatus.Queued or BackupRunStatus.Running or BackupRunStatus.RetryScheduled or BackupRunStatus.Cancelling)
            throw new InvalidOperationException("An active backup cannot be deleted.");
        if (run.RestoreRuns.Any(x => x.Status is RestoreRunStatus.Queued or RestoreRunStatus.Running or RestoreRunStatus.Cancelling))
            throw new InvalidOperationException("Backup cannot be deleted while a restore is active.");

        BackupArtifactManifest? manifest = null;
        LogicalDirectoryArtifactManifest? directoryManifest = null;
        if (!string.IsNullOrWhiteSpace(run.ManifestJson))
        {
            directoryManifest = TryParseDirectoryManifest(run.ManifestJson);
            if (directoryManifest is null)
                manifest = JsonSerializer.Deserialize<BackupArtifactManifest>(run.ManifestJson, JsonOptions);
        }
        var failures = new List<string>();
        foreach (var copy in run.DestinationCopies.Where(x => x.Status != BackupCopyStatus.Deleted))
        {
            try
            {
                if (copy.ManifestCommitted || copy.UploadedObjects > 0)
                {
                    var version = JsonSerializer.Deserialize<StorageProfileVersion>(
                        secrets.Unprotect(copy.ProtectedStorageSnapshot), JsonOptions)
                        ?? throw new InvalidOperationException("Storage snapshot is invalid.");
                    var provider = storageFactory.Create(version);
                    try
                    {
                        await DeleteArtifactAsync(provider, manifest, directoryManifest, copy.ObjectPrefix, cancellationToken);
                        await DeleteGlobalsArtifactIfPresentAsync(provider, copy.ObjectPrefix, cancellationToken);
                    }
                    finally { if (provider is IDisposable disposable) disposable.Dispose(); }
                }
                copy.Status = BackupCopyStatus.Deleted;
                copy.ManifestCommitted = false;
                copy.CompletedAt = DateTimeOffset.UtcNow;
                copy.SafeError = null;
            }
            catch (Exception exception)
            {
                copy.Status = BackupCopyStatus.DeletePending;
                copy.SafeError = Safe(exception);
                failures.Add($"{copy.StorageProfileId}: {copy.SafeError}");
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        if (failures.Count > 0)
            throw new IOException($"Could not delete backup from every destination: {string.Join("; ", failures)}");

        await using var metricsLease = await controlLeases.TryAcquireClusterAsync(run.ClusterId, cancellationToken)
            ?? throw new InvalidOperationException("Backup deletion is busy; retry safely.");
        await recoveryMetrics.FlushBackupRunAsync(run.Id, cancellationToken);
        db.RestoreRuns.RemoveRange(run.RestoreRuns);
        db.BackupRuns.Remove(run);
        db.AuditEvents.Add(ClusterService.Audit(actorId, "backup.delete", "backup-run", run.Id,
            new { run.ClusterId, DestinationCount = run.DestinationCopies.Count }));
        await db.SaveChangesAsync(cancellationToken);
    }

    internal static async Task DeleteArtifactAsync(
        IBackupStorageProvider provider, BackupArtifactManifest? manifest, string? objectPrefix,
        CancellationToken cancellationToken)
        => await DeleteArtifactAsync(provider, manifest, null, objectPrefix, cancellationToken);

    internal static async Task DeleteArtifactAsync(
        IBackupStorageProvider provider, BackupArtifactManifest? manifest,
        LogicalDirectoryArtifactManifest? directoryManifest, string? objectPrefix,
        CancellationToken cancellationToken)
    {
        var prefix = objectPrefix;
        if (directoryManifest is not null)
        {
            if (string.IsNullOrWhiteSpace(prefix)) throw new InvalidDataException("Directory artifact prefix is missing.");
            foreach (var file in directoryManifest.Files.OrderBy(x => x.Path, StringComparer.Ordinal))
                await provider.DeleteAsync(ArtifactRelativePath.Validate($"{prefix}/directory/{file.Path}"), cancellationToken);
            await provider.DeleteAsync(ArtifactRelativePath.Validate($"{prefix}/{LogicalDirectoryArtifactProducer.ManifestFileName}"), cancellationToken);
            return;
        }
        if (string.IsNullOrWhiteSpace(prefix) && manifest?.Objects.FirstOrDefault() is { } first)
            prefix = first.Key.Split("/objects/", StringSplitOptions.None)[0];
        var manifestKey = string.IsNullOrWhiteSpace(prefix) ? null : $"{prefix}/manifest.v1.json";
        if (!string.IsNullOrWhiteSpace(manifestKey)) await provider.DeleteAsync(manifestKey, cancellationToken);
        if (manifest is not null)
            foreach (var item in manifest.Objects.OrderBy(x => x.Index))
                await provider.DeleteAsync(item.Key, cancellationToken);
    }

    internal static async Task DeleteGlobalsArtifactIfPresentAsync(
        IBackupStorageProvider provider, string? objectPrefix, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(objectPrefix)) return;
        var manifestKey = ArtifactRelativePath.Validate($"{objectPrefix}/globals/manifest.v1.json");
        if (!await provider.ExistsAsync(manifestKey, cancellationToken)) return;
        BackupArtifactManifest? globals;
        try
        {
            await using var stream = await provider.OpenReadAsync(manifestKey, cancellationToken);
            globals = await JsonSerializer.DeserializeAsync<BackupArtifactManifest>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException exception) { throw new InvalidDataException("Globals artifact manifest is invalid.", exception); }
        if (globals is null || !globals.Encrypted)
            throw new InvalidDataException("Globals artifact manifest is invalid or unencrypted.");
        var objectsPrefix = ArtifactRelativePath.Validate($"{objectPrefix}/globals/objects") + "/";
        foreach (var item in globals.Objects.OrderBy(x => x.Index))
        {
            var key = ArtifactRelativePath.Validate(item.Key);
            if (!key.StartsWith(objectsPrefix, StringComparison.Ordinal))
                throw new InvalidDataException("Globals artifact manifest references an object outside its owned prefix.");
            await provider.DeleteAsync(key, cancellationToken);
        }
        await provider.DeleteAsync(manifestKey, cancellationToken);
    }

    internal static LogicalDirectoryArtifactManifest? TryParseDirectoryManifest(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("artifactMode", out var mode) ||
                !string.Equals(mode.GetString(), "ParallelDirectory", StringComparison.Ordinal)) return null;
            return JsonSerializer.Deserialize<LogicalDirectoryArtifactManifest>(json, JsonOptions)
                   ?? throw new InvalidDataException("Directory artifact manifest is invalid.");
        }
        catch (JsonException exception) { throw new InvalidDataException("Backup manifest is invalid.", exception); }
    }

    internal static Domain.LogicalArtifactMode ValidateLogicalPolicy(SaveBackupPolicyRequest request)
    {
        var artifactMode = (Domain.LogicalArtifactMode)(int)request.LogicalArtifactMode;
        if (!Enum.IsDefined(artifactMode))
            throw new ArgumentException("Unknown logical artifact mode.", nameof(request.LogicalArtifactMode));
        if (artifactMode == Domain.LogicalArtifactMode.CustomStream && request.LogicalDumpJobs != 1)
            throw new ArgumentException("Custom stream backups require exactly one dump job.", nameof(request.LogicalDumpJobs));
        if (artifactMode == Domain.LogicalArtifactMode.ParallelDirectory && request.EncryptionEnabled)
            throw new ArgumentException("Parallel directory artifacts are plaintext in this release; disable encryption or use custom stream mode.", nameof(request.EncryptionEnabled));
        if (request.IncludeRolePasswords && !request.IncludeGlobals)
            throw new ArgumentException("Role password hashes require the globals artifact.", nameof(request.IncludeRolePasswords));
        return artifactMode;
    }

    internal static void EnsureMaintenanceAvailable(
        Domain.LogicalConsistencyMode mode, bool providerConfigured, bool scheduled)
    {
        if (mode != Domain.LogicalConsistencyMode.QuiescedWrites || providerConfigured) return;
        throw new InvalidOperationException(scheduled
            ? "Scheduled quiesced backups require a configured allowlisted maintenance provider."
            : "Quiesced logical backup requires a configured allowlisted maintenance provider.");
    }

    private async Task<BackupRun> LoadRunAsync(Guid id, CancellationToken ct) =>
        await db.BackupRuns.Include(x => x.Steps).Include(x => x.Nodes)
            .Include(x => x.DestinationCopies).ThenInclude(x => x.StorageProfile)
            .SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("Backup run not found.");

    private async Task<StorageProfile> FindDefaultLocalAsync(CancellationToken cancellationToken) =>
        await db.StorageProfiles.Include(x => x.Versions)
            .FirstOrDefaultAsync(x => x.IsEnabled && x.Type == StorageType.Local && x.Name == "Local backup storage", cancellationToken)
        ?? await db.StorageProfiles.Include(x => x.Versions)
            .FirstOrDefaultAsync(x => x.IsEnabled && x.Type == StorageType.Local, cancellationToken)
        ?? throw new InvalidOperationException("Default local backup storage is unavailable. Restart the application to initialize it.");

    private static bool IsDefaultLocal(StorageProfile profile) =>
        profile.IsEnabled && profile.Type == StorageType.Local && profile.Name == "Local backup storage";

    private static string Safe(Exception exception) =>
        exception.Message.Length <= 2000 ? exception.Message : exception.Message[..2000];

    internal static BackupRunResponse MapRun(BackupRun x) => new BackupRunResponse(x.Id, x.ClusterId, x.Trigger.ToString(), x.Status.ToString(),
        x.CurrentPhase ?? x.Status.ToString(), x.ProcessedBytes, x.EstimatedSourceBytes, x.ArchiveBytes == 0 ? null : x.ArchiveBytes,
        Throughput(x.ProcessedBytes, x.StartedAt, x.CompletedAt), x.DestinationCopies.Sum(y => y.UploadedObjects),
        x.ObjectCount == 0 ? null : x.ObjectCount, x.Attempt, RetryCount(x), x.RetryAt, x.IsPinned,
        x.ConsistencyClass.ToString(), x.Restorability.ToString(), x.ApplicationConsistent, x.SafeError, x.CreatedAt, x.StartedAt, x.CompletedAt,
        x.DestinationCopies.Select(MapDestination).ToList(), x.Steps.OrderBy(y => y.Sequence).Select(MapStep).ToList())
    {
        Engine = x.Engine.ToString(),
        OperationKind = x.OperationKind.ToString(),
        PhysicalBackupType = PhysicalType(x),
        PhysicalNodes = MapPhysicalNodes(x),
        MandatoryGroupCount = x.MandatoryNodeGroupCount,
        CompletedMandatoryGroupCount = x.CompletedMandatoryNodeGroupCount,
        SnapshotCoveragePercent = Coverage(x)
    };
    internal static BackupProgressResponse MapProgress(BackupRun x) => new BackupProgressResponse(x.Id, x.Status.ToString(), x.CurrentPhase ?? x.Status.ToString(),
        x.ProcessedBytes, x.EstimatedSourceBytes, x.ArchiveBytes == 0 ? null : x.ArchiveBytes,
        Throughput(x.ProcessedBytes, x.StartedAt, x.CompletedAt), x.DestinationCopies.Sum(y => y.UploadedObjects),
        x.ObjectCount == 0 ? null : x.ObjectCount, x.Attempt, RetryCount(x), x.RetryAt,
        x.ConsistencyClass.ToString(), x.Restorability.ToString(), x.SafeError,
        x.StartedAt, x.CompletedAt, x.DestinationCopies.Select(MapDestination).ToList(),
        x.Steps.OrderBy(y => y.Sequence).Select(MapStep).ToList())
    {
        Engine = x.Engine.ToString(),
        OperationKind = x.OperationKind.ToString(),
        PhysicalBackupType = PhysicalType(x),
        PhysicalNodes = MapPhysicalNodes(x),
        MandatoryGroupCount = x.MandatoryNodeGroupCount,
        CompletedMandatoryGroupCount = x.CompletedMandatoryNodeGroupCount,
        SnapshotCoveragePercent = Coverage(x)
    };
    private static double Coverage(BackupRun x) => x.MandatoryNodeGroupCount <= 0 ? 0 :
        Math.Round(100d * x.CompletedMandatoryNodeGroupCount / x.MandatoryNodeGroupCount, 2);

    internal static IReadOnlyList<PhysicalBackupRunNodeResponse> MapPhysicalNodes(BackupRun run) =>
        run.Engine != Domain.BackupEngine.PhysicalPitr ? [] : run.Nodes.OrderBy(x => x.CitusGroupId).Take(50)
            .Select(x => new PhysicalBackupRunNodeResponse(x.CitusGroupId, x.LogicalRole, x.SourceRole,
                x.Status.ToString(), x.CurrentPhase ?? x.Status.ToString(), Math.Max(0, x.ProcessedBytes),
                x.TotalBytes, NodeAttempt(x.CurrentPhase), x.ProviderBackupSetId, x.SafeError,
                x.StartedAt, x.CompletedAt)).ToList();

    private static int NodeAttempt(string? phase)
    {
        const string prefix = "BackupAttempt";
        return phase?.StartsWith(prefix, StringComparison.Ordinal) == true &&
               int.TryParse(phase[prefix.Length..], out var attempt) ? Math.Max(1, attempt) : 1;
    }

    internal static string? PhysicalType(BackupRun run)
    {
        if (run.Engine != Domain.BackupEngine.PhysicalPitr) return null;
        try { return JsonSerializer.Deserialize<BackupPolicySnapshot>(run.PolicySnapshotJson, JsonOptions)?.ScheduledPhysicalBackupType.ToString(); }
        catch (JsonException) { return null; }
    }
    internal static RestoreRunResponse MapRestore(RestoreRun x) => new(x.Id, x.BackupRunId, x.SourceClusterId, x.TargetClusterId,
        x.TargetClusterId?.ToString() ?? "External target", x.Status.ToString(), x.CurrentPhase ?? x.Status.ToString(),
        x.ProcessedBytes, x.BackupRun?.ArchiveBytes, Throughput(x.ProcessedBytes, x.StartedAt, x.CompletedAt),
        x.SafeError, x.CreatedAt, x.StartedAt, x.CompletedAt, x.Steps.OrderBy(y => y.Sequence).Select(MapRestoreStep).ToList());
    internal static RestoreProgressResponse MapRestoreProgress(RestoreRun x) => new(x.Id, x.Status.ToString(),
        x.CurrentPhase ?? x.Status.ToString(), x.ProcessedBytes, x.BackupRun?.ArchiveBytes,
        Throughput(x.ProcessedBytes, x.StartedAt, x.CompletedAt), x.SafeError, x.StartedAt, x.CompletedAt,
        x.Steps.OrderBy(y => y.Sequence).Select(MapRestoreStep).ToList());
    private static BackupDestinationCopyResponse MapDestination(BackupDestinationCopy x) => new(x.StorageProfileId,
        x.StorageProfile?.Name ?? x.StorageProfileId.ToString("N")[..8], x.StorageProfile?.Type.ToString() ?? "Storage",
        x.Status.ToString(), x.UploadedBytes, x.SafeError);
    private static BackupStepResponse MapStep(BackupRunStep x) => new(x.Sequence, x.Name, x.Status,
        Detail(x.DetailJson), x.ProcessedBytes, x.TotalBytes, x.StartedAt, x.CompletedAt);
    private static RestoreStepResponse MapRestoreStep(RestoreRunStep x) => new(x.Sequence, x.Name, x.Status,
        Detail(x.DetailJson), x.ProcessedBytes, x.TotalBytes, x.StartedAt, x.CompletedAt);
    private static string? Detail(string? json) => string.IsNullOrWhiteSpace(json) ? null : json;
    private static int? RetryCount(BackupRun x)
    {
        try { return JsonSerializer.Deserialize<BackupPolicySnapshot>(x.PolicySnapshotJson, JsonOptions)?.RetryCount; }
        catch (JsonException) { return null; }
    }
    private static double? Throughput(long bytes, DateTimeOffset? started, DateTimeOffset? completed)
    {
        if (started is null) return null;
        var seconds = ((completed ?? DateTimeOffset.UtcNow) - started.Value).TotalSeconds;
        return seconds <= 0 ? null : bytes / seconds;
    }
    private static BackupPolicyResponse MapPolicy(ClusterBackupPolicy? x) => x is null
        ? new(false, null, 1, Contracts.BackupScheduleUnit.Day, 0, 2, null, 1, "UTC", 3, 30, 3, 30, true,
            Contracts.LogicalArtifactMode.CustomStream, Contracts.LogicalConsistencyMode.OnlineBestEffort, 1, 4, false, false,
            Contracts.BackupEngine.LogicalPortable, null, Contracts.PhysicalBackupType.Full,
            Contracts.BackupSourcePreference.PrimaryOnly, 2, 1, null, null, 300, 60, 0, null, [], [], false)
        {
            SnapshotProviderProfileId = null,
            SnapshotBlockTimeoutMilliseconds = 60000,
            SnapshotCreateSafetyMarginMilliseconds = 10000
        }
        : new(x.IsEnabled, x.SourceTemplateId, x.ScheduleInterval, (Contracts.BackupScheduleUnit)(int)x.ScheduleUnit,
            x.MinuteOfHour, x.RunAtLocalTime.Hour, (int)x.RunOnDayOfWeek, x.RunOnDayOfMonth, x.TimeZoneId,
            x.RetryCount, x.RetentionMaxAgeDays, x.RetentionMinBackups, x.RetentionMaxBackups, x.EncryptionEnabled,
            (Contracts.LogicalArtifactMode)(int)x.LogicalArtifactMode,
            (Contracts.LogicalConsistencyMode)(int)x.LogicalConsistencyMode, x.LogicalDumpJobs, x.LogicalRestoreJobs,
            x.IncludeGlobals, x.IncludeRolePasswords, (Contracts.BackupEngine)(int)x.Engine, x.PhysicalRepositoryProfileId,
            (Contracts.PhysicalBackupType)(int)x.ScheduledPhysicalBackupType,
            (Contracts.BackupSourcePreference)(int)x.SourcePreference, x.MaxConcurrentNodeBackups,
            x.MaxConcurrentNodeBackupsPerHost, x.PerNodeProcessMax, x.PerNodeBandwidthLimitBytesPerSecond,
            x.WalArchiveWaitSeconds, x.RecoveryPointIntervalMinutes, x.Version,
            x.NextRunAt, x.Storages.Where(y => y.IsEnabled).Select(y => y.StorageProfileId).ToList(),
            x.Notifications.Where(y => y.IsEnabled).Select(y => y.NotificationProfileId).ToList(), true)
        {
            SnapshotProviderProfileId = x.SnapshotProviderProfileId,
            SnapshotBlockTimeoutMilliseconds = x.SnapshotBlockTimeoutMs,
            SnapshotCreateSafetyMarginMilliseconds = x.SnapshotCreateSafetyMarginMs
        };
    private static ClusterResponse MapCluster(ClusterProfile x) => new(x.Id, x.Name, x.Host, x.Port, x.Database, x.Username,
        x.SslMode, !string.IsNullOrWhiteSpace(x.ProtectedPassword), !string.IsNullOrWhiteSpace(x.PrometheusBaseUrl),
        x.IsEnabled, x.PostgreSqlVersion, x.CitusVersion, x.LastCheckedAt, x.LastError);
    private static string ScheduleSummary(BackupTemplate x) => $"Every {x.ScheduleInterval} {x.ScheduleUnit.ToString().ToLowerInvariant()}(s) · {x.TimeZoneId}";
    private static bool StorageReady(StorageProfile x)
    {
        var version = x.Versions.SingleOrDefault(y => y.Version == x.CurrentVersion);
        return version is not null && (x.Type != StorageType.GoogleDrive || !string.IsNullOrWhiteSpace(version.ProtectedGoogleRefreshToken));
    }
    private static bool NotificationReady(NotificationProfile x)
    {
        var version = x.Versions.SingleOrDefault(y => y.Version == x.CurrentVersion);
        return version is not null && (x.Type == NotificationType.Email
            ? !string.IsNullOrWhiteSpace(version.SmtpHost) && !string.IsNullOrWhiteSpace(version.EmailRecipientsJson)
            : !string.IsNullOrWhiteSpace(version.ProtectedTelegramBotToken) && !string.IsNullOrWhiteSpace(version.TelegramTargetsJson));
    }
}
