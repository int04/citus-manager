namespace CitusManager.Domain;

public sealed class MetricSample
{
    public long Id { get; set; }
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public required string Name { get; set; }
    public double Value { get; set; }
    public string LabelsJson { get; set; } = "{}";
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.UtcNow;
}

public enum RecoveryMetricObservationKind { BackupRun, NodeBackup, RestoreRun, WalCoverage }

/// <summary>Append-only, idempotent metric fact. Source workflow rows may be removed by retention.</summary>
public sealed class RecoveryMetricObservation
{
    public long Id { get; set; }
    public required string SourceKey { get; set; }
    public Guid SourceId { get; set; }
    public long? SourceNodeId { get; set; }
    public RecoveryMetricObservationKind Kind { get; set; }
    public Guid ClusterId { get; set; }
    public BackupEngine Engine { get; set; }
    public BackupOperationKind Operation { get; set; }
    public required string Status { get; set; }
    public int? CitusGroupId { get; set; }
    public string? BackupType { get; set; }
    public double? DurationSeconds { get; set; }
    public long Bytes { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public bool AppliedToAggregates { get; set; }
}

/// <summary>Bounded Prometheus sample state derived transactionally from append-only observations.</summary>
public sealed class RecoveryMetricAggregate
{
    public long Id { get; set; }
    public required string SeriesKey { get; set; }
    public Guid ComponentClusterId { get; set; }
    public required string Name { get; set; }
    public RecoveryMetricTypeCode Type { get; set; }
    public string Suffix { get; set; } = string.Empty;
    public string LabelsJson { get; set; } = "{}";
    public double Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public enum RecoveryMetricTypeCode { Counter, Gauge, Histogram }

public sealed class RecoverySweepCursor
{
    public required string Key { get; set; }
    public Guid? LastClusterId { get; set; }
    public int Offset { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }
}

public enum AlertSeverity { Info, Warning, Critical }
public enum AlertState { Open, Acknowledged, Resolved, Pending }

public sealed class AlertRecord
{
    public long Id { get; set; }
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public required string Fingerprint { get; set; }
    public required string Title { get; set; }
    public required string Detail { get; set; }
    public AlertSeverity Severity { get; set; }
    public AlertState State { get; set; } = AlertState.Open;
    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? LastNotifiedAt { get; set; }
    public int NotificationAttempts { get; set; }
    public int ActiveObservationCount { get; set; }
    public int RecoveryObservationCount { get; set; }
    public string EvidenceCode { get; set; } = string.Empty;
}

public enum BackupPhaseCode { Unknown, Discovering, CheckingProvider, BackingUp, ReadingProviderInventory, CapturingWalProbe, WaitingForWalArchive, Completed, Failed }
public enum RestorePhaseCode { Unknown, Restoring, StartingRecovery, WaitingForTarget, Validating, Completed, RecoveryRequired, Failed }
public enum NodePhaseCode { Unknown, Discovering, CheckingProvider, BackingUp, ReadingProviderInventory, CapturingWalProbe, WaitingForWalArchive, Restoring, StartingRecovery, WaitingForTarget, Validating, Completed, Failed }

public static class RecoveryPhaseCodes
{
    public const int SchemaVersion = 1;
    public static BackupPhaseCode Backup(string? value) => value switch
    {
        "DiscoverPhysicalTopology" or "PreparingSnapshots" => BackupPhaseCode.Discovering,
        "BackupNodes" or "CreatingSnapshots" => BackupPhaseCode.BackingUp,
        "WaitingForSnapshotCompletion" => BackupPhaseCode.ReadingProviderInventory,
        "RecoverySetValidated" or "SnapshotSetValidated" or "Succeeded" => BackupPhaseCode.Completed,
        "WaitingForWalArchive" => BackupPhaseCode.WaitingForWalArchive,
        "Failed" or "Incomplete" or "TopologyDrift" or "SnapshotFailed" => BackupPhaseCode.Failed,
        _ => BackupPhaseCode.Unknown
    };

    public static RestorePhaseCode Restore(string? value) => value switch
    {
        "Restoring" => RestorePhaseCode.Restoring,
        "StartingRecovery" => RestorePhaseCode.StartingRecovery,
        "WaitingForTarget" => RestorePhaseCode.WaitingForTarget,
        "ValidatingIsolated" => RestorePhaseCode.Validating,
        "ValidationPassed" or "TrafficReleased" or "Succeeded" => RestorePhaseCode.Completed,
        "RecoveryRequired" or "AddressReconciliationRecoveryRequired" or "TrafficReleaseRecoveryRequired" => RestorePhaseCode.RecoveryRequired,
        "Failed" or "ValidationFailed" => RestorePhaseCode.Failed,
        _ => RestorePhaseCode.Unknown
    };
}
