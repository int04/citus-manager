using System.ComponentModel.DataAnnotations;

namespace CitusManager.Contracts
{
    public enum BackupScheduleUnit { Hour, Day, Week, Month }
    public enum LogicalArtifactMode { CustomStream, ParallelDirectory }
    public enum LogicalConsistencyMode { OnlineBestEffort, QuiescedWrites }
    public enum GlobalsConflictPolicy { SkipGlobals, FailOnConflict }
    public enum BackupEngine { LogicalPortable, PhysicalPitr, CoordinatedSnapshot }
    public enum PhysicalBackupType { Full, Differential, Incremental }
    public enum BackupSourcePreference { PrimaryOnly, PreferStandby, StandbyOnly }

    public sealed record SaveBackupPolicyRequest
    {
        [Range(0, int.MaxValue)] public int? Version { get; init; }
        public bool Enabled { get; init; }
        public Guid? TemplateId { get; init; }
        [Range(1, 999)] public int Interval { get; init; } = 1;
        public BackupScheduleUnit Unit { get; init; } = BackupScheduleUnit.Day;
        [Range(0, 59)] public int Minute { get; init; }
        [Range(0, 23)] public int Hour { get; init; } = 2;
        [Range(0, 6)] public int? DayOfWeek { get; init; }
        [Range(1, 31)] public int? DayOfMonth { get; init; }
        [Required, MaxLength(100)] public string TimeZone { get; init; } = "UTC";
        [Range(0, 20)] public int RetryCount { get; init; } = 3;
        [Range(1, 36500)] public int RetentionDays { get; init; } = 30;
        [Range(1, 1000)] public int RetentionMinimum { get; init; } = 3;
        [Range(1, 1000)] public int RetentionMaximum { get; init; } = 30;
        public bool EncryptionEnabled { get; init; } = true;
        public LogicalArtifactMode LogicalArtifactMode { get; init; } = LogicalArtifactMode.CustomStream;
        public LogicalConsistencyMode LogicalConsistencyMode { get; init; } = LogicalConsistencyMode.OnlineBestEffort;
        [Range(1, 16)] public int LogicalDumpJobs { get; init; } = 1;
        [Range(1, 32)] public int LogicalRestoreJobs { get; init; } = 4;
        public bool IncludeGlobals { get; init; }
        public bool IncludeRolePasswords { get; init; }
        public BackupEngine Engine { get; init; } = BackupEngine.LogicalPortable;
        public Guid? PhysicalRepositoryProfileId { get; init; }
        public Guid? SnapshotProviderProfileId { get; init; }
        [Range(1000, 120000)] public int SnapshotBlockTimeoutMilliseconds { get; init; } = 60000;
        [Range(1000, 60000)] public int SnapshotCreateSafetyMarginMilliseconds { get; init; } = 10000;
        public PhysicalBackupType ScheduledPhysicalBackupType { get; init; } = PhysicalBackupType.Full;
        public BackupSourcePreference SourcePreference { get; init; } = BackupSourcePreference.PrimaryOnly;
        [Range(1, 50)] public int MaxConcurrentNodeBackups { get; init; } = 2;
        [Range(1, 16)] public int MaxConcurrentNodeBackupsPerHost { get; init; } = 1;
        [Range(1, 64)] public int? PerNodeProcessMax { get; init; }
        [Range(1, long.MaxValue)] public long? PerNodeBandwidthLimitBytesPerSecond { get; init; }
        [Range(1, 3600)] public int WalArchiveWaitSeconds { get; init; } = 300;
        [Range(1, 10080)] public int RecoveryPointIntervalMinutes { get; init; } = 60;
        public IReadOnlyList<Guid> StorageProfileIds { get; init; } = [];
        public IReadOnlyList<Guid> NotificationProfileIds { get; init; } = [];
    }

