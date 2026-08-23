using System.Text.Json.Serialization;

namespace CitusManager.Domain;

public enum BackupScheduleUnit
{
    Hour,
    Day,
    Week,
    Month
}

public enum BackupSubjectKind
{
    Coordinator,
    Worker
}

public enum BackupEngine
{
    LogicalPortable = 0,
    PhysicalPitr = 1,
    CoordinatedSnapshot = 2
}

public enum BackupOperationKind
{
    LogicalExport = 0,
    PhysicalBaseBackupRefresh = 1,
    ClusterRecoveryPoint = 2,
    CoordinatedSnapshot = 3
}

public enum BackupConsistencyClass
{
    BestEffortLogical = 0,
    QuiescedLogical = 1,
    ClusterRestorePoint = 2,
    ClusterChangeBlockedSnapshot = 3
}

public enum BackupRestorability
{
    Unknown = 0,
    Incomplete = 1,
    ArtifactValidated = 2,
    RecoverySetValidated = 3,
    RestoreDrillPassed = 4,
    Invalid = 5,
    Expired = 6
}

public enum NodeOperationStatus
{
    Pending = 0,
    Leased = 1,
    Running = 2,
    WaitingForWal = 3,
    Succeeded = 4,
    Failed = 5,
    Cancelled = 6,
    Orphaned = 7
}

public enum PhysicalBackupType
{
    Full = 0,
    Differential = 1,
    Incremental = 2
}

public enum BackupSourcePreference
{
    PrimaryOnly = 0,
    PreferStandby = 1,
    StandbyOnly = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RepositoryManagementMode
{
    ExternalRetention = 0,
    ManagerControlled = 1
}

public enum LogicalArtifactMode
{
    CustomStream = 0,
    ParallelDirectory = 1
}

public enum LogicalConsistencyMode
{
    OnlineBestEffort = 0,
    QuiescedWrites = 1
}

public enum GlobalsConflictPolicy
{
    SkipGlobals = 0,
    FailOnConflict = 1
}

public enum StorageType
{
    Local,
    S3Compatible,
    GoogleDrive
}

public enum NotificationType
{
    Email,
    Telegram
}

[Flags]
public enum NotificationEvent
{
    None = 0,
    BackupSucceeded = 1,
    BackupPartial = 2,
    BackupFailed = 4,
    RestoreSucceeded = 8,
    RestoreFailed = 16
}

public sealed class BackupTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public int Version { get; set; } = 1;
    public bool IsEnabled { get; set; } = true;
    public BackupScheduleUnit ScheduleUnit { get; set; } = BackupScheduleUnit.Day;
    public int ScheduleInterval { get; set; } = 1;
    public int MinuteOfHour { get; set; }
    public TimeOnly RunAtLocalTime { get; set; } = new(2, 0);
    public DayOfWeek RunOnDayOfWeek { get; set; } = DayOfWeek.Sunday;
    public int RunOnDayOfMonth { get; set; } = 1;
    public string TimeZoneId { get; set; } = "UTC";
    public int RetryCount { get; set; } = 3;
    public int RetentionMaxAgeDays { get; set; } = 30;
    public int RetentionMinBackups { get; set; } = 3;
    public int RetentionMaxBackups { get; set; } = 30;
    public bool EncryptionEnabled { get; set; } = true;
    public long ObjectSizeBytes { get; set; } = 256L * 1024 * 1024;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<BackupTemplateStorage> Storages { get; set; } = [];
    public List<BackupTemplateNotification> Notifications { get; set; } = [];
}

public sealed class ClusterBackupPolicy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public Guid? SourceTemplateId { get; set; }
    public BackupTemplate? SourceTemplate { get; set; }
    public int? SourceTemplateVersion { get; set; }
    public bool IsEnabled { get; set; }
    public BackupEngine Engine { get; set; } = BackupEngine.LogicalPortable;
    public LogicalArtifactMode LogicalArtifactMode { get; set; } = LogicalArtifactMode.CustomStream;
    public LogicalConsistencyMode LogicalConsistencyMode { get; set; } = LogicalConsistencyMode.OnlineBestEffort;
    public int LogicalDumpJobs { get; set; } = 1;
    public int LogicalRestoreJobs { get; set; } = 4;
    public bool IncludeGlobals { get; set; }
    public bool IncludeRolePasswords { get; set; }
    public Guid? PhysicalRepositoryProfileId { get; set; }
    public PhysicalRepositoryProfile? PhysicalRepositoryProfile { get; set; }
    public BackupSourcePreference SourcePreference { get; set; } = BackupSourcePreference.PrimaryOnly;
    public int MaxConcurrentNodeBackups { get; set; } = 2;
    public int MaxConcurrentNodeBackupsPerHost { get; set; } = 1;
    public int? PerNodeProcessMax { get; set; }
    public long? PerNodeBandwidthLimitBytesPerSecond { get; set; }
    public int WalArchiveWaitSeconds { get; set; } = 300;
    public int RecoveryPointIntervalMinutes { get; set; } = 60;
    public PhysicalBackupType ScheduledPhysicalBackupType { get; set; } = PhysicalBackupType.Full;
    public Guid? SnapshotProviderProfileId { get; set; }
    public SnapshotProviderProfile? SnapshotProviderProfile { get; set; }
    public int SnapshotBlockTimeoutMs { get; set; } = 60_000;
    public int SnapshotCreateSafetyMarginMs { get; set; } = 10_000;
    public bool ScheduledRestoreDrillEnabled { get; set; }
    public int RestoreDrillMaxAgeDays { get; set; } = 30;
    public BackupSubjectKind SubjectKind { get; set; } = BackupSubjectKind.Coordinator;
    public BackupScheduleUnit ScheduleUnit { get; set; } = BackupScheduleUnit.Day;
    public int ScheduleInterval { get; set; } = 1;
    public int MinuteOfHour { get; set; }
    public TimeOnly RunAtLocalTime { get; set; } = new(2, 0);
    public DayOfWeek RunOnDayOfWeek { get; set; } = DayOfWeek.Sunday;
    public int RunOnDayOfMonth { get; set; } = 1;
    public string TimeZoneId { get; set; } = "UTC";
    public int RetryCount { get; set; } = 3;
    public int RetentionMaxAgeDays { get; set; } = 30;
    public int RetentionMinBackups { get; set; } = 3;
    public int RetentionMaxBackups { get; set; } = 30;
    public bool EncryptionEnabled { get; set; } = true;
    public long ObjectSizeBytes { get; set; } = 256L * 1024 * 1024;
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastScheduledAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
    public List<ClusterBackupPolicyStorage> Storages { get; set; } = [];
    public List<ClusterBackupPolicyNotification> Notifications { get; set; } = [];
}

