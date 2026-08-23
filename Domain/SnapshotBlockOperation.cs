namespace CitusManager.Domain;

public enum SnapshotBlockPhase { Starting, Active, Releasing, Inactive, Uncertain }

public sealed class SnapshotBlockOperation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public Guid RunId { get; set; }
    public string OwnerInstanceId { get; set; } = string.Empty;
    public string InputHash { get; set; } = string.Empty;
    public SnapshotBlockPhase Phase { get; set; } = SnapshotBlockPhase.Starting;
    public int? RequestorPid { get; set; }
    public int? WorkerPid { get; set; }
    public DateTimeOffset? BlockStartTime { get; set; }
    public int TimeoutMilliseconds { get; set; }
    public int? NodeCount { get; set; }
    public DateTimeOffset HeartbeatAt { get; set; }
    public DateTimeOffset DeadlineAt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public Guid ActorId { get; set; }
    public string? SafeError { get; set; }
    public int Version { get; set; }
}

public sealed class SnapshotBlockEmergencyChallenge
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClusterId { get; set; }
    public Guid? RunId { get; set; }
    public Guid ActorId { get; set; }
    public string StatusHash { get; set; } = string.Empty;
    public string ConfirmationHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