    public sealed record CreateBackupRunRequest
    {
        public PhysicalBackupType? PhysicalBackupType { get; init; }
        [Range(0, int.MaxValue)] public int? ExpectedPolicyVersion { get; init; }
    }

    public sealed record SetBackupPinnedRequest(bool Pinned);

    /// <summary>Explicit authorization for the cluster-wide, write-blocking restore-point operation.</summary>
    public sealed record CreateClusterRestorePointRequest
    {
        public Guid RequestId { get; init; }
        [Required, MaxLength(100)] public required string TypedConfirmation { get; init; }
    }

    public sealed record ClusterRestorePointCaptureResponse(
        Guid OperationId, Guid RequestId, string Status, string Name,
        string? CoordinatorLsn, long? DurationMilliseconds, string? SafeError);

    public sealed record PrepareSnapshotBlockEmergencyRequest(Guid? RunId);
    public sealed record ConfirmSnapshotBlockEmergencyRequest
    {
        public Guid ChallengeId { get; init; }
        [Required, MaxLength(255)] public required string TypedConfirmation { get; init; }
        public bool AcknowledgeUnownedBlock { get; init; }
    }

    public sealed record CreateRestoreRunRequest
    {
        public Guid? TargetClusterId { get; init; }
        [MaxLength(255)] public string? Host { get; init; }
        [Range(1, 65535)] public int? Port { get; init; }
        [MaxLength(63)] public string? Database { get; init; }
        [MaxLength(128)] public string? Username { get; init; }
        public string? Password { get; init; }
        [MaxLength(32)] public string? SslMode { get; init; }
        public bool MaintenanceAcknowledged { get; init; }
        public bool RestoreGlobals { get; init; }
        public GlobalsConflictPolicy GlobalsConflictPolicy { get; init; } = GlobalsConflictPolicy.SkipGlobals;
        [MaxLength(255)] public string? TypedConfirmation { get; init; }
    }

    /// <summary>Confirms that an Admin manually reconciled a partially mutated restore target.</summary>
    public sealed record ResolveRestoreRecoveryRequest
    {
        public bool ManualRecoveryCompleted { get; init; }
        [Required, MaxLength(36)] public required string TypedConfirmation { get; init; }
        [Required, MaxLength(2000)] public required string ResolutionNote { get; init; }
    }

    public sealed record BackupPolicyResponse(
        bool Enabled, Guid? TemplateId, int Interval, BackupScheduleUnit Unit, int Minute, int Hour,
        int? DayOfWeek, int? DayOfMonth, string TimeZone, int RetryCount, int RetentionDays,
        int RetentionMinimum, int RetentionMaximum, bool EncryptionEnabled,
        LogicalArtifactMode LogicalArtifactMode, LogicalConsistencyMode LogicalConsistencyMode, int LogicalDumpJobs, int LogicalRestoreJobs,
        bool IncludeGlobals, bool IncludeRolePasswords, BackupEngine Engine, Guid? PhysicalRepositoryProfileId,
        PhysicalBackupType ScheduledPhysicalBackupType, BackupSourcePreference SourcePreference,
        int MaxConcurrentNodeBackups, int MaxConcurrentNodeBackupsPerHost, int? PerNodeProcessMax,
        long? PerNodeBandwidthLimitBytesPerSecond, int WalArchiveWaitSeconds, int RecoveryPointIntervalMinutes,
        int Version, DateTimeOffset? NextRunAt,
        IReadOnlyList<Guid> StorageProfileIds, IReadOnlyList<Guid> NotificationProfileIds, bool IsConfigured)
    {
        public Guid? SnapshotProviderProfileId { get; init; }
        public int SnapshotBlockTimeoutMilliseconds { get; init; } = 60000;
        public int SnapshotCreateSafetyMarginMilliseconds { get; init; } = 10000;
    }

    public sealed record PhysicalBackupRunNodeResponse(
        int CitusGroupId, string LogicalRole, string SourceRole, string Status, string Phase,
        long ProcessedBytes, long? TotalBytes, int Attempt, string? BackupSetLabel, string? SafeError,
        DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);

