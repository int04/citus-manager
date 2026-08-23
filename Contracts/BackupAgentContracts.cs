using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using CitusManager.Domain;

namespace CitusManager.Contracts;

public enum BackupAgentCapability
{
    PostgreSqlIdentityRead = 0,
    PgBackRestRead = 1,
    PgBackRestBackup = 2,
    WalCoverageRead = 3,
    PgBackRestRestore = 4,
    PostgreSqlServiceControl = 5,
    StorageSnapshot = 6,
    WalSwitch = 7,
    RestoreDrillCleanup = 8,
    PgBackRestExpire = 9
}

public sealed record RestoreDrillCleanupAuthorizationV1(int SchemaVersion, string TokenId, string Purpose,
    string Operation, string BindingDigest, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string SignatureBase64);
public sealed record RestoreDrillCleanupAgentPayloadV1(int SchemaVersion, Guid DrillRunId, Guid RestoreRunId,
    string PlanHash, Guid TargetAgentId, string AgentInstanceId, string ServiceId,
    string ExpectedDataDirectoryHash, bool ResetDataDirectory, bool UnmountSnapshotStorage,
    RestoreDrillCleanupAuthorizationV1 Authorization);
public sealed record RestoreDrillCleanupAgentResultV1(int SchemaVersion, Guid DrillRunId, Guid RestoreRunId,
    string PlanHash, Guid TargetAgentId, string AgentInstanceId, string ServiceId,
    string DataDirectoryHash, bool ServiceStopped, bool StorageUnmounted, bool DataReset,
    string EvidenceCode, DateTimeOffset ObservedAt);

public sealed record CreateAgentEnrollmentTokenRequest(int LifetimeMinutes = 15);
public sealed record CreateAgentEnrollmentTokenResponse(string Token, DateTimeOffset ExpiresAt);

public sealed record EnrollBackupAgentRequest(
    [Required, MaxLength(255)] string HostId,
    [Required, MaxLength(1024)] string HostIdentity,
    [Required, MaxLength(64)] string AgentVersion,
    [Required, MaxLength(255)] string OperatingSystem,
    [Required] IReadOnlyList<BackupAgentCapability> Capabilities,
    [Required] string CertificateSigningRequestPem,
    [Required, MaxLength(512)] string EnrollmentToken)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record EnrollBackupAgentResponse(
    Guid AgentId,
    string CertificatePem,
    string CertificateThumbprint,
    DateTimeOffset ExpiresAt,
    int ProtocolSchemaVersion);

public sealed record RenewBackupAgentCertificateRequest(
    [Required] string CertificateSigningRequestPem,
    [Required, MaxLength(128)] string RequestNonce,
    DateTimeOffset RequestedAt)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record RegisterBackupAgentInstanceRequest(
    [Required, MaxLength(255)] string InstanceId,
    int Port,
    [Required, MaxLength(128)] string DataDirectoryHash,
    [Required, MaxLength(32)] string SystemIdentifier,
    int PostgresMajor,
    int TimelineId,
    [Required] IReadOnlyList<BackupAgentCapability> Capabilities,
    [Required, MaxLength(128)] string RequestNonce,
    DateTimeOffset RequestedAt)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record AcquireBackupAgentJobRequest(
    [Required, MaxLength(255)] string InstanceId,
    [Required, MaxLength(128)] string RequestNonce,
    DateTimeOffset RequestedAt,
    int WaitSeconds = 25)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record BackupAgentJobEnvelopeV1(
    int SchemaVersion,
    Guid JobId,
    BackupAgentOperation Operation,
    string IdempotencyKey,
    string Nonce,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset LeaseExpiresAt,
    JsonElement Payload);

public sealed record BackupAgentJobHeartbeatRequest(
    [Required, MaxLength(255)] string InstanceId,
    [Required, MaxLength(128)] string RequestNonce,
    [Required, MaxLength(128)] string JobNonce,
    DateTimeOffset RequestedAt,
    long ProcessedBytes,
    long? TotalBytes)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record BackupAgentJobResultRequest(
    [Required, MaxLength(255)] string InstanceId,
    [Required, MaxLength(128)] string RequestNonce,
    [Required, MaxLength(128)] string JobNonce,
    DateTimeOffset RequestedAt,
    NodeOperationStatus Status,
    JsonElement? Result,
    [MaxLength(2000)] string? SafeError)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record QueueBackupAgentJobRequest(
    Guid AgentId,
    long? AgentInstanceId,
    BackupAgentOperation Operation,
    int PayloadSchemaVersion,
    JsonElement Payload,
    [Required, MaxLength(255)] string IdempotencyKey,
    int LifetimeMinutes = 10)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }
}

