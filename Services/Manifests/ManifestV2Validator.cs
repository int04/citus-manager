using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CitusManager.Services.Manifests;

internal static partial class ManifestV2Validator
{
    private static readonly HashSet<string> OperationKinds = ["LogicalExport", "PhysicalBaseBackupRefresh", "ClusterRecoveryPoint", "CoordinatedSnapshot"];
    private static readonly HashSet<string> Engines = ["LogicalPortable", "PhysicalPitr", "CoordinatedSnapshot"];
    private static readonly HashSet<string> ConsistencyClasses = ["BestEffortLogical", "QuiescedLogical", "ClusterRestorePoint", "ClusterChangeBlockedSnapshot"];
    private static readonly HashSet<string> BackupTypes = ["Full", "Differential", "Incremental"];
    private static readonly HashSet<string> LogicalRoles = ["coordinator", "worker"];
    private static readonly HashSet<string> SourceRoles = ["primary", "standby"];
    private static readonly HashSet<string> ArtifactKinds = ["LogicalArchive", "LogicalDirectoryFile", "GlobalsSql", "ClusterManifest", "NodeManifest", "ProviderInfo", "ValidationReport", "RestoreDrillReport", "DiagnosticLog", "SnapshotMetadata", "BackupLabel", "TablespaceMap"];
    private static readonly HashSet<string> SnapshotVolumeRoles = ["PgData", "Wal", "Tablespace", "Root"];

