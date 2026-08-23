namespace CitusManager.Domain;

public enum RestoreDrillStatus
{
    Queued, Running, CleaningUp, Succeeded, Failed, Cancelled, RecoveryRequired
}

public enum RestoreDrillCleanupStatus { Pending, Running, Succeeded, RecoveryRequired }

/// <summary>Versioned, explicitly acknowledged definition of one isolated recovery environment.</summary>
public sealed class RestoreDrillEnvironmentProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public int ProfileVersion { get; set; } = 1;
    public Guid SourceClusterId { get; set; }
    public ClusterProfile? SourceCluster { get; set; }
    public Guid TargetClusterId { get; set; }
    public ClusterProfile? TargetCluster { get; set; }
    public BackupEngine Engine { get; set; }
    public Guid BackupRunId { get; set; }
    public Guid? RecoveryPointId { get; set; }
    public string ManifestSha256 { get; set; } = string.Empty;
    public string TopologyFingerprint { get; set; } = string.Empty;
    public string EnginePlanJson { get; set; } = "{}";
    public bool NetworkIsolated { get; set; }
    public string CleanupAdapter { get; set; } = string.Empty;
    public string CleanupConfigurationProfileId { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public Guid? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public BackupScheduleUnit ScheduleUnit { get; set; } = BackupScheduleUnit.Week;
    public int ScheduleInterval { get; set; } = 1;
    public int MinuteOfHour { get; set; }
    public TimeOnly RunAtLocalTime { get; set; } = new(2, 0);
    public DayOfWeek RunOnDayOfWeek { get; set; } = DayOfWeek.Sunday;
    public int RunOnDayOfMonth { get; set; } = 1;
    public string TimeZoneId { get; set; } = "UTC";
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastScheduledAt { get; set; }
    public int MaxEvidenceAgeDays { get; set; } = 30;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Version { get; set; }
    public List<RestoreDrillRun> Runs { get; set; } = [];
}

public sealed class RestoreDrillRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProfileId { get; set; }
    public RestoreDrillEnvironmentProfile? Profile { get; set; }
    public int ProfileVersion { get; set; }
    public Guid SourceClusterId { get; set; }
    public Guid TargetClusterId { get; set; }
    public BackupEngine Engine { get; set; }
    public Guid BackupRunId { get; set; }
    public Guid? RecoveryPointId { get; set; }
    public string ManifestSha256 { get; set; } = string.Empty;
    public string TopologyFingerprint { get; set; } = string.Empty;
    public string EnginePlanJson { get; set; } = "{}";
    public string EnginePlanSha256 { get; set; } = string.Empty;
    public string CleanupAdapter { get; set; } = string.Empty;
    public string CleanupConfigurationProfileId { get; set; } = string.Empty;
    public Guid? RestoreRunId { get; set; }
    public RestoreRun? RestoreRun { get; set; }
    public RestoreDrillStatus Status { get; set; } = RestoreDrillStatus.Queued;
    public RestoreDrillCleanupStatus CleanupStatus { get; set; } = RestoreDrillCleanupStatus.Pending;
    public string CurrentPhase { get; set; } = "Queued";
    public DateTimeOffset ScheduledFor { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public bool MutationStarted { get; set; }
    public bool ValidationPassed { get; set; }
    public string? EngineResultJson { get; set; }
    public string? EngineResultSha256 { get; set; }
    public string? PendingFailureCode { get; set; }
    public bool PendingCancellation { get; set; }
    public string? CleanupRequestJson { get; set; }
    public string? CleanupRequestSha256 { get; set; }
    public string? CleanupEvidenceJson { get; set; }
    public string? CleanupEvidenceSha256 { get; set; }
    public string? ReportJson { get; set; }
    public string? ReportSha256 { get; set; }
    public string? SafeErrorCode { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public int Version { get; set; }
    public List<RestoreDrillResource> Resources { get; set; } = [];
}

/// <summary>Only resources with matching ownership token may be deleted by cleanup.</summary>
public sealed class RestoreDrillResource
{
    public long Id { get; set; }
    public Guid RestoreDrillRunId { get; set; }
    public RestoreDrillRun? RestoreDrillRun { get; set; }
    public string ResourceType { get; set; } = string.Empty;
    public string ProviderResourceId { get; set; } = string.Empty;
    public string OwnershipToken { get; set; } = string.Empty;
    public string IdempotencyToken { get; set; } = string.Empty;
    public bool DeleteConfirmed { get; set; }
    public string? SafeErrorCode { get; set; }
}
