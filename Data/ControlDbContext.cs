using CitusManager.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Data;

public sealed class ControlDbContext(DbContextOptions<ControlDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<ClusterProfile> Clusters => Set<ClusterProfile>();
    public DbSet<ClusterQueryEndpoint> ClusterQueryEndpoints => Set<ClusterQueryEndpoint>();
    public DbSet<ClusterOperation> Operations => Set<ClusterOperation>();
    public DbSet<OperationStep> OperationSteps => Set<OperationStep>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<MetricSample> MetricSamples => Set<MetricSample>();
    public DbSet<RecoveryMetricObservation> RecoveryMetricObservations => Set<RecoveryMetricObservation>();
    public DbSet<RecoveryMetricAggregate> RecoveryMetricAggregates => Set<RecoveryMetricAggregate>();
    public DbSet<RecoverySweepCursor> RecoverySweepCursors => Set<RecoverySweepCursor>();
    public DbSet<RecoveryFeatureActivation> RecoveryFeatureActivations => Set<RecoveryFeatureActivation>();
    public DbSet<AlertRecord> Alerts => Set<AlertRecord>();
    public DbSet<BackupTemplate> BackupTemplates => Set<BackupTemplate>();
    public DbSet<ClusterBackupPolicy> ClusterBackupPolicies => Set<ClusterBackupPolicy>();
    public DbSet<StorageProfile> StorageProfiles => Set<StorageProfile>();
    public DbSet<StorageProfileVersion> StorageProfileVersions => Set<StorageProfileVersion>();
    public DbSet<NotificationProfile> NotificationProfiles => Set<NotificationProfile>();
    public DbSet<NotificationProfileVersion> NotificationProfileVersions => Set<NotificationProfileVersion>();
    public DbSet<BackupTemplateStorage> BackupTemplateStorages => Set<BackupTemplateStorage>();
    public DbSet<BackupTemplateNotification> BackupTemplateNotifications => Set<BackupTemplateNotification>();
    public DbSet<BackupRun> BackupRuns => Set<BackupRun>();
    public DbSet<BackupRunStep> BackupRunSteps => Set<BackupRunStep>();
    public DbSet<BackupDestinationCopy> BackupDestinationCopies => Set<BackupDestinationCopy>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<RestoreRun> RestoreRuns => Set<RestoreRun>();
    public DbSet<RestoreRunStep> RestoreRunSteps => Set<RestoreRunStep>();
    public DbSet<BackupRunNode> BackupRunNodes => Set<BackupRunNode>();
    public DbSet<BackupArtifact> BackupArtifacts => Set<BackupArtifact>();
    public DbSet<NodeBackupSet> NodeBackupSets => Set<NodeBackupSet>();
    public DbSet<NodeBackupSetReconciliationObservation> NodeBackupSetReconciliationObservations => Set<NodeBackupSetReconciliationObservation>();
    public DbSet<PhysicalReconciliationScopeState> PhysicalReconciliationScopeStates => Set<PhysicalReconciliationScopeState>();
    public DbSet<PhysicalBackupLease> PhysicalBackupLeases => Set<PhysicalBackupLease>();
    public DbSet<ClusterRecoveryPoint> ClusterRecoveryPoints => Set<ClusterRecoveryPoint>();
    public DbSet<ClusterRecoveryPointNode> ClusterRecoveryPointNodes => Set<ClusterRecoveryPointNode>();
    public DbSet<RestoreRunNode> RestoreRunNodes => Set<RestoreRunNode>();
    public DbSet<BackupAgentRegistration> BackupAgentRegistrations => Set<BackupAgentRegistration>();
    public DbSet<BackupAgentCertificate> BackupAgentCertificates => Set<BackupAgentCertificate>();
    public DbSet<BackupAgentInstance> BackupAgentInstances => Set<BackupAgentInstance>();
    public DbSet<BackupAgentJob> BackupAgentJobs => Set<BackupAgentJob>();
    public DbSet<BackupAgentJobAttempt> BackupAgentJobAttempts => Set<BackupAgentJobAttempt>();
    public DbSet<BackupAgentHeartbeat> BackupAgentHeartbeats => Set<BackupAgentHeartbeat>();
    public DbSet<BackupAgentEnrollmentToken> BackupAgentEnrollmentTokens => Set<BackupAgentEnrollmentToken>();
    public DbSet<BackupAgentRequestNonce> BackupAgentRequestNonces => Set<BackupAgentRequestNonce>();
    public DbSet<PhysicalRepositoryProfile> PhysicalRepositoryProfiles => Set<PhysicalRepositoryProfile>();
    public DbSet<SnapshotProviderProfile> SnapshotProviderProfiles => Set<SnapshotProviderProfile>();
    public DbSet<SnapshotBlockOperation> SnapshotBlockOperations => Set<SnapshotBlockOperation>();
    public DbSet<SnapshotBlockEmergencyChallenge> SnapshotBlockEmergencyChallenges => Set<SnapshotBlockEmergencyChallenge>();
    public DbSet<SnapshotOrchestrationRun> SnapshotOrchestrationRuns => Set<SnapshotOrchestrationRun>();
    public DbSet<SnapshotCreateAttempt> SnapshotCreateAttempts => Set<SnapshotCreateAttempt>();
    public DbSet<RestoreDrillEnvironmentProfile> RestoreDrillEnvironmentProfiles => Set<RestoreDrillEnvironmentProfile>();
    public DbSet<RestoreDrillRun> RestoreDrillRuns => Set<RestoreDrillRun>();
    public DbSet<RestoreDrillResource> RestoreDrillResources => Set<RestoreDrillResource>();
    public DbSet<RecoveryRetentionPolicy> RecoveryRetentionPolicies => Set<RecoveryRetentionPolicy>();
    public DbSet<RecoveryRetentionPlan> RecoveryRetentionPlans => Set<RecoveryRetentionPlan>();
    public DbSet<RecoveryPointProtection> RecoveryPointProtections => Set<RecoveryPointProtection>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<ApplicationUser>().Property(x => x.PreferredCulture).HasMaxLength(16);

        builder.Entity<ClusterProfile>(entity =>
        {
            entity.HasIndex(x => new { x.Host, x.Port, x.Database }).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Host).HasMaxLength(255);
            entity.Property(x => x.Database).HasMaxLength(63);
            entity.Property(x => x.Username).HasMaxLength(128);
            entity.Property(x => x.PrometheusBaseUrl).HasMaxLength(500);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });

        builder.Entity<ClusterQueryEndpoint>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Host, x.Port }).IsUnique();
            entity.HasIndex(x => new { x.ClusterId, x.IsEnabled, x.Health });
            entity.Property(x => x.Host).HasMaxLength(255);
            entity.Property(x => x.LastError).HasMaxLength(1000);
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ClusterOperation>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Status });
            entity.HasIndex(x => new { x.ClusterId, x.IdempotencyKey }).IsUnique();
            entity.Property(x => x.IdempotencyKey).HasMaxLength(128);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasMany(x => x.Steps).WithOne(x => x.Operation)
                .HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<OperationStep>().HasIndex(x => new { x.OperationId, x.Sequence }).IsUnique();
        builder.Entity<AuditEvent>().HasIndex(x => x.OccurredAt);
        builder.Entity<RecoveryFeatureActivation>().HasIndex(x => new { x.Feature, x.ScopeKey }).IsUnique();
        builder.Entity<RecoveryFeatureActivation>().Property(x => x.Feature).HasMaxLength(64);
        builder.Entity<RecoveryFeatureActivation>().Property(x => x.ScopeKey).HasMaxLength(64);
        builder.Entity<RecoveryFeatureActivation>().Property(x => x.ProofHash).HasMaxLength(64);
        builder.Entity<RecoveryFeatureActivation>().Property(x => x.SubjectFingerprint).HasMaxLength(64);
        builder.Entity<RecoveryFeatureActivation>().Property(x => x.Version).IsConcurrencyToken();
        builder.Entity<MetricSample>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Name, x.CollectedAt });
            entity.Property(x => x.Name).HasMaxLength(100);
        });
        builder.Entity<AlertRecord>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Fingerprint, x.State });
            entity.HasIndex(x => new { x.ClusterId, x.Fingerprint }).HasFilter("\"State\" <> 2").IsUnique();
            entity.Property(x => x.Fingerprint).HasMaxLength(255);
            entity.Property(x => x.Title).HasMaxLength(255);
            entity.Property(x => x.EvidenceCode).HasMaxLength(80);
        });
        builder.Entity<RecoveryMetricObservation>(entity =>
        {
            entity.HasIndex(x => x.SourceKey).IsUnique();
            entity.HasIndex(x => new { x.Kind, x.SourceId, x.SourceNodeId }).IsUnique();
            entity.HasIndex(x => new { x.ClusterId, x.AppliedToAggregates, x.Id });
            entity.HasIndex(x => new { x.Kind, x.ClusterId, x.CitusGroupId });
            entity.Property(x => x.SourceKey).HasMaxLength(96);
            entity.Property(x => x.Status).HasMaxLength(40);
            entity.Property(x => x.BackupType).HasMaxLength(40);
        });
        builder.Entity<RecoveryMetricAggregate>(entity =>
        {
            entity.HasIndex(x => x.SeriesKey).IsUnique();
            entity.HasIndex(x => new { x.ComponentClusterId, x.SeriesKey });
            entity.Property(x => x.SeriesKey).HasMaxLength(512);
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Suffix).HasMaxLength(16);
            entity.Property(x => x.LabelsJson).HasMaxLength(1000);
        });
        builder.Entity<RecoverySweepCursor>(entity =>
        {
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(80);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });

        ConfigureBackupModel(builder);
    }

    private static void ConfigureBackupModel(ModelBuilder builder)
    {
        builder.Entity<BackupTemplate>(entity =>
        {
            entity.HasIndex(x => x.Name).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.TimeZoneId).HasMaxLength(100);
        });

        builder.Entity<ClusterBackupPolicy>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.SubjectKind }).IsUnique();
            entity.HasIndex(x => new { x.IsEnabled, x.NextRunAt });
            entity.Property(x => x.TimeZoneId).HasMaxLength(100);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Engine).HasDefaultValue(BackupEngine.LogicalPortable);
            entity.Property(x => x.LogicalArtifactMode).HasDefaultValue(LogicalArtifactMode.CustomStream);
            entity.Property(x => x.LogicalConsistencyMode).HasDefaultValue(LogicalConsistencyMode.OnlineBestEffort);
            entity.Property(x => x.LogicalDumpJobs).HasDefaultValue(1);
            entity.Property(x => x.LogicalRestoreJobs).HasDefaultValue(4);
            entity.Property(x => x.IncludeGlobals).HasDefaultValue(false);
            entity.Property(x => x.IncludeRolePasswords).HasDefaultValue(false);
            entity.Property(x => x.SourcePreference).HasDefaultValue(BackupSourcePreference.PrimaryOnly);
            entity.Property(x => x.MaxConcurrentNodeBackups).HasDefaultValue(2);
            entity.Property(x => x.MaxConcurrentNodeBackupsPerHost).HasDefaultValue(1);
            entity.Property(x => x.WalArchiveWaitSeconds).HasDefaultValue(300);
            entity.Property(x => x.RecoveryPointIntervalMinutes).HasDefaultValue(60);
            entity.Property(x => x.ScheduledPhysicalBackupType).HasDefaultValue(PhysicalBackupType.Full);
            entity.Property(x => x.SnapshotBlockTimeoutMs).HasDefaultValue(60_000);
            entity.Property(x => x.SnapshotCreateSafetyMarginMs).HasDefaultValue(10_000);
            entity.Property(x => x.ScheduledRestoreDrillEnabled).HasDefaultValue(false);
            entity.Property(x => x.RestoreDrillMaxAgeDays).HasDefaultValue(30);
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.SourceTemplate).WithMany().HasForeignKey(x => x.SourceTemplateId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(x => x.PhysicalRepositoryProfile).WithMany(x => x.Policies)
                .HasForeignKey(x => x.PhysicalRepositoryProfileId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.SnapshotProviderProfile).WithMany(x => x.Policies)
                .HasForeignKey(x => x.SnapshotProviderProfileId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<SnapshotBlockOperation>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Phase });
            entity.HasIndex(x => new { x.ClusterId, x.RunId }).IsUnique();
            entity.Property(x => x.OwnerInstanceId).HasMaxLength(128);
            entity.Property(x => x.InputHash).HasMaxLength(64);
            entity.Property(x => x.SafeError).HasMaxLength(1000);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<SnapshotBlockEmergencyChallenge>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.ExpiresAt });
            entity.Property(x => x.StatusHash).HasMaxLength(64);
            entity.Property(x => x.ConfirmationHash).HasMaxLength(64);
        });

        builder.Entity<SnapshotOrchestrationRun>(entity =>
        {
            entity.HasIndex(x => x.BackupRunId).IsUnique();
            entity.HasIndex(x => new { x.ClusterId, x.Phase });
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.TopologyFingerprint).HasMaxLength(80);
            entity.Property(x => x.PlanInputHash).HasMaxLength(64);
            entity.Property(x => x.ManifestPath).HasMaxLength(1024);
            entity.Property(x => x.ManifestSha256).HasMaxLength(64);
            entity.Property(x => x.SafeError).HasMaxLength(1000);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.BackupRun).WithOne().HasForeignKey<SnapshotOrchestrationRun>(x => x.BackupRunId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<SnapshotCreateAttempt>(entity =>
        {
            entity.HasIndex(x => new { x.SnapshotOrchestrationRunId, x.CitusGroupId }).IsUnique();
            entity.HasIndex(x => x.RequestToken).IsUnique();
            entity.Property(x => x.ConsistencyGroupId).HasMaxLength(128);
            entity.Property(x => x.RequestToken).HasMaxLength(128);
            entity.Property(x => x.InputHash).HasMaxLength(64);
            entity.Property(x => x.SafeError).HasMaxLength(1000);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.SnapshotOrchestrationRun).WithMany(x => x.Attempts)
                .HasForeignKey(x => x.SnapshotOrchestrationRunId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PhysicalRepositoryProfile>(entity =>
        {
            entity.HasIndex(x => x.Name).IsUnique();
            entity.HasIndex(x => new { x.Provider, x.RepositoryId }).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.RepositoryId).HasMaxLength(255);
            entity.Property(x => x.StanzaNamingRule).HasMaxLength(255);
            entity.Property(x => x.MinimumProviderVersion).HasMaxLength(64);
            entity.Property(x => x.ManagementMode).HasDefaultValue(RepositoryManagementMode.ExternalRetention);
            entity.Property(x => x.RequiredEncryption).HasDefaultValue(true);
            entity.Property(x => x.IsEnabled).HasDefaultValue(false);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });

        builder.Entity<SnapshotProviderProfile>(entity =>
        {
            entity.HasIndex(x => x.Name).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.ConfigurationProfileId).HasMaxLength(255);
            entity.Property(x => x.IsEnabled).HasDefaultValue(false);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });

        builder.Entity<StorageProfile>(entity =>
        {
            entity.HasIndex(x => x.Name).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(120);
        });
        builder.Entity<StorageProfileVersion>(entity =>
        {
            entity.HasIndex(x => new { x.StorageProfileId, x.Version }).IsUnique();
            entity.Property(x => x.LocalSubdirectory).HasMaxLength(500);
            entity.Property(x => x.Endpoint).HasMaxLength(500);
            entity.Property(x => x.Bucket).HasMaxLength(255);
            entity.Property(x => x.Region).HasMaxLength(100);
            entity.Property(x => x.ObjectPrefix).HasMaxLength(500);
            entity.Property(x => x.GoogleDriveFolderId).HasMaxLength(255);
            entity.HasOne(x => x.StorageProfile).WithMany(x => x.Versions)
                .HasForeignKey(x => x.StorageProfileId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<NotificationProfile>(entity =>
        {
            entity.HasIndex(x => x.Name).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(120);
        });
        builder.Entity<NotificationProfileVersion>(entity =>
        {
            entity.HasIndex(x => new { x.NotificationProfileId, x.Version }).IsUnique();
            entity.Property(x => x.SmtpHost).HasMaxLength(255);
            entity.Property(x => x.SmtpFrom).HasMaxLength(320);
            entity.Property(x => x.SmtpUsername).HasMaxLength(320);
            entity.HasOne(x => x.NotificationProfile).WithMany(x => x.Versions)
                .HasForeignKey(x => x.NotificationProfileId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ClusterBackupPolicyStorage>(entity =>
        {
            entity.HasKey(x => new { x.PolicyId, x.StorageProfileId });
            entity.HasOne(x => x.Policy).WithMany(x => x.Storages).HasForeignKey(x => x.PolicyId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.StorageProfile).WithMany().HasForeignKey(x => x.StorageProfileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<BackupTemplateStorage>(entity =>
        {
            entity.HasKey(x => new { x.TemplateId, x.StorageProfileId });
            entity.HasOne(x => x.Template).WithMany(x => x.Storages).HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.StorageProfile).WithMany().HasForeignKey(x => x.StorageProfileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<BackupTemplateNotification>(entity =>
        {
            entity.HasKey(x => new { x.TemplateId, x.NotificationProfileId });
            entity.HasOne(x => x.Template).WithMany(x => x.Notifications).HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.NotificationProfile).WithMany().HasForeignKey(x => x.NotificationProfileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ClusterBackupPolicyNotification>(entity =>
        {
            entity.HasKey(x => new { x.PolicyId, x.NotificationProfileId });
            entity.HasOne(x => x.Policy).WithMany(x => x.Notifications).HasForeignKey(x => x.PolicyId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.NotificationProfile).WithMany().HasForeignKey(x => x.NotificationProfileId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupRun>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Status });
            entity.HasIndex(x => new { x.ClusterId, x.CreatedAt });
            entity.HasIndex(x => x.RetryAt);
            entity.Property(x => x.CurrentPhase).HasMaxLength(64);
            entity.Property(x => x.ArchiveSha256).HasMaxLength(64);
            entity.Property(x => x.ManifestHmac).HasMaxLength(128);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Engine).HasDefaultValue(BackupEngine.LogicalPortable);
            entity.Property(x => x.OperationKind).HasDefaultValue(BackupOperationKind.LogicalExport);
            entity.Property(x => x.ConsistencyClass).HasDefaultValue(BackupConsistencyClass.BestEffortLogical);
            entity.Property(x => x.Restorability).HasDefaultValue(BackupRestorability.Unknown);
            entity.Property(x => x.LastRestoreDrillReportSha256).HasMaxLength(64);
            entity.Property(x => x.MandatoryNodeGroupCount).HasDefaultValue(0);
            entity.Property(x => x.CompletedMandatoryNodeGroupCount).HasDefaultValue(0);
            entity.Property(x => x.RecoverySetComplete).HasDefaultValue(false);
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.Policy).WithMany().HasForeignKey(x => x.PolicyId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(x => x.RetriedFromRun).WithMany().HasForeignKey(x => x.RetriedFromRunId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<ClusterRecoveryPoint>().WithMany().HasForeignKey(x => x.RecoveryPointId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupRunNode>(entity =>
        {
            entity.HasIndex(x => new { x.BackupRunId, x.CitusGroupId }).IsUnique();
            entity.HasIndex(x => new { x.BackupRunId, x.Status });
            entity.HasIndex(x => new { x.AgentId, x.Status });
            entity.HasIndex(x => new { x.SystemIdentifier, x.TimelineId });
            entity.Property(x => x.LogicalRole).HasMaxLength(32);
            entity.Property(x => x.SourceRole).HasMaxLength(32);
            entity.Property(x => x.InstanceId).HasMaxLength(255);
            entity.Property(x => x.HostIdentityHash).HasMaxLength(128);
            entity.Property(x => x.SystemIdentifier).HasMaxLength(32);
            entity.Property(x => x.CitusVersion).HasMaxLength(64);
            entity.Property(x => x.CurrentPhase).HasMaxLength(64);
            entity.Property(x => x.ProviderBackupSetId).HasMaxLength(255);
            entity.Property(x => x.ProviderStanza).HasMaxLength(255);
            entity.Property(x => x.BackupStartLsn).HasMaxLength(32);
            entity.Property(x => x.BackupStopLsn).HasMaxLength(32);
            entity.Property(x => x.WalCoverageProbeLsn).HasMaxLength(32);
            entity.Property(x => x.WalCoverageSegment).HasMaxLength(64);
            entity.Property(x => x.SafeError).HasMaxLength(2000);
            entity.Property(x => x.Status).HasDefaultValue(NodeOperationStatus.Pending);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.BackupRun).WithMany(x => x.Nodes).HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<BackupAgentRegistration>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<BackupArtifact>(entity =>
        {
            entity.HasIndex(x => new { x.BackupRunId, x.RelativePath }).IsUnique();
            entity.HasIndex(x => new { x.BackupRunNodeId, x.Kind });
            entity.Property(x => x.RelativePath).HasMaxLength(1000);
            entity.Property(x => x.Sha256).HasMaxLength(64);
            entity.Property(x => x.ContentType).HasMaxLength(255);
            entity.Property(x => x.Kind).HasDefaultValue(BackupArtifactKind.LogicalArchive);
            entity.Property(x => x.RequiredForRestore).HasDefaultValue(false);
            entity.HasOne(x => x.BackupRun).WithMany(x => x.Artifacts).HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.BackupRunNode).WithMany().HasForeignKey(x => x.BackupRunNodeId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<NodeBackupSet>(entity =>
        {
            entity.HasIndex(x => new { x.Provider, x.ProviderRepositoryId, x.ProviderStanza, x.ProviderBackupSetId }).IsUnique();
            entity.HasIndex(x => new { x.ClusterId, x.CitusGroupId, x.CompletedAt });
            entity.HasIndex(x => new { x.IsCurrentlyAvailable, x.LastReconciledAt });
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.ProviderRepositoryId).HasMaxLength(255);
            entity.Property(x => x.ProviderStanza).HasMaxLength(255);
            entity.Property(x => x.ProviderBackupSetId).HasMaxLength(255);
            entity.Property(x => x.SystemIdentifier).HasMaxLength(32);
            entity.Property(x => x.BackupStartLsn).HasMaxLength(32);
            entity.Property(x => x.BackupStopLsn).HasMaxLength(32);
            entity.Property(x => x.Type).HasDefaultValue(PhysicalBackupType.Full);
            entity.Property(x => x.Origin).HasDefaultValue(NodeBackupSetOrigin.ManagerCreated);
            entity.Property(x => x.IsCurrentlyAvailable).HasDefaultValue(false);
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<NodeBackupSetReconciliationObservation>(entity =>
        {
            entity.HasIndex(x => new { x.NodeBackupSetId, x.ObservedAt }).IsUnique();
            entity.HasIndex(x => new { x.ExistsAtProvider, x.ObservedAt });
            entity.Property(x => x.ObservedSystemIdentifier).HasMaxLength(32);
            entity.Property(x => x.ArchiveStart).HasMaxLength(64);
            entity.Property(x => x.ArchiveStop).HasMaxLength(64);
            entity.Property(x => x.LsnStart).HasMaxLength(32);
            entity.Property(x => x.LsnStop).HasMaxLength(32);
            entity.HasOne(x => x.NodeBackupSet).WithMany(x => x.ReconciliationObservations)
                .HasForeignKey(x => x.NodeBackupSetId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<PhysicalReconciliationScopeState>(entity =>
        {
            entity.HasIndex(x => new
            {
                x.ClusterId,
                x.CitusGroupId,
                x.Provider,
                x.ProviderRepositoryId,
                x.ProviderStanza
            }).IsUnique();
            entity.HasIndex(x => new { x.NextAttemptAt, x.LastAttemptedAt });
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.ProviderRepositoryId).HasMaxLength(255);
            entity.Property(x => x.ProviderStanza).HasMaxLength(255);
        });

        builder.Entity<PhysicalBackupLease>(entity =>
        {
            entity.HasIndex(x => x.ResourceKey).IsUnique();
            entity.HasIndex(x => new { x.OwnerRunId, x.ExpiresAt });
            entity.Property(x => x.ResourceKey).HasMaxLength(512);
            entity.Property(x => x.OwnerInstanceId).HasMaxLength(128);
        });

        builder.Entity<ClusterRecoveryPoint>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.Name }).IsUnique();
            entity.HasIndex(x => x.BackupRunId).IsUnique();
            entity.HasIndex(x => new { x.ClusterId, x.Restorability, x.CreatedAt });
            entity.Property(x => x.Name).HasMaxLength(63);
            entity.Property(x => x.CoordinatorRestorePointLsn).HasMaxLength(32);
            entity.Property(x => x.TopologyFingerprint).HasMaxLength(128);
            entity.Property(x => x.ManifestHmac).HasMaxLength(128);
            entity.Property(x => x.ReconciliationReason).HasMaxLength(1000);
            entity.Property(x => x.LastRestoreDrillReportSha256).HasMaxLength(64);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Engine).HasDefaultValue(BackupEngine.LogicalPortable);
            entity.Property(x => x.ConsistencyClass).HasDefaultValue(BackupConsistencyClass.BestEffortLogical);
            entity.Property(x => x.Restorability).HasDefaultValue(BackupRestorability.Unknown);
            entity.Property(x => x.ReconciliationDegraded).HasDefaultValue(false);
            entity.Property(x => x.ReconciliationFailureCount).HasDefaultValue(0);
            entity.HasOne(x => x.Cluster).WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.BackupRun).WithMany().HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ClusterRecoveryPointNode>(entity =>
        {
            entity.HasIndex(x => new { x.RecoveryPointId, x.CitusGroupId }).IsUnique();
            entity.HasIndex(x => x.NodeBackupSetId);
            entity.Property(x => x.SystemIdentifier).HasMaxLength(32);
            entity.Property(x => x.WalCoverageProbeLsn).HasMaxLength(32);
            entity.Property(x => x.WalCoverageSegment).HasMaxLength(64);
            entity.Property(x => x.ProviderSnapshotId).HasMaxLength(255);
            entity.HasOne(x => x.RecoveryPoint).WithMany(x => x.Nodes).HasForeignKey(x => x.RecoveryPointId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.NodeBackupSet).WithMany(x => x.RecoveryPointNodes).HasForeignKey(x => x.NodeBackupSetId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<BackupRunStep>(entity =>
        {
            entity.HasIndex(x => new { x.BackupRunId, x.Sequence }).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(64);
            entity.Property(x => x.Status).HasMaxLength(32);
            entity.HasOne(x => x.BackupRun).WithMany(x => x.Steps).HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<BackupDestinationCopy>(entity =>
        {
            entity.HasIndex(x => new { x.BackupRunId, x.StorageProfileId }).IsUnique();
            entity.Property(x => x.ObjectPrefix).HasMaxLength(500);
            entity.HasOne(x => x.BackupRun).WithMany(x => x.DestinationCopies).HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.StorageProfile).WithMany().HasForeignKey(x => x.StorageProfileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<NotificationDelivery>(entity =>
        {
            entity.HasIndex(x => new { x.BackupRunId, x.NotificationProfileId, x.Event });
            entity.HasOne(x => x.BackupRun).WithMany(x => x.NotificationDeliveries).HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.NotificationProfile).WithMany().HasForeignKey(x => x.NotificationProfileId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.RestoreRun).WithMany(x => x.NotificationDeliveries).HasForeignKey(x => x.RestoreRunId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RestoreRun>(entity =>
        {
            entity.HasIndex(x => new { x.TargetClusterId, x.Status });
            entity.HasIndex(x => new { x.TargetIdentityHash, x.Status });
            entity.HasIndex(x => new { x.BackupRunId, x.CreatedAt });
            entity.HasIndex(x => x.PlanRequestId).IsUnique();
            entity.HasIndex(x => x.PlanScopeKey).IsUnique();
            entity.Property(x => x.CurrentPhase).HasMaxLength(64);
            entity.Property(x => x.TargetIdentityHash).HasMaxLength(64);
            entity.Property(x => x.RestorePlanHash).HasMaxLength(128);
            entity.Property(x => x.TrafficReleaseChallengeHash).HasMaxLength(64);
            entity.Property(x => x.TrafficReleaseBindingHash).HasMaxLength(64);
            entity.Property(x => x.ConfirmationChallengeHash).HasMaxLength(64);
            entity.Property(x => x.PlanScopeKey).HasMaxLength(128);
            entity.Property(x => x.RecoveryResolutionNote).HasMaxLength(2000);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Engine).HasDefaultValue(BackupEngine.LogicalPortable);
            entity.Property(x => x.NetworkIsolationAcknowledged).HasDefaultValue(false);
            entity.Property(x => x.DestructiveActionAcknowledged).HasDefaultValue(false);
            entity.Property(x => x.AllNodesReachedTarget).HasDefaultValue(false);
            entity.Property(x => x.TrafficReleased).HasDefaultValue(false);
            entity.Property(x => x.TrafficReleaseRecoveryRequired).HasDefaultValue(false);
            entity.Property(x => x.TrafficReleaseVersion).HasDefaultValue(0).IsConcurrencyToken();
            entity.Property(x => x.RestoreGlobals).HasDefaultValue(false);
            entity.Property(x => x.GlobalsConflictPolicy).HasDefaultValue(GlobalsConflictPolicy.SkipGlobals);
            entity.HasOne(x => x.BackupRun).WithMany(x => x.RestoreRuns).HasForeignKey(x => x.BackupRunId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.SourceCluster).WithMany().HasForeignKey(x => x.SourceClusterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.TargetCluster).WithMany().HasForeignKey(x => x.TargetClusterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ClusterRecoveryPoint>().WithMany().HasForeignKey(x => x.RecoveryPointId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RestoreRunStep>(entity =>
        {
            entity.HasIndex(x => new { x.RestoreRunId, x.Sequence }).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(64);
            entity.Property(x => x.Status).HasMaxLength(32);
            entity.HasOne(x => x.RestoreRun).WithMany(x => x.Steps).HasForeignKey(x => x.RestoreRunId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RestoreRunNode>(entity =>
        {
            entity.HasIndex(x => new { x.RestoreRunId, x.CitusGroupId }).IsUnique();
            entity.HasIndex(x => new { x.TargetAgentId, x.Status });
            entity.HasIndex(x => new { x.RestoreRunId, x.Status });
            entity.Property(x => x.TargetInstanceId).HasMaxLength(255);
            entity.Property(x => x.ExpectedSystemIdentifier).HasMaxLength(32);
            entity.Property(x => x.TargetHost).HasMaxLength(255);
            entity.Property(x => x.CurrentPhase).HasMaxLength(64);
            entity.Property(x => x.ValidationStatus).HasMaxLength(64);
            entity.Property(x => x.SafeError).HasMaxLength(2000);
            entity.Property(x => x.Status).HasDefaultValue(NodeOperationStatus.Pending);
            entity.Property(x => x.RecoveryTargetReached).HasDefaultValue(false);
            entity.Property(x => x.Promoted).HasDefaultValue(false);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.RestoreRun).WithMany(x => x.Nodes).HasForeignKey(x => x.RestoreRunId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.SourceBackupSet).WithMany().HasForeignKey(x => x.SourceBackupSetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.TargetAgent).WithMany().HasForeignKey(x => x.TargetAgentId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupAgentRegistration>(entity =>
        {
            entity.HasIndex(x => x.HostId).IsUnique();
            entity.HasIndex(x => x.HostIdentityHash).IsUnique();
            entity.HasIndex(x => new { x.IsRevoked, x.LastHeartbeatAt });
            entity.Property(x => x.HostId).HasMaxLength(255);
            entity.Property(x => x.HostIdentityHash).HasMaxLength(128);
            entity.Property(x => x.AgentVersion).HasMaxLength(64);
            entity.Property(x => x.RestoreAuthorizationKeyId).HasMaxLength(128);
            entity.Property(x => x.OperatingSystem).HasMaxLength(255);
            entity.Property(x => x.IsRevoked).HasDefaultValue(false);
        });

        // Certificates and heartbeat history are persisted deliberately: both are security/audit
        // evidence named by the Phase 1 domain contract, not accidental convention entities.
        builder.Entity<BackupAgentCertificate>(entity =>
        {
            entity.HasIndex(x => x.Thumbprint).IsUnique();
            entity.HasIndex(x => new { x.AgentId, x.ExpiresAt });
            entity.Property(x => x.Thumbprint).HasMaxLength(128);
            entity.HasOne(x => x.Agent).WithMany(x => x.Certificates).HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupAgentInstance>(entity =>
        {
            entity.HasIndex(x => new { x.AgentId, x.InstanceId }).IsUnique();
            entity.HasIndex(x => new { x.SystemIdentifier, x.TimelineId });
            entity.Property(x => x.InstanceId).HasMaxLength(255);
            entity.Property(x => x.DataDirectoryHash).HasMaxLength(128);
            entity.Property(x => x.SystemIdentifier).HasMaxLength(32);
            entity.HasOne(x => x.Agent).WithMany(x => x.Instances).HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupAgentJob>(entity =>
        {
            entity.HasIndex(x => new { x.AgentId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => x.Nonce).IsUnique();
            entity.HasIndex(x => new { x.AgentId, x.Status, x.LeaseExpiresAt });
            entity.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
            entity.HasIndex(x => new { x.Operation, x.BackupRunNodeId, x.IssuedAt });
            entity.Property(x => x.IdempotencyKey).HasMaxLength(255);
            entity.Property(x => x.Nonce).HasMaxLength(255);
            entity.Property(x => x.LeaseOwner).HasMaxLength(255);
            entity.Property(x => x.SafeError).HasMaxLength(2000);
            entity.Property(x => x.EncryptedDiagnosticReference).HasMaxLength(1000);
            entity.Property(x => x.PayloadSchemaVersion).HasDefaultValue(1);
            entity.Property(x => x.Status).HasDefaultValue(NodeOperationStatus.Pending);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.Agent).WithMany(x => x.Jobs).HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.AgentInstance).WithMany().HasForeignKey(x => x.AgentInstanceId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupAgentJobAttempt>(entity =>
        {
            entity.HasIndex(x => new { x.JobId, x.AttemptNumber }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.HeartbeatAt });
            entity.Property(x => x.SafeError).HasMaxLength(2000);
            entity.Property(x => x.Status).HasDefaultValue(NodeOperationStatus.Pending);
            entity.HasOne(x => x.Job).WithMany(x => x.Attempts).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupAgentHeartbeat>(entity =>
        {
            entity.HasIndex(x => new { x.AgentId, x.RecordedAt });
            entity.HasOne(x => x.Agent).WithMany(x => x.Heartbeats).HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BackupAgentEnrollmentToken>(entity =>
        {
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => new { x.ExpiresAt, x.UsedAt, x.RevokedAt });
            entity.Property(x => x.TokenHash).HasMaxLength(64);
        });

        builder.Entity<BackupAgentRequestNonce>(entity =>
        {
            entity.HasIndex(x => new { x.AgentId, x.NonceHash }).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
            entity.Property(x => x.NonceHash).HasMaxLength(64);
            entity.HasOne(x => x.Agent).WithMany(x => x.RequestNonces).HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RestoreDrillEnvironmentProfile>(entity =>
        {
            entity.HasIndex(x => new { x.IsEnabled, x.NextRunAt });
            entity.HasIndex(x => new { x.SourceClusterId, x.TargetClusterId, x.Name }).IsUnique();
            entity.Property(x => x.Name).HasMaxLength(200);
            entity.Property(x => x.ManifestSha256).HasMaxLength(64);
            entity.Property(x => x.TopologyFingerprint).HasMaxLength(64);
            entity.Property(x => x.TimeZoneId).HasMaxLength(100);
            entity.Property(x => x.CleanupAdapter).HasMaxLength(80);
            entity.Property(x => x.CleanupConfigurationProfileId).HasMaxLength(200);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.SourceCluster).WithMany().HasForeignKey(x => x.SourceClusterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.TargetCluster).WithMany().HasForeignKey(x => x.TargetClusterId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RestoreDrillRun>(entity =>
        {
            entity.HasIndex(x => new { x.ProfileId, x.ScheduledFor }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
            entity.Property(x => x.ManifestSha256).HasMaxLength(64);
            entity.Property(x => x.TopologyFingerprint).HasMaxLength(64);
            entity.Property(x => x.EnginePlanSha256).HasMaxLength(64);
            entity.Property(x => x.CleanupAdapter).HasMaxLength(80);
            entity.Property(x => x.CleanupConfigurationProfileId).HasMaxLength(200);
            entity.Property(x => x.EngineResultSha256).HasMaxLength(64);
            entity.Property(x => x.PendingFailureCode).HasMaxLength(80);
            entity.Property(x => x.CleanupRequestSha256).HasMaxLength(64);
            entity.Property(x => x.CleanupEvidenceSha256).HasMaxLength(64);
            entity.Property(x => x.ReportSha256).HasMaxLength(64);
            entity.Property(x => x.SafeErrorCode).HasMaxLength(80);
            entity.Property(x => x.LeaseOwner).HasMaxLength(200);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne(x => x.Profile).WithMany(x => x.Runs).HasForeignKey(x => x.ProfileId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.RestoreRun).WithMany().HasForeignKey(x => x.RestoreRunId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RestoreDrillResource>(entity =>
        {
            entity.HasIndex(x => new { x.RestoreDrillRunId, x.ResourceType, x.ProviderResourceId }).IsUnique();
            entity.HasIndex(x => x.IdempotencyToken).IsUnique();
            entity.Property(x => x.ResourceType).HasMaxLength(80);
            entity.Property(x => x.ProviderResourceId).HasMaxLength(500);
            entity.Property(x => x.OwnershipToken).HasMaxLength(200);
            entity.Property(x => x.IdempotencyToken).HasMaxLength(200);
            entity.Property(x => x.SafeErrorCode).HasMaxLength(80);
            entity.HasOne(x => x.RestoreDrillRun).WithMany(x => x.Resources).HasForeignKey(x => x.RestoreDrillRunId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<RecoveryRetentionPolicy>(entity =>
        {
            entity.HasIndex(x => new { x.ClusterId, x.RepositoryProfileId, x.RepositoryId, x.Stanza, x.Revision }).IsUnique();
            entity.Property(x => x.RepositoryId).HasMaxLength(255);
            entity.Property(x => x.Stanza).HasMaxLength(255);
            entity.Property(x => x.PolicyHash).HasMaxLength(64);
            entity.HasOne<ClusterProfile>().WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PhysicalRepositoryProfile>().WithMany().HasForeignKey(x => x.RepositoryProfileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RecoveryRetentionPlan>(entity =>
        {
            entity.HasIndex(x => x.PlanHash).IsUnique();
            entity.HasIndex(x => new { x.RepositoryId, x.Stanza, x.Status });
            entity.Property(x => x.RepositoryId).HasMaxLength(255);
            entity.Property(x => x.Stanza).HasMaxLength(255);
            entity.Property(x => x.PlanHash).HasMaxLength(64);
            entity.Property(x => x.InventoryFingerprint).HasMaxLength(64);
            entity.Property(x => x.AuthorizationHash).HasMaxLength(64);
            entity.Property(x => x.SafeErrorCode).HasMaxLength(128);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<RecoveryRetentionPolicy>().WithMany().HasForeignKey(x => x.PolicyId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RecoveryPointProtection>(entity =>
        {
            entity.HasIndex(x => new { x.RecoveryPointId, x.Kind, x.ReleasedAt });
            entity.Property(x => x.Reason).HasMaxLength(1000);
            entity.Property(x => x.ReleaseReason).HasMaxLength(1000);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<ClusterRecoveryPoint>().WithMany().HasForeignKey(x => x.RecoveryPointId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