    public static void Validate(ManifestV2 value, ManifestReadLimits limits, bool requireSignature)
    {
        if (value.Cluster is null || value.RecoverySet is null || value.Artifacts is null || value.Validation is null ||
            value.Compatibility is null || value.Security is null || value.Signature is null)
            Fail("Manifest required object is null.");
        if (value.Cluster.TopologySnapshot is null || value.Cluster.TopologySnapshot.Nodes is null ||
            value.Cluster.TopologySnapshot.DistributedTables is null || value.Cluster.TopologySnapshot.ReferenceTables is null ||
            value.Cluster.TopologySnapshot.ColocationGroups is null || value.RecoverySet.Nodes is null)
            Fail("Manifest required collection or topology object is null.");
        if (value.RecoverySet.Nodes.Any(node => node is null) || value.Artifacts.Any(artifact => artifact is null))
            Fail("Manifest collection contains a null item.");
        if (value.Format != "citus-manager-backup" || value.FormatVersion != 2 || value.BackupId == Guid.Empty)
            Fail("Manifest format, version, or backup ID is invalid.");
        Known(OperationKinds, value.OperationKind, "operationKind");
        Known(Engines, value.Engine, "engine");
        Known(ConsistencyClasses, value.ConsistencyClass, "consistencyClass");
        Text(value.Cluster.Name, "cluster.name"); Text(value.Cluster.CitusVersion, "cluster.citusVersion");
        Text(value.Cluster.DatabaseName, "cluster.databaseName"); Hash(value.Cluster.TopologyFingerprint, "cluster.topologyFingerprint", prefixed: true);
        if (value.Cluster.ClusterId == Guid.Empty || value.Cluster.PostgresMajor is < 10 or > 99) Fail("Cluster identity or PostgreSQL major is invalid.");
        if (value.Cluster.TopologySnapshot.Nodes.Count > limits.MaxNodes) Fail("Topology node limit exceeded.");
        Extensions(value.OptionalExtensions); Extensions(value.Cluster.OptionalExtensions); Extensions(value.Cluster.TopologySnapshot.OptionalExtensions);
        if (value.RecoveryPoint is not null)
        {
            Text(value.RecoveryPoint.Name, "recoveryPoint.name"); Lsn(value.RecoveryPoint.CoordinatorLsn, "recoveryPoint.coordinatorLsn");
            Extensions(value.RecoveryPoint.OptionalExtensions);
        }
        var snapshotNodes = value.RecoverySet.SnapshotNodes ?? [];
        if (value.RecoverySet.Nodes.Count > limits.MaxNodes || snapshotNodes.Count > limits.MaxNodes) Fail("Recovery node limit exceeded.");
        var coveredNodeCount = value.Engine == "CoordinatedSnapshot" ? snapshotNodes.Count : value.RecoverySet.Nodes.Count;
        if (value.RecoverySet.MandatoryGroupCount < 0 || value.RecoverySet.CoveredGroupCount < 0 ||
            value.RecoverySet.CoveredGroupCount > value.RecoverySet.MandatoryGroupCount ||
            value.RecoverySet.CoveredGroupCount != coveredNodeCount ||
            value.RecoverySet.Complete != (value.RecoverySet.MandatoryGroupCount == value.RecoverySet.CoveredGroupCount))
            Fail("Recovery set coverage is inconsistent.");
        if (value.Engine == "PhysicalPitr" && value.RecoverySet.MandatoryGroupCount == 0)
            Fail("Physical PITR recovery set must contain at least one mandatory group.");
        if (value.RecoverySet.Nodes.Select(x => x.CitusGroupId).Distinct().Count() != value.RecoverySet.Nodes.Count)
            Fail("Recovery set contains duplicate Citus group IDs.");
        foreach (var node in value.RecoverySet.Nodes)
        {
            if (node.CitusGroupId < 0 || node.TimelineId <= 0 || node.PostgresMajor is < 10 or > 99) Fail("Recovery node numeric identity is invalid.");
            Known(LogicalRoles, node.LogicalRole, "logicalRole"); Known(SourceRoles, node.SourceRole, "sourceRole"); Known(BackupTypes, node.BackupType, "backupType");
            Text(node.SystemIdentifier, "systemIdentifier"); Text(node.Provider, "provider"); Text(node.RepositoryId, "repositoryId");
            Text(node.Stanza, "stanza"); Text(node.BackupSetId, "backupSetId"); Lsn(node.BackupStartLsn, "backupStartLsn");
            Lsn(node.BackupStopLsn, "backupStopLsn"); Lsn(node.WalCoverageProbeLsn, "walCoverageProbeLsn");
            Text(node.WalCoverageSegment, "walCoverageSegment"); Hash(node.ProviderMetadataSha256, "providerMetadataSha256", prefixed: false);
            Extensions(node.OptionalExtensions);
        }
        if (value.Engine == "CoordinatedSnapshot")
        {
            if (value.RecoverySet.Nodes.Count != 0 || snapshotNodes.Count == 0 ||
                snapshotNodes.Select(x => x.CitusGroupId).Distinct().Count() != snapshotNodes.Count)
                Fail("Coordinated snapshot recovery set must use exact typed snapshot nodes.");
            foreach (var node in snapshotNodes)
            {
                if (node.CitusGroupId < 0 || node.SourceNodeId <= 0 || node.TimelineId <= 0 ||
                    node.PostgresMajor is < 10 or > 99 || node.Volumes.Count == 0 ||
                    node.Volumes.Select(x => x.VolumeId).Distinct(StringComparer.Ordinal).Count() != node.Volumes.Count ||
                    node.Volumes.Select(x => x.SnapshotId).Distinct(StringComparer.Ordinal).Count() != node.Volumes.Count)
                    Fail("Snapshot node numeric identity or exact volume mapping is invalid.");
                Known(LogicalRoles, node.LogicalRole, "logicalRole");
                Text(node.SystemIdentifier, "systemIdentifier"); Text(node.Provider, "provider");
                Text(node.ProviderAccountId, "providerAccountId"); Text(node.ProviderRegion, "providerRegion");
                Text(node.ProviderInstanceId, "providerInstanceId"); Text(node.ProviderRequestId, "providerRequestId");
                Text(node.RequestToken, "requestToken"); Hash(node.InputHash, "inputHash", prefixed: false);
                Text(node.ConsistencyGroupId, "consistencyGroupId"); Extensions(node.OptionalExtensions);
                var nodeRoles = node.Volumes.SelectMany(x => x.Roles).ToHashSet(StringComparer.Ordinal);
                if (!nodeRoles.Contains("PgData") || !nodeRoles.Contains("Wal") || !nodeRoles.Contains("Root"))
                    Fail("Snapshot node must cover PGDATA, WAL, and root volume roles.");
                foreach (var volume in node.Volumes)
                {
                    Text(volume.VolumeId, "volumeId"); Text(volume.DeviceName, "deviceName"); Text(volume.SnapshotId, "snapshotId");
                    if (volume.Roles.Count == 0 || volume.Roles.Distinct(StringComparer.Ordinal).Count() != volume.Roles.Count)
                        Fail("Snapshot volume roles are invalid.");
                    foreach (var role in volume.Roles) Known(SnapshotVolumeRoles, role, "snapshot volume role");
                    if (volume.Tablespaces.GroupBy(x => x.Oid).Any(x => x.Count() != 1) ||
                        volume.Tablespaces.Any(x => x.Oid == 0 || !Hash64().IsMatch(x.LocationHash)) ||
                        volume.Tablespaces.Count != 0 && !volume.Roles.Contains("Tablespace") && !volume.Roles.Contains("PgData"))
                        Fail("Snapshot volume tablespace bindings are invalid.");
                    Extensions(volume.OptionalExtensions);
                }
                if (node.Volumes.SelectMany(x => x.Tablespaces).GroupBy(x => x.Oid).Any(x => x.Count() != 1))
                    Fail("Each snapshot tablespace must map to exactly one volume.");
            }
        }
        else if (snapshotNodes.Count != 0) Fail("Only coordinated snapshot manifests may contain snapshot nodes.");
        if (value.Artifacts.Count > limits.MaxArtifacts) Fail("Artifact count limit exceeded.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in value.Artifacts)
        {
            Known(ArtifactKinds, artifact.Kind, "artifact.kind"); ValidatePath(artifact.Path, limits.MaxArtifactPathLength);
            if (!paths.Add(artifact.Path)) Fail("Artifact paths must be unique.");
            if (artifact.SizeBytes < 0) Fail("Artifact size is invalid.");
            Hash(artifact.Sha256, "artifact.sha256", prefixed: false); Extensions(artifact.OptionalExtensions);
        }
        if (value.Security.ContainsSecrets) Fail("Manifest declares plaintext secrets.");
        Text(value.Security.ManifestKeyId, "security.manifestKeyId");
        if (value.Security.ManifestKeyVersion <= 0) Fail("Manifest key version is invalid.");
        Extensions(value.Security.OptionalExtensions); Extensions(value.Validation.OptionalExtensions); Extensions(value.Compatibility.OptionalExtensions);
        Text(value.Compatibility.RequiredCitusVersion, "compatibility.requiredCitusVersion");
        Text(value.Compatibility.RequiredAgentMinimumVersion, "compatibility.requiredAgentMinimumVersion");
        if (value.Compatibility.RequiredPostgresMajor is < 10 or > 99) Fail("Required PostgreSQL major is invalid.");
        if (value.Signature.Algorithm != "HMAC-SHA256") Fail("Manifest signature algorithm is unsupported.");
        if (requireSignature && string.IsNullOrWhiteSpace(value.Signature.Value)) Fail("Manifest signature is missing.");
        Extensions(value.Signature.OptionalExtensions);
        if (value.Engine == "PhysicalPitr" && value.RecoveryPoint is null) Fail("Physical PITR manifest requires a recovery point.");
        if (value.Engine == "PhysicalPitr")
        {
            if (!value.Compatibility.PhysicalRestoreRequiresSamePostgresMajor ||
                value.Compatibility.RequiredPostgresMajor != value.Cluster.PostgresMajor ||
                value.RecoverySet.Nodes.Any(node => node.PostgresMajor != value.Cluster.PostgresMajor))
                Fail("Physical PITR manifest violates same-PostgreSQL-major restore compatibility.");
        }
    }

    public static void ValidateRawSchema(JsonElement root)
    {
        Object(root, "manifest");
        Required(root, "format", JsonValueKind.String); Required(root, "formatVersion", JsonValueKind.Number);
        Required(root, "backupId", JsonValueKind.String); Required(root, "operationKind", JsonValueKind.String);
        Required(root, "engine", JsonValueKind.String); Required(root, "consistencyClass", JsonValueKind.String);
        Required(root, "createdAt", JsonValueKind.String); Required(root, "cluster", JsonValueKind.Object);
        Required(root, "recoverySet", JsonValueKind.Object); Required(root, "artifacts", JsonValueKind.Array);
        Required(root, "validation", JsonValueKind.Object); Required(root, "compatibility", JsonValueKind.Object);
        Required(root, "security", JsonValueKind.Object); Required(root, "signature", JsonValueKind.Object);
        var cluster = root.GetProperty("cluster");
        foreach (var p in new[] { "clusterId", "name", "citusVersion", "databaseName", "topologyFingerprint" }) Required(cluster, p, JsonValueKind.String);
        Required(cluster, "postgresMajor", JsonValueKind.Number); Required(cluster, "topologySnapshot", JsonValueKind.Object);
        var topology = cluster.GetProperty("topologySnapshot"); Object(topology, "topologySnapshot"); Required(topology, "coordinator", JsonValueKind.Object);
        foreach (var p in new[] { "nodes", "distributedTables", "referenceTables", "colocationGroups" }) Required(topology, p, JsonValueKind.Array);
        var set = root.GetProperty("recoverySet"); Object(set, "recoverySet"); Required(set, "mandatoryGroupCount", JsonValueKind.Number); Required(set, "coveredGroupCount", JsonValueKind.Number);
        Required(set, "complete", JsonValueKind.True, JsonValueKind.False); Required(set, "nodes", JsonValueKind.Array);
        foreach (var node in set.GetProperty("nodes").EnumerateArray()) ValidateNodeSchema(node);
        if (set.TryGetProperty("snapshotNodes", out var snapshotNodes) && snapshotNodes.ValueKind != JsonValueKind.Null)
        {
            if (snapshotNodes.ValueKind != JsonValueKind.Array) Fail("snapshotNodes must be an array.");
            foreach (var node in snapshotNodes.EnumerateArray()) ValidateSnapshotNodeSchema(node);
        }
        foreach (var artifact in root.GetProperty("artifacts").EnumerateArray())
        {
            Object(artifact, "artifact"); Required(artifact, "kind", JsonValueKind.String); Required(artifact, "path", JsonValueKind.String);
            Required(artifact, "sizeBytes", JsonValueKind.Number); Required(artifact, "sha256", JsonValueKind.String);
            Required(artifact, "requiredForRestore", JsonValueKind.True, JsonValueKind.False);
        }
        if (root.TryGetProperty("recoveryPoint", out var recoveryPoint) && recoveryPoint.ValueKind != JsonValueKind.Null)
        {
            Object(recoveryPoint, "recoveryPoint");
            Required(recoveryPoint, "name", JsonValueKind.String); Required(recoveryPoint, "coordinatorLsn", JsonValueKind.String);
            Required(recoveryPoint, "createdAt", JsonValueKind.String);
        }
        var validation = root.GetProperty("validation"); Object(validation, "validation");
        foreach (var p in new[] { "preflightPassed", "walCoveragePassed", "artifactValidationPassed" }) Required(validation, p, JsonValueKind.True, JsonValueKind.False);
        var compatibility = root.GetProperty("compatibility"); Object(compatibility, "compatibility");
        Required(compatibility, "physicalRestoreRequiresSamePostgresMajor", JsonValueKind.True, JsonValueKind.False);
        Required(compatibility, "requiredPostgresMajor", JsonValueKind.Number);
        foreach (var p in new[] { "requiredCitusVersion", "requiredAgentMinimumVersion" }) Required(compatibility, p, JsonValueKind.String);
        var security = root.GetProperty("security"); Object(security, "security"); Required(security, "manifestKeyId", JsonValueKind.String);
        Required(security, "manifestKeyVersion", JsonValueKind.Number); Required(security, "containsSecrets", JsonValueKind.True, JsonValueKind.False);
        var signature = root.GetProperty("signature"); Object(signature, "signature"); Required(signature, "algorithm", JsonValueKind.String); Required(signature, "value", JsonValueKind.String);
    }

    private static void ValidateNodeSchema(JsonElement node)
    {
        Object(node, "recovery node");
        foreach (var p in new[] { "citusGroupId", "timelineId", "postgresMajor" }) Required(node, p, JsonValueKind.Number);
        foreach (var p in new[] { "logicalRole", "sourceRole", "systemIdentifier", "provider", "repositoryId", "stanza", "backupSetId", "backupType", "backupStartLsn", "backupStopLsn", "walCoverageProbeLsn", "walCoverageSegment", "providerMetadataSha256" }) Required(node, p, JsonValueKind.String);
        Required(node, "tablespaces", JsonValueKind.Array);
    }

    private static void ValidateSnapshotNodeSchema(JsonElement node)
    {
        Object(node, "snapshot node");
        foreach (var p in new[] { "citusGroupId", "sourceNodeId", "timelineId", "postgresMajor" }) Required(node, p, JsonValueKind.Number);
        foreach (var p in new[] { "logicalRole", "systemIdentifier", "provider", "providerAccountId", "providerRegion",
                     "providerInstanceId", "providerRequestId", "requestToken", "inputHash", "consistencyGroupId" })
            Required(node, p, JsonValueKind.String);
        Required(node, "volumes", JsonValueKind.Array);
        foreach (var volume in node.GetProperty("volumes").EnumerateArray())
        {
            Object(volume, "snapshot volume");
            foreach (var p in new[] { "volumeId", "deviceName", "snapshotId" }) Required(volume, p, JsonValueKind.String);
            Required(volume, "isRoot", JsonValueKind.True, JsonValueKind.False); Required(volume, "roles", JsonValueKind.Array);
            Required(volume, "tablespaces", JsonValueKind.Array);
            foreach (var tablespace in volume.GetProperty("tablespaces").EnumerateArray())
            { Object(tablespace, "snapshot tablespace"); Required(tablespace, "oid", JsonValueKind.Number);
                Required(tablespace, "locationHash", JsonValueKind.String); }
        }
    }

    private static void ValidatePath(string path, int maxLength)
    {
        if (string.IsNullOrEmpty(path) || path.Length > maxLength || path.Any(char.IsControl) || path.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 ||
            path.Contains('\\') || path.StartsWith('/') || DrivePath().IsMatch(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Split('/').Any(segment => segment is "" or "." or ".."))
            Fail("Artifact path is unsafe or invalid.");
    }

    private static void Extensions(IDictionary<string, JsonElement>? extensions)
    {
        if (extensions is null) return;
        foreach (var name in extensions.Keys)
            if (!name.StartsWith("x-", StringComparison.Ordinal))
                Fail($"Unknown field '{name}' is not declared optional. Version 2 extensions must use the 'x-' prefix.");
    }

    private static void Known(HashSet<string> values, string value, string field) { if (!values.Contains(value)) Fail($"Unknown {field} value."); }
    private static void Text(string? value, string field) { if (string.IsNullOrWhiteSpace(value)) Fail($"Required field '{field}' is empty."); }
    private static void Lsn(string value, string field) { if (!LsnPattern().IsMatch(value)) Fail($"Field '{field}' is not a PostgreSQL LSN."); }
    private static void Hash(string value, string field, bool prefixed) { if (!(prefixed ? PrefixedHash().IsMatch(value) : Hash64().IsMatch(value))) Fail($"Field '{field}' is not a SHA-256 checksum."); }
    private static void Object(JsonElement value, string name) { if (value.ValueKind != JsonValueKind.Object) Fail($"{name} must be an object."); }
    private static void Required(JsonElement value, string name, params JsonValueKind[] kinds)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var property) || !kinds.Contains(property.ValueKind))
            Fail($"Required field '{name}' is missing or has wrong type.");
    }
    [DoesNotReturn]
    private static void Fail(string message) => throw new ManifestIntegrityException(message);

    [GeneratedRegex("^[A-Za-z]:", RegexOptions.CultureInvariant)] private static partial Regex DrivePath();
    [GeneratedRegex("^[0-9A-F]+/[0-9A-F]+$", RegexOptions.CultureInvariant)] private static partial Regex LsnPattern();
    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)] private static partial Regex Hash64();
    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)] private static partial Regex PrefixedHash();
}
