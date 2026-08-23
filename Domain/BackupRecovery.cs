namespace CitusManager.Domain;

public enum BackupArtifactKind
{
    LogicalArchive = 0,
    LogicalDirectoryFile = 1,
    GlobalsSql = 2,
    ClusterManifest = 3,
    NodeManifest = 4,
    ProviderInfo = 5,
    ValidationReport = 6,
    RestoreDrillReport = 7,
    DiagnosticLog = 8,
    SnapshotMetadata = 9,
    BackupLabel = 10,
    TablespaceMap = 11
}

public enum BackupAgentOperation
{
    DiscoverPostgresIdentity = 0,
    PgBackRestCheck = 1,
    PgBackRestInfo = 2,
    PgBackRestBackup = 3,
    CaptureWalCoverageProbe = 4,
    PgBackRestRestore = 5,
    StopPostgres = 6,
    StartPostgresRecovery = 7,
    PromoteOrResumeRecovery = 8,
    CreateSnapshot = 9,
    DeleteSnapshot = 10,
    PgBackRestVerify = 11,
    PrepareDataDirectory = 12,
    RestoreBackupSet = 13,
    ConfigureRecovery = 14,
    StartIsolated = 15,
    ObserveRecoveryTarget = 16,
    Promote = 17,
    Resume = 18,
    StopInstance = 19,
    SnapshotValidateAndStartIsolated = 20,
    RestoreDrillCleanup = 21,
    PgBackRestExpire = 22
}

