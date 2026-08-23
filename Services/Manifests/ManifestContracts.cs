using System.Text.Json;
using System.Text.Json.Serialization;

namespace CitusManager.Services.Manifests;

public sealed record ManifestReadLimits
{
    public int MaxBytes { get; init; } = 8 * 1024 * 1024;
    public int MaxDepth { get; init; } = 64;
    public int MaxTokens { get; init; } = 250_000;
    public int MaxStringLength { get; init; } = 32 * 1024;
    public int MaxPropertyNameLength { get; init; } = 256;
    public int MaxNodes { get; init; } = 1_000;
    public int MaxArtifacts { get; init; } = 10_000;
    public int MaxArtifactPathLength { get; init; } = 1_024;
}

public interface IManifestKeyResolver
{
    /// <summary>
    /// Returns key material for the requested identity. The resolver retains ownership of the returned buffer;
    /// codecs defensively copy it before use and never mutate or clear the resolver-owned instance.
    /// </summary>
    bool TryResolve(string keyId, int keyVersion, out byte[] key);
}

public sealed class ManifestIntegrityException(string message, Exception? innerException = null)
    : IOException(message, innerException);

public sealed record ManifestV2
{
    public required string Format { get; init; }
    public required int FormatVersion { get; init; }
    public required Guid BackupId { get; init; }
    public required string OperationKind { get; init; }
    public required string Engine { get; init; }
    public required string ConsistencyClass { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required ManifestCluster Cluster { get; init; }
    public ManifestRecoveryPoint? RecoveryPoint { get; init; }
    public required ManifestRecoverySet RecoverySet { get; init; }
    public required IReadOnlyList<ManifestArtifact> Artifacts { get; init; }
    public required ManifestValidation Validation { get; init; }
    public required ManifestCompatibility Compatibility { get; init; }
    public required ManifestSecurity Security { get; init; }
    public required ManifestSignature Signature { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestCluster
{
    public required Guid ClusterId { get; init; }
    public required string Name { get; init; }
    public required int PostgresMajor { get; init; }
    public required string CitusVersion { get; init; }
    public required string DatabaseName { get; init; }
    public required string TopologyFingerprint { get; init; }
    public required ManifestTopologySnapshot TopologySnapshot { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestTopologySnapshot
{
    public required JsonElement Coordinator { get; init; }
    public required IReadOnlyList<JsonElement> Nodes { get; init; }
    public required IReadOnlyList<JsonElement> DistributedTables { get; init; }
    public required IReadOnlyList<JsonElement> ReferenceTables { get; init; }
    public required IReadOnlyList<JsonElement> ColocationGroups { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestRecoveryPoint
{
    public required string Name { get; init; }
    public required string CoordinatorLsn { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestRecoverySet
{
    public required int MandatoryGroupCount { get; init; }
    public required int CoveredGroupCount { get; init; }
    public required bool Complete { get; init; }
    public required IReadOnlyList<ManifestNodeBackup> Nodes { get; init; }
    public IReadOnlyList<ManifestSnapshotNode>? SnapshotNodes { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestSnapshotNode
{
    public required int CitusGroupId { get; init; }
    public required string LogicalRole { get; init; }
    public required int SourceNodeId { get; init; }
    public required string SystemIdentifier { get; init; }
    public required int TimelineId { get; init; }
    public required int PostgresMajor { get; init; }
    public required string Provider { get; init; }
    public required string ProviderAccountId { get; init; }
    public required string ProviderRegion { get; init; }
    public required string ProviderInstanceId { get; init; }
    public required string ProviderRequestId { get; init; }
    public required string RequestToken { get; init; }
    public required string InputHash { get; init; }
    public required string ConsistencyGroupId { get; init; }
    public required IReadOnlyList<ManifestSnapshotVolume> Volumes { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestSnapshotVolume
{
    public required string VolumeId { get; init; }
    public required string DeviceName { get; init; }
    public required string SnapshotId { get; init; }
    public required bool IsRoot { get; init; }
    public required IReadOnlyList<string> Roles { get; init; }
    public IReadOnlyList<ManifestSnapshotTablespace> Tablespaces { get; init; } = [];
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestSnapshotTablespace
{
    public required uint Oid { get; init; }
    public required string LocationHash { get; init; }
}

public sealed record ManifestNodeBackup
{
    public required int CitusGroupId { get; init; }
    public required string LogicalRole { get; init; }
    public required string SourceRole { get; init; }
    public int? SourceNodeId { get; init; }
    public required string SystemIdentifier { get; init; }
    public required int TimelineId { get; init; }
    public required int PostgresMajor { get; init; }
    public required string Provider { get; init; }
    public required string RepositoryId { get; init; }
    public required string Stanza { get; init; }
    public required string BackupSetId { get; init; }
    public required string BackupType { get; init; }
    public required string BackupStartLsn { get; init; }
    public required string BackupStopLsn { get; init; }
    public required string WalCoverageProbeLsn { get; init; }
    public required string WalCoverageSegment { get; init; }
    public required IReadOnlyList<string> Tablespaces { get; init; }
    public required string ProviderMetadataSha256 { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestArtifact
{
    public required string Kind { get; init; }
    public required string Path { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required bool RequiredForRestore { get; init; }
    public string? ContentType { get; init; }
    public string? EncryptionKeyId { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestValidation
{
    public required bool PreflightPassed { get; init; }
    public required bool WalCoveragePassed { get; init; }
    public required bool ArtifactValidationPassed { get; init; }
    public JsonElement? RestoreDrill { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestCompatibility
{
    public required bool PhysicalRestoreRequiresSamePostgresMajor { get; init; }
    public required int RequiredPostgresMajor { get; init; }
    public required string RequiredCitusVersion { get; init; }
    public required string RequiredAgentMinimumVersion { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestSecurity
{
    public required string ManifestKeyId { get; init; }
    public required int ManifestKeyVersion { get; init; }
    public string? ArtifactEncryptionKeyId { get; init; }
    public required bool ContainsSecrets { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestSignature
{
    public required string Algorithm { get; init; }
    public required string Value { get; init; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? OptionalExtensions { get; init; }
}

public sealed record ManifestWriteResult(ManifestV2 Manifest, byte[] CanonicalBytes, string Sha256);