public sealed record DiscoverPostgresIdentityPayloadV1(
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("expectedDataDirectoryHash")] string ExpectedDataDirectoryHash);

public sealed record DiscoverPostgresTablespaceResultV1(
    [property: JsonPropertyName("oid")] uint Oid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("locationHash")] string LocationHash);

public sealed record DiscoverPostgresIdentityResultV1(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("dataDirectoryHash")] string DataDirectoryHash,
    [property: JsonPropertyName("systemIdentifier")] string SystemIdentifier,
    [property: JsonPropertyName("timelineId")] int TimelineId,
    [property: JsonPropertyName("postgresMajor")] int PostgresMajor,
    [property: JsonPropertyName("isInRecovery")] bool IsInRecovery,
    [property: JsonPropertyName("serverPort")] int ServerPort,
    [property: JsonPropertyName("tablespaces")] IReadOnlyList<DiscoverPostgresTablespaceResultV1> Tablespaces,
    [property: JsonPropertyName("acceptingQueries")] bool AcceptingQueries,
    [property: JsonPropertyName("observedAt")] DateTimeOffset ObservedAt,
    [property: JsonPropertyName("replicationLagBytes")] long? ReplicationLagBytes = null);

public sealed record PgBackRestJobPayloadV1(
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("repositoryId")] string RepositoryId,
    [property: JsonPropertyName("stanza")] string Stanza,
    [property: JsonPropertyName("minimumProviderVersion")] string? MinimumProviderVersion,
    [property: JsonPropertyName("requiredEncryption")] bool RequiredEncryption,
    [property: JsonPropertyName("backupType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BackupType = null,
    [property: JsonPropertyName("expectedBackupLabels"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ExpectedBackupLabels = null,
    [property: JsonPropertyName("expectedSystemIdentifier"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedSystemIdentifier = null,
    [property: JsonPropertyName("expectedTimelineId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExpectedTimelineId = null,
    [property: JsonPropertyName("expectedPostgresMajor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExpectedPostgresMajor = null);

public sealed record PgBackRestExpirePayloadV1(
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("repositoryId")] string RepositoryId,
    [property: JsonPropertyName("stanza")] string Stanza,
    [property: JsonPropertyName("minimumProviderVersion")] string? MinimumProviderVersion,
    [property: JsonPropertyName("requiredEncryption")] bool RequiredEncryption,
    [property: JsonPropertyName("exactBackupSetIds")] IReadOnlyList<string> ExactBackupSetIds,
    [property: JsonPropertyName("planHash")] string PlanHash,
    [property: JsonPropertyName("inventoryFingerprint")] string InventoryFingerprint,
    [property: JsonPropertyName("authorizationHash")] string AuthorizationHash,
    [property: JsonPropertyName("authorization")] RetentionExpirationAuthorizationV1 Authorization);
public sealed record RetentionExpirationAuthorizationV1(
    [property: JsonPropertyName("keyId")] string KeyId,
    [property: JsonPropertyName("keyVersion")] int KeyVersion,
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("bindingDigest")] string BindingDigest,
    [property: JsonPropertyName("issuedAt")] DateTimeOffset IssuedAt,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("signatureBase64")] string SignatureBase64);

public sealed record PgBackRestInventoryItemResultV1(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("startedAtUnixSeconds")] long StartedAtUnixSeconds,
    [property: JsonPropertyName("stoppedAtUnixSeconds")] long StoppedAtUnixSeconds,
    [property: JsonPropertyName("archiveStart")] string? ArchiveStart,
    [property: JsonPropertyName("archiveStop")] string? ArchiveStop,
    [property: JsonPropertyName("lsnStart")] string? LsnStart,
    [property: JsonPropertyName("lsnStop")] string? LsnStop,
    [property: JsonPropertyName("hasError")] bool HasError,
    [property: JsonPropertyName("priorBackupLabel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PriorBackupLabel = null);

public sealed record PgBackRestJobResultV1(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("repositoryId")] string RepositoryId,
    [property: JsonPropertyName("stanza")] string Stanza,
    [property: JsonPropertyName("providerVersion")] string ProviderVersion,
    [property: JsonPropertyName("encryptionEnabled")] bool EncryptionEnabled,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("healthy")] bool Healthy,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("createdBackupLabel")] string? CreatedBackupLabel,
    [property: JsonPropertyName("createdBackupType")] string? CreatedBackupType,
    [property: JsonPropertyName("progressPercent")] int? ProgressPercent,
    [property: JsonPropertyName("inventory")] IReadOnlyList<PgBackRestInventoryItemResultV1> Inventory,
    [property: JsonPropertyName("missingExpected")] IReadOnlyList<string> MissingExpected,
    [property: JsonPropertyName("unknownExternal")] IReadOnlyList<string> UnknownExternal,
    [property: JsonPropertyName("observedAt")] DateTimeOffset ObservedAt);

public sealed record CaptureWalCoverageProbePayloadV1(
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("repositoryId")] string RepositoryId,
    [property: JsonPropertyName("stanza")] string Stanza,
    [property: JsonPropertyName("expectedSystemIdentifier")] string ExpectedSystemIdentifier,
    [property: JsonPropertyName("expectedTimelineId")] int ExpectedTimelineId,
    [property: JsonPropertyName("expectedPostgresMajor")] int ExpectedPostgresMajor,
    [property: JsonPropertyName("coordinatorRestorePointLsn")] string CoordinatorRestorePointLsn,
    [property: JsonPropertyName("backupRunNodeId")] long BackupRunNodeId,
    [property: JsonPropertyName("allowForceWalSwitch")] bool AllowForceWalSwitch,
    [property: JsonPropertyName("timeoutSeconds")] int TimeoutSeconds,
    [property: JsonPropertyName("pollIntervalMilliseconds")] int PollIntervalMilliseconds,
    [property: JsonPropertyName("requiredProbeLsn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequiredProbeLsn = null,
    [property: JsonPropertyName("requiredArchiveSegment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequiredArchiveSegment = null,
    [property: JsonPropertyName("requiredIntervalStartLsn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequiredIntervalStartLsn = null);

public sealed record CaptureWalCoverageProbeResultV1(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("repositoryId")] string RepositoryId,
    [property: JsonPropertyName("stanza")] string Stanza,
    [property: JsonPropertyName("backupRunNodeId")] long BackupRunNodeId,
    [property: JsonPropertyName("coordinatorRestorePointLsn")] string CoordinatorRestorePointLsn,
    [property: JsonPropertyName("probeLsn")] string ProbeLsn,
    [property: JsonPropertyName("probeSegment")] string ProbeSegment,
    [property: JsonPropertyName("timelineId")] int TimelineId,
    [property: JsonPropertyName("systemIdentifier")] string SystemIdentifier,
    [property: JsonPropertyName("postgresMajor")] int PostgresMajor,
    [property: JsonPropertyName("switchRequested")] bool SwitchRequested,
    [property: JsonPropertyName("switchLsn")] string? SwitchLsn,
    [property: JsonPropertyName("archiveMin")] string ArchiveMin,
    [property: JsonPropertyName("archiveMax")] string ArchiveMax,
    [property: JsonPropertyName("coveredAt")] DateTimeOffset CoveredAt,
    [property: JsonPropertyName("attempts")] int Attempts,
    [property: JsonPropertyName("coverageProven")] bool CoverageProven = true,
    [property: JsonPropertyName("intervalStartSegment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IntervalStartSegment = null,
    [property: JsonPropertyName("intervalStopSegment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IntervalStopSegment = null,
    [property: JsonPropertyName("intervalSegmentCount")] int IntervalSegmentCount = 0,
    [property: JsonPropertyName("intervalEvidenceSha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IntervalEvidenceSha256 = null,
    [property: JsonPropertyName("archiveId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArchiveId = null);