    public sealed record PhysicalBackupSetResponse(
        Guid Id, int CitusGroupId, string Provider, string RepositoryName, string Stanza,
        string BackupSetLabel, string BackupType, string Origin, string Availability,
        string? UnavailableReason, DateTimeOffset StartedAt, DateTimeOffset CompletedAt,
        long? RepositorySizeBytes, DateTimeOffset LastObservedAt);

    public sealed record PhysicalStanzaHealthResponse(
        int CitusGroupId, string Provider, string RepositoryName, string Stanza, string Status,
        string? SafeReason, DateTimeOffset? LastObservedAt);

    public sealed record PhysicalBackupInventoryResponse(
        Guid ClusterId, string Classification, string RestorabilityStatus, int Page, int PageSize,
        int TotalCount, bool HasMore, IReadOnlyList<PhysicalBackupSetResponse> Sets,
        IReadOnlyList<PhysicalStanzaHealthResponse> Stanzas);

    public sealed record BackupTemplateSummaryResponse(
        Guid Id, string Name, int Version, string ScheduleSummary,
        BackupScheduleUnit Unit, int Interval, int Minute, int Hour, int DayOfWeek, int DayOfMonth,
        string TimeZone, int RetryCount, int RetentionDays, int RetentionMinimum, int RetentionMaximum,
        bool EncryptionEnabled, IReadOnlyList<Guid> StorageProfileIds, IReadOnlyList<Guid> NotificationProfileIds);
    public sealed record BackupProfileSummaryResponse(Guid Id, string Name, string Type, int Version, string Summary, bool IsHealthy);
    public sealed record BackupDestinationCopyResponse(Guid ProfileId, string Name, string Type, string Status, long BytesUploaded, string? SafeError);
    public sealed record BackupStepResponse(int Sequence, string Phase, string Status, string? Detail, long? CompletedUnits, long? TotalUnits, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);

    public sealed record BackupRunResponse(
        Guid Id, Guid ClusterId, string Trigger, string Status, string Phase, long BytesProcessed,
        long? SourceBytesEstimate, long? ArtifactBytes, double? BytesPerSecond, int ObjectsCompleted,
        int? ObjectsTotal, int Attempt, int? RetryCount, DateTimeOffset? RetryAt, bool IsPinned,
        string ConsistencyClass, string Restorability, bool ApplicationConsistent, string? SafeError, DateTimeOffset RequestedAt, DateTimeOffset? StartedAt,
        DateTimeOffset? CompletedAt, IReadOnlyList<BackupDestinationCopyResponse> Destinations,
        IReadOnlyList<BackupStepResponse> Steps)
    {
        public string Engine { get; init; } = "LogicalPortable";
        public string OperationKind { get; init; } = "LogicalExport";
        public string? PhysicalBackupType { get; init; }
        public IReadOnlyList<PhysicalBackupRunNodeResponse> PhysicalNodes { get; init; } = [];
        public int MandatoryGroupCount { get; init; }
        public int CompletedMandatoryGroupCount { get; init; }
        public double SnapshotCoveragePercent { get; init; }
    }

    public sealed record BackupProgressResponse(
        Guid Id, string Status, string Phase, long BytesProcessed, long? SourceBytesEstimate,
        long? ArtifactBytes, double? BytesPerSecond, int ObjectsCompleted, int? ObjectsTotal,
        int Attempt, int? RetryCount, DateTimeOffset? RetryAt, string ConsistencyClass, string Restorability, string? SafeError,
        DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
        IReadOnlyList<BackupDestinationCopyResponse> Destinations, IReadOnlyList<BackupStepResponse> Steps)
    {
        public string Engine { get; init; } = "LogicalPortable";
        public string OperationKind { get; init; } = "LogicalExport";
        public string? PhysicalBackupType { get; init; }
        public IReadOnlyList<PhysicalBackupRunNodeResponse> PhysicalNodes { get; init; } = [];
        public int MandatoryGroupCount { get; init; }
        public int CompletedMandatoryGroupCount { get; init; }
        public double SnapshotCoveragePercent { get; init; }
    }