public sealed class BackupRunNode
{
    public long Id { get; set; }
    public Guid BackupRunId { get; set; }
    public BackupRun? BackupRun { get; set; }
    public int CitusGroupId { get; set; }
    public int? CitusNodeId { get; set; }
    public string LogicalRole { get; set; } = string.Empty;
    public string SourceRole { get; set; } = string.Empty;
    public Guid? AgentId { get; set; }
    public string InstanceId { get; set; } = string.Empty;
    public string HostIdentityHash { get; set; } = string.Empty;
    public string SystemIdentifier { get; set; } = string.Empty;
    public int TimelineId { get; set; }
    public int PostgresMajor { get; set; }
    public string CitusVersion { get; set; } = string.Empty;
    public NodeOperationStatus Status { get; set; } = NodeOperationStatus.Pending;
    public string? CurrentPhase { get; set; }
    public long ProcessedBytes { get; set; }
    public long? TotalBytes { get; set; }
    public string? ProviderBackupSetId { get; set; }
    public string? ProviderStanza { get; set; }
    public string? BackupStartLsn { get; set; }
    public string? BackupStopLsn { get; set; }
    public string? WalCoverageProbeLsn { get; set; }
    public string? WalCoverageSegment { get; set; }
    public string? SafeError { get; set; }
    public string? DiagnosticJson { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int Version { get; set; }
}

public sealed class NodeBackupSet
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public int CitusGroupId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ProviderRepositoryId { get; set; } = string.Empty;
    public string ProviderStanza { get; set; } = string.Empty;
    public string ProviderBackupSetId { get; set; } = string.Empty;
    public PhysicalBackupType Type { get; set; } = PhysicalBackupType.Full;
    public string SystemIdentifier { get; set; } = string.Empty;
    public int TimelineId { get; set; }
    public int PostgresMajor { get; set; }
    public string BackupStartLsn { get; set; } = string.Empty;
    public string BackupStopLsn { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public long? RepositorySizeBytes { get; set; }
    public string ProviderMetadataJson { get; set; } = string.Empty;
    public NodeBackupSetOrigin Origin { get; set; } = NodeBackupSetOrigin.ManagerCreated;
    public bool IsCurrentlyAvailable { get; set; }
    public DateTimeOffset LastReconciledAt { get; set; }
    public List<ClusterRecoveryPointNode> RecoveryPointNodes { get; set; } = [];
    public List<NodeBackupSetReconciliationObservation> ReconciliationObservations { get; set; } = [];
}

public enum NodeBackupSetOrigin
{
    ManagerCreated = 0,
    ExternalInventory = 1
}

/// <summary>
/// Append-only provider observation. The original <see cref="NodeBackupSet"/> identity and
/// provider metadata remain immutable after ingestion; changing repository evidence is recorded here.
/// </summary>
public sealed class NodeBackupSetReconciliationObservation
{
    public long Id { get; set; }
    public Guid NodeBackupSetId { get; set; }
    public NodeBackupSet? NodeBackupSet { get; set; }
    public bool ExistsAtProvider { get; set; }
    public bool SystemIdentifierDrifted { get; set; }
    public bool TimelineDrifted { get; set; }
    public bool PostgresMajorDrifted { get; set; }
    public bool ArchiveRangeChanged { get; set; }
    public bool WalRangeChanged { get; set; }
    public bool WalGapDetected { get; set; }
    public string ObservedSystemIdentifier { get; set; } = string.Empty;
    public int ObservedTimelineId { get; set; }
    public int ObservedPostgresMajor { get; set; }
    public string? ArchiveStart { get; set; }
    public string? ArchiveStop { get; set; }
    public string? LsnStart { get; set; }
    public string? LsnStop { get; set; }
    public string ProviderObservationJson { get; set; } = string.Empty;
    public DateTimeOffset ObservedAt { get; set; }
}

/// <summary>Durable fair-scheduling state for one provider repository/stanza scope.</summary>
public sealed class PhysicalReconciliationScopeState
{
    public long Id { get; set; }
    public Guid ClusterId { get; set; }
    public int CitusGroupId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ProviderRepositoryId { get; set; } = string.Empty;
    public string ProviderStanza { get; set; } = string.Empty;
    public DateTimeOffset? LastAttemptedAt { get; set; }
    public DateTimeOffset? LastSucceededAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int ConsecutiveFailures { get; set; }
}

/// <summary>
/// Durable orchestration lease shared by every manager replica. Resource keys are opaque,
/// normalized hashes/identifiers and never contain repository credentials.
/// </summary>
public sealed class PhysicalBackupLease
{
    public long Id { get; set; }
    public string ResourceKey { get; set; } = string.Empty;
    public Guid OwnerRunId { get; set; }
    public string OwnerInstanceId { get; set; } = string.Empty;
    public DateTimeOffset AcquiredAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class ClusterRecoveryPoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClusterId { get; set; }
    public ClusterProfile? Cluster { get; set; }
    public Guid BackupRunId { get; set; }
    public BackupRun? BackupRun { get; set; }
    public string Name { get; set; } = string.Empty;
    public BackupEngine Engine { get; set; } = BackupEngine.LogicalPortable;
    public BackupConsistencyClass ConsistencyClass { get; set; } = BackupConsistencyClass.BestEffortLogical;
    public BackupRestorability Restorability { get; set; } = BackupRestorability.Unknown;
    public string CoordinatorRestorePointLsn { get; set; } = string.Empty;
    public string TopologyFingerprint { get; set; } = string.Empty;
    public int MandatoryGroupCount { get; set; }
    public int CoveredGroupCount { get; set; }
    public string ManifestJson { get; set; } = string.Empty;
    public string ManifestHmac { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ValidatedAt { get; set; }
    public DateTimeOffset? LastRestoreDrillAt { get; set; }
    public Guid? LastRestoreDrillRunId { get; set; }
    public string? LastRestoreDrillReportSha256 { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastReconciledAt { get; set; }
    public DateTimeOffset? NextReconcileAt { get; set; }
    public bool ReconciliationDegraded { get; set; }
    public string? ReconciliationReason { get; set; }
    public string? ReconciliationEvidenceJson { get; set; }
    public int ReconciliationFailureCount { get; set; }
    public int Version { get; set; }
    public List<ClusterRecoveryPointNode> Nodes { get; set; } = [];
}

public sealed class ClusterRecoveryPointNode
{
    public long Id { get; set; }
    public Guid RecoveryPointId { get; set; }
    public ClusterRecoveryPoint? RecoveryPoint { get; set; }
    public int CitusGroupId { get; set; }
    public Guid? NodeBackupSetId { get; set; }
    public NodeBackupSet? NodeBackupSet { get; set; }
    public string SystemIdentifier { get; set; } = string.Empty;
    public int TimelineId { get; set; }
    public string? WalCoverageProbeLsn { get; set; }
    public string? WalCoverageSegment { get; set; }
    public string? ProviderSnapshotId { get; set; }
}

public sealed class BackupArtifact
{
    public long Id { get; set; }
    public Guid BackupRunId { get; set; }
    public BackupRun? BackupRun { get; set; }
    public long? BackupRunNodeId { get; set; }
    public BackupRunNode? BackupRunNode { get; set; }
    public BackupArtifactKind Kind { get; set; } = BackupArtifactKind.LogicalArchive;
    public string RelativePath { get; set; } = string.Empty;
    public long PlainLength { get; set; }
    public long StoredLength { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string? ContentType { get; set; }
    public bool RequiredForRestore { get; set; }
    public string? EncryptionMetadataJson { get; set; }
}

public sealed class BackupAgentRegistration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string HostId { get; set; } = string.Empty;
    public string HostIdentityHash { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public string? RestoreAuthorizationKeyId { get; set; }
    public int? RestoreAuthorizationKeyVersion { get; set; }
    public string OperatingSystem { get; set; } = string.Empty;
    public string CapabilitiesJson { get; set; } = string.Empty;
    public bool IsRevoked { get; set; }
    public DateTimeOffset RegisteredAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public List<BackupAgentCertificate> Certificates { get; set; } = [];
    public List<BackupAgentInstance> Instances { get; set; } = [];
    public List<BackupAgentJob> Jobs { get; set; } = [];
    public List<BackupAgentHeartbeat> Heartbeats { get; set; } = [];
    public List<BackupAgentRequestNonce> RequestNonces { get; set; } = [];
}

public sealed class BackupAgentEnrollmentToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class BackupAgentRequestNonce
{
    public long Id { get; set; }
    public Guid AgentId { get; set; }
    public BackupAgentRegistration? Agent { get; set; }
    public string NonceHash { get; set; } = string.Empty;
    public DateTimeOffset SeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class BackupAgentCertificate
{
    public long Id { get; set; }
    public Guid AgentId { get; set; }
    public BackupAgentRegistration? Agent { get; set; }
    public string Thumbprint { get; set; } = string.Empty;
    public DateTimeOffset NotBefore { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class BackupAgentInstance
{
    public long Id { get; set; }
    public Guid AgentId { get; set; }
    public BackupAgentRegistration? Agent { get; set; }
    public string InstanceId { get; set; } = string.Empty;
    public int Port { get; set; }
    public string DataDirectoryHash { get; set; } = string.Empty;
    public string SystemIdentifier { get; set; } = string.Empty;
    public int PostgresMajor { get; set; }
    public int TimelineId { get; set; }
    public string CapabilitiesJson { get; set; } = string.Empty;
    public DateTimeOffset LastDiscoveredAt { get; set; }
}

public sealed class BackupAgentJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AgentId { get; set; }
    public BackupAgentRegistration? Agent { get; set; }
    public long? AgentInstanceId { get; set; }
    public long? BackupRunNodeId { get; set; }
    public BackupAgentInstance? AgentInstance { get; set; }
    public BackupAgentOperation Operation { get; set; }
    public int PayloadSchemaVersion { get; set; } = 1;
    public string PayloadJson { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public DateTimeOffset IssuedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public NodeOperationStatus Status { get; set; } = NodeOperationStatus.Pending;
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public long ProcessedBytes { get; set; }
    public long? TotalBytes { get; set; }
    public string? ResultJson { get; set; }
    public string? SafeError { get; set; }
    public string? EncryptedDiagnosticReference { get; set; }
    public int Version { get; set; }
    public List<BackupAgentJobAttempt> Attempts { get; set; } = [];
}

public sealed class BackupAgentJobAttempt
{
    public long Id { get; set; }
    public Guid JobId { get; set; }
    public BackupAgentJob? Job { get; set; }
    public int AttemptNumber { get; set; }
    public NodeOperationStatus Status { get; set; } = NodeOperationStatus.Pending;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? SafeError { get; set; }
    public string? ResultJson { get; set; }
}

public sealed class BackupAgentHeartbeat
{
    public long Id { get; set; }
    public Guid AgentId { get; set; }
    public BackupAgentRegistration? Agent { get; set; }
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
    public string StatusJson { get; set; } = string.Empty;
}

public sealed class RestoreRunNode
{
    public long Id { get; set; }
    public Guid RestoreRunId { get; set; }
    public RestoreRun? RestoreRun { get; set; }
    public int CitusGroupId { get; set; }
    public Guid SourceBackupSetId { get; set; }
    public NodeBackupSet? SourceBackupSet { get; set; }
    public Guid TargetAgentId { get; set; }
    public BackupAgentRegistration? TargetAgent { get; set; }
    public string TargetInstanceId { get; set; } = string.Empty;
    public string ExpectedSystemIdentifier { get; set; } = string.Empty;
    public int ExpectedTimelineId { get; set; }
    public string TargetHost { get; set; } = string.Empty;
    public int TargetPort { get; set; }
    public NodeOperationStatus Status { get; set; } = NodeOperationStatus.Pending;
    public string? CurrentPhase { get; set; }
    public long ProcessedBytes { get; set; }
    public long? TotalBytes { get; set; }
    public bool RecoveryTargetReached { get; set; }
    public bool Promoted { get; set; }
    public string? ValidationStatus { get; set; }
    public string? SafeError { get; set; }
    public int Version { get; set; }
}
