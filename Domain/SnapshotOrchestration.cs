namespace CitusManager.Domain;

public enum SnapshotOrchestrationPhase
{
    Preparing = 0,
    Prepared = 1,
    Blocking = 2,
    Creating = 3,
    BlockReleased = 4,
    WaitingForCompletion = 5,
    CommittingManifest = 6,
    SnapshotSetValidated = 7,
    Incomplete = 8,
    BlockReleaseUncertain = 9
}

public enum SnapshotCreateAttemptPhase
{
    Prepared = 0,
    CreateAttemptFenced = 1,
    Acknowledged = 2,
    Completed = 3,
    Incomplete = 4,
    Deleted = 5,
    Uncertain = 6
}

/// <summary>Immutable durable plan and adoption state for one coordinated snapshot backup run.</summary>
public sealed class SnapshotOrchestrationRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BackupRunId { get; set; }
    public BackupRun? BackupRun { get; set; }
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public Guid ProviderProfileId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string TopologyFingerprint { get; set; } = string.Empty;
    public string PlanJson { get; set; } = string.Empty;
    public string PlanInputHash { get; set; } = string.Empty;
    public SnapshotOrchestrationPhase Phase { get; set; } = SnapshotOrchestrationPhase.Preparing;
    public string? ManifestPath { get; set; }
    public string? ManifestSha256 { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset HeartbeatAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? SafeError { get; set; }
    public int Version { get; set; }
    public List<SnapshotCreateAttempt> Attempts { get; set; } = [];
}

/// <summary>
/// AWS and similar providers have no native create idempotency token. CreateAttemptFenced is persisted
/// before the mutating call. Once reached, adoption may only lookup/inspect the same token.
/// </summary>
public sealed class SnapshotCreateAttempt
{
    public long Id { get; set; }
    public Guid SnapshotOrchestrationRunId { get; set; }
    public SnapshotOrchestrationRun? SnapshotOrchestrationRun { get; set; }
    public int CitusGroupId { get; set; }
    public long CitusNodeId { get; set; }
    public Guid RequestId { get; set; }
    public string ConsistencyGroupId { get; set; } = string.Empty;
    public string RequestToken { get; set; } = string.Empty;
    public string InputHash { get; set; } = string.Empty;
    public string PreparedJson { get; set; } = string.Empty;
    public string? AcknowledgementJson { get; set; }
    public string? ObservationJson { get; set; }
    public SnapshotCreateAttemptPhase Phase { get; set; } = SnapshotCreateAttemptPhase.Prepared;
    public DateTimeOffset PreparedAt { get; set; }
    public DateTimeOffset? CreateAttemptFencedAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? SafeError { get; set; }
    public int Version { get; set; }
}