    public sealed record RestoreStepResponse(int Sequence, string Phase, string Status, string? Detail, long? CompletedUnits, long? TotalUnits, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);

    public sealed record RestoreRunResponse(
        Guid Id, Guid BackupRunId, Guid SourceClusterId, Guid? TargetClusterId, string TargetDisplay,
        string Status, string Phase, long BytesProcessed, long? TotalBytes, double? BytesPerSecond,
        string? SafeError, DateTimeOffset RequestedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
        IReadOnlyList<RestoreStepResponse> Steps);

    public sealed record RestoreProgressResponse(
        Guid Id, string Status, string Phase, long BytesProcessed, long? TotalBytes,
        double? BytesPerSecond, string? SafeError, DateTimeOffset? StartedAt,
        DateTimeOffset? CompletedAt, IReadOnlyList<RestoreStepResponse> Steps);

    public sealed record BackupClusterPageResponse(
        ClusterResponse Cluster, BackupPolicyResponse Policy,
        IReadOnlyList<BackupTemplateSummaryResponse> Templates,
        IReadOnlyList<BackupProfileSummaryResponse> StorageProfiles,
        IReadOnlyList<BackupProfileSummaryResponse> NotificationProfiles,
        IReadOnlyList<PhysicalRepositoryProfileResponse> PhysicalRepositoryProfiles,
        PhysicalBackupInventoryResponse PhysicalInventory,
        IReadOnlyList<ClusterResponse> RestoreTargets,
        IReadOnlyList<BackupRunResponse> BackupRuns,
        IReadOnlyList<RestoreRunResponse> RestoreRuns);
}

namespace CitusManager.Services
{
    using CitusManager.Contracts;

    public interface IBackupService
    {
        Task<BackupClusterPageResponse?> GetClusterPageAsync(Guid clusterId, CancellationToken cancellationToken);
        Task<BackupRunResponse> CreateAsync(Guid clusterId, CreateBackupRunRequest request, Guid actorId, CancellationToken cancellationToken);
        Task<BackupRunResponse> CreatePhysicalAsync(Guid clusterId, CreateBackupRunRequest request, Guid actorId, CancellationToken cancellationToken);
        Task<PhysicalBackupInventoryResponse> GetPhysicalInventoryAsync(Guid clusterId, int page, int pageSize, CancellationToken cancellationToken);
        Task<BackupRunResponse> CancelAsync(Guid runId, Guid actorId, CancellationToken cancellationToken);
        Task<BackupProgressResponse?> GetProgressAsync(Guid runId, CancellationToken cancellationToken);
        Task<BackupPolicyResponse> SavePolicyAsync(Guid clusterId, SaveBackupPolicyRequest request, Guid actorId, CancellationToken cancellationToken);
        Task<BackupRunResponse> SetPinnedAsync(Guid runId, bool pinned, Guid actorId, CancellationToken cancellationToken);
        Task DeleteAsync(Guid runId, Guid actorId, CancellationToken cancellationToken);
    }

    public interface IRestoreService
    {
        Task<RestoreRunResponse> CreateAsync(Guid backupRunId, CreateRestoreRunRequest request, Guid actorId, CancellationToken cancellationToken);
        Task<RestoreRunResponse> CancelAsync(Guid runId, Guid actorId, CancellationToken cancellationToken);
        Task<RestoreRunResponse> ResolveRecoveryAsync(Guid runId, ResolveRestoreRecoveryRequest request, Guid actorId, CancellationToken cancellationToken);
        Task<RestoreProgressResponse?> GetProgressAsync(Guid runId, CancellationToken cancellationToken);
    }
}