public sealed class PhysicalRepositoryProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string RepositoryId { get; set; } = string.Empty;
    public string? StanzaNamingRule { get; set; }
    public RepositoryManagementMode ManagementMode { get; set; } = RepositoryManagementMode.ExternalRetention;
    public string? MinimumProviderVersion { get; set; }
    public bool RequiredEncryption { get; set; } = true;
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
    public List<ClusterBackupPolicy> Policies { get; set; } = [];
}

public sealed class SnapshotProviderProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string? ConfigurationProfileId { get; set; }
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
    public List<ClusterBackupPolicy> Policies { get; set; } = [];
}

public sealed class StorageProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public StorageType Type { get; set; }
    public int CurrentVersion { get; set; } = 1;
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<StorageProfileVersion> Versions { get; set; } = [];
}

public sealed class StorageProfileVersion
{
    public long Id { get; set; }
    public Guid StorageProfileId { get; set; }
    public StorageProfile? StorageProfile { get; set; }
    public int Version { get; set; }
    public StorageType Type { get; set; }
    public string? LocalSubdirectory { get; set; }
    public string? Endpoint { get; set; }
    public string? Bucket { get; set; }
    public string? Region { get; set; }
    public string? ObjectPrefix { get; set; }
    public string? ProtectedAccessKey { get; set; }
    public string? ProtectedSecretKey { get; set; }
    public string? GoogleDriveFolderId { get; set; }
    public string? ProtectedGoogleClientId { get; set; }
    public string? ProtectedGoogleClientSecret { get; set; }
    public string? ProtectedGoogleRefreshToken { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class NotificationProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public NotificationType Type { get; set; }
    public int CurrentVersion { get; set; } = 1;
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<NotificationProfileVersion> Versions { get; set; } = [];
}

public sealed class NotificationProfileVersion
{
    public long Id { get; set; }
    public Guid NotificationProfileId { get; set; }
    public NotificationProfile? NotificationProfile { get; set; }
    public int Version { get; set; }
    public NotificationType Type { get; set; }
    public string? SmtpHost { get; set; }
    public int? SmtpPort { get; set; }
    public bool SmtpUseTls { get; set; } = true;
    public string? SmtpFrom { get; set; }
    public string? SmtpUsername { get; set; }
    public string? ProtectedSmtpPassword { get; set; }
    public string? EmailRecipientsJson { get; set; }
    public string? ProtectedTelegramBotToken { get; set; }
    public string? TelegramTargetsJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ClusterBackupPolicyStorage
{
    public Guid PolicyId { get; set; }
    public ClusterBackupPolicy? Policy { get; set; }
    public Guid StorageProfileId { get; set; }
    public StorageProfile? StorageProfile { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public sealed class BackupTemplateStorage
{
    public Guid TemplateId { get; set; }
    public BackupTemplate? Template { get; set; }
    public Guid StorageProfileId { get; set; }
    public StorageProfile? StorageProfile { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public sealed class BackupTemplateNotification
{
    public Guid TemplateId { get; set; }
    public BackupTemplate? Template { get; set; }
    public Guid NotificationProfileId { get; set; }
    public NotificationProfile? NotificationProfile { get; set; }
    public NotificationEvent Events { get; set; } = NotificationEvent.BackupSucceeded |
                                                   NotificationEvent.BackupPartial |
                                                   NotificationEvent.BackupFailed |
                                                   NotificationEvent.RestoreFailed;
    public bool IsEnabled { get; set; } = true;
}

public sealed class ClusterBackupPolicyNotification
{
    public Guid PolicyId { get; set; }
    public ClusterBackupPolicy? Policy { get; set; }
    public Guid NotificationProfileId { get; set; }
    public NotificationProfile? NotificationProfile { get; set; }
    public NotificationEvent Events { get; set; } = NotificationEvent.BackupSucceeded |
                                                   NotificationEvent.BackupPartial |
                                                   NotificationEvent.BackupFailed |
                                                   NotificationEvent.RestoreFailed;
    public bool IsEnabled { get; set; } = true;
}
