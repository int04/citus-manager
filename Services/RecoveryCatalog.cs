using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CitusManager.Services;

public sealed record RecoveryCatalogLimits
{
    public int MaxBytes { get; init; } = 32 * 1024 * 1024;
    public int MaxClusters { get; init; } = 1_000;
    public int MaxBackupRuns { get; init; } = 100_000;
    public int MaxRecoveryPoints { get; init; } = 100_000;
    public int MaxNodeBackupSets { get; init; } = 500_000;
    public int MaxRecoveryPointNodes { get; init; } = 500_000;
    public int MaxBackupRunNodes { get; init; } = 500_000;
    public int MaxArtifacts { get; init; } = 500_000;
    public int MaxCopies { get; init; } = 500_000;
    public int MaxDrills { get; init; } = 100_000;
    public int MaxStringBytes { get; init; } = 8 * 1024 * 1024;
    public int MaxTokens { get; init; } = 2_000_000;
}

public sealed record RecoveryCatalogEnvelope(
    string Format,
    int FormatVersion,
    string KeyId,
    int KeyVersion,
    string PayloadSha256,
    RecoveryCatalogPayload Payload,
    string HmacSha256);

public sealed record RecoveryCatalogPayload(
    IReadOnlyList<CatalogCluster> Clusters,
    IReadOnlyList<CatalogBackupRun> BackupRuns,
    IReadOnlyList<CatalogBackupRunNode> BackupRunNodes,
    IReadOnlyList<CatalogNodeBackupSet> NodeBackupSets,
    IReadOnlyList<CatalogRecoveryPoint> RecoveryPoints,
    IReadOnlyList<CatalogRecoveryPointNode> RecoveryPointNodes,
    IReadOnlyList<CatalogArtifact> Artifacts,
    IReadOnlyList<CatalogCopy> Copies,
    IReadOnlyList<CatalogRestoreDrill> RestoreDrills);

public sealed record CatalogCluster(Guid Id, string Name, string? PostgreSqlVersion, string? CitusVersion,
    IReadOnlyList<string> TopologyFingerprints);
public sealed record CatalogManifestDescriptor(int FormatVersion, string? CanonicalJson, string PersistedHmac,
    bool ExternalManifestRequired);
public sealed record CatalogBackupRun(Guid Id, Guid ClusterId, BackupRunStatus Status, BackupEngine Engine,
    BackupOperationKind OperationKind, BackupConsistencyClass ConsistencyClass, BackupRestorability Restorability,
    int MandatoryNodeGroupCount, int CompletedMandatoryNodeGroupCount, bool RecoverySetComplete,
    CatalogManifestDescriptor? Manifest, bool LogicalDirectory, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt,
    DateTimeOffset? LastRestoreDrillAt, Guid? LastRestoreDrillRunId, string? LastRestoreDrillReportSha256);
public sealed record CatalogBackupRunNode(long Id, Guid BackupRunId, int CitusGroupId, int? CitusNodeId,
    string LogicalRole, string SourceRole, string InstanceId, string SystemIdentifier, int TimelineId,
    int PostgresMajor, string CitusVersion, string? ProviderBackupSetId, string? ProviderStanza,
    string? BackupStartLsn, string? BackupStopLsn, string? WalCoverageProbeLsn, string? WalCoverageSegment);
public sealed record CatalogNodeBackupSet(Guid Id, Guid ClusterId, int CitusGroupId, string Provider,
    string ProviderRepositoryId, string ProviderStanza, string ProviderBackupSetId, PhysicalBackupType Type,
    string SystemIdentifier, int TimelineId, int PostgresMajor, string BackupStartLsn, string BackupStopLsn,
    DateTimeOffset StartedAt, DateTimeOffset CompletedAt, long? RepositorySizeBytes, string ProviderMetadataSha256,
    NodeBackupSetOrigin Origin, bool IsCurrentlyAvailable, DateTimeOffset LastReconciledAt);
public sealed record CatalogRecoveryPoint(Guid Id, Guid ClusterId, Guid BackupRunId, string Name, BackupEngine Engine,
    BackupConsistencyClass ConsistencyClass, BackupRestorability Restorability, string CoordinatorRestorePointLsn,
    string TopologyFingerprint, int MandatoryGroupCount, int CoveredGroupCount, CatalogManifestDescriptor Manifest,
    DateTimeOffset CreatedAt, DateTimeOffset? ValidatedAt, DateTimeOffset? LastRestoreDrillAt,
    Guid? LastRestoreDrillRunId, string? LastRestoreDrillReportSha256, DateTimeOffset? ExpiresAt);
public sealed record CatalogRecoveryPointNode(long Id, Guid RecoveryPointId, int CitusGroupId,
    Guid? NodeBackupSetId, string SystemIdentifier, int TimelineId, string? WalCoverageProbeLsn,
    string? WalCoverageSegment, string? ProviderSnapshotId);
public sealed record CatalogArtifact(long Id, Guid BackupRunId, long? BackupRunNodeId, BackupArtifactKind Kind,
    string RelativePath, long PlainLength, long StoredLength, string Sha256, string? ContentType,
    bool RequiredForRestore, string? EncryptionKeyId);
public sealed record CatalogCopy(long Id, Guid BackupRunId, Guid StorageProfileId, int StorageProfileVersion,
    BackupCopyStatus Status, bool ManifestCommitted, string? ObjectPrefix, string? ManifestObjectPath,
    CatalogManifestObjectKind? ManifestKind);
public enum CatalogManifestObjectKind { LegacyV1 = 1, ManifestV2 = 2, LogicalDirectory = 3 }
public sealed record CatalogRestoreDrill(Guid Id, Guid ProfileId, Guid SourceClusterId, Guid TargetClusterId,
    Guid BackupRunId, Guid? RecoveryPointId, BackupEngine Engine,
    RestoreDrillStatus Status, bool ValidationPassed, string ManifestSha256, string TopologyFingerprint,
    string EnginePlanSha256, string? EngineResultSha256, string? CleanupEvidenceSha256, string? ReportSha256,
    DateTimeOffset ScheduledFor, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

public sealed record RecoveryCatalogProof(string Format, int Version, string Sha256, string KeyId,
    int KeyVersion, int ClusterCount, int RecoveryPointCount, bool Authentic, bool DatabaseApplied = false);

public class RecoveryCatalogException(string message, Exception? inner = null) : IOException(message, inner);
public sealed class RecoveryCatalogIntegrityException(string message, Exception? inner = null) : RecoveryCatalogException(message, inner);

public interface IRecoveryCatalogImportObserver
{
    Task BeforeSaveAsync(string stage, CancellationToken cancellationToken);
}

public sealed class RecoveryCatalogService(ControlDbContext db, RecoveryCatalogLimits? limits = null,
    IRecoveryCatalogImportObserver? importObserver = null)
{
    private readonly RecoveryCatalogLimits _limits = limits ?? new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowTrailingCommas = false,
        MaxDepth = 64,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<byte[]> ExportAsync(string keyId, int keyVersion, ReadOnlyMemory<byte> key,
        IManifestKeyResolver? manifestKeys = null, CancellationToken ct = default)
    {
        ValidateKey(keyId, keyVersion, key.Span);
        var runs = await db.BackupRuns.AsNoTracking().Where(x => x.RecoverySetComplete || x.ManifestJson != null ||
                x.RecoveryPointId != null || x.PolicySnapshotJson.Contains("\"recoveryCatalogImported\":true"))
            .OrderBy(x => x.Id).Take(_limits.MaxBackupRuns + 1).ToListAsync(ct);
        var runIds = runs.Select(x => x.Id).ToArray();
        var runNodes = await db.BackupRunNodes.AsNoTracking().Where(x => runIds.Contains(x.BackupRunId))
            .OrderBy(x => x.BackupRunId).ThenBy(x => x.CitusGroupId).ThenBy(x => x.Id)
            .Take(_limits.MaxBackupRunNodes + 1).ToListAsync(ct);
        var drills = await db.RestoreDrillRuns.AsNoTracking().Where(x => runIds.Contains(x.BackupRunId))
            .OrderBy(x => x.Id).Take(_limits.MaxDrills + 1).ToListAsync(ct);
        // Export all immutable sets for selected clusters to retain external inventory dependencies.
        var clusterIds = runs.Select(x => x.ClusterId)
            .Concat(drills.SelectMany(x => new[] { x.SourceClusterId, x.TargetClusterId })).Distinct().ToArray();
        var clusters = await db.Clusters.AsNoTracking().Where(x => clusterIds.Contains(x.Id)).OrderBy(x => x.Id)
            .Take(_limits.MaxClusters + 1).ToListAsync(ct);
        var sets = await db.NodeBackupSets.AsNoTracking().Where(x => clusterIds.Contains(x.ClusterId)).OrderBy(x => x.Id)
            .Take(_limits.MaxNodeBackupSets + 1).ToListAsync(ct);
        var points = await db.ClusterRecoveryPoints.AsNoTracking().Where(x => runIds.Contains(x.BackupRunId)).OrderBy(x => x.Id)
            .Take(_limits.MaxRecoveryPoints + 1).ToListAsync(ct);
        var pointIds = points.Select(x => x.Id).ToArray();
        var nodes = await db.ClusterRecoveryPointNodes.AsNoTracking().Where(x => pointIds.Contains(x.RecoveryPointId))
            .OrderBy(x => x.RecoveryPointId).ThenBy(x => x.CitusGroupId).ThenBy(x => x.Id)
            .Take(_limits.MaxRecoveryPointNodes + 1).ToListAsync(ct);
        var artifacts = await db.BackupArtifacts.AsNoTracking().Where(x => runIds.Contains(x.BackupRunId))
            .OrderBy(x => x.BackupRunId).ThenBy(x => x.RelativePath).ThenBy(x => x.Id)
            .Take(_limits.MaxArtifacts + 1).ToListAsync(ct);
        var copies = await db.BackupDestinationCopies.AsNoTracking().Where(x => runIds.Contains(x.BackupRunId))
            .OrderBy(x => x.BackupRunId).ThenBy(x => x.Id).Take(_limits.MaxCopies + 1).ToListAsync(ct);
        EnsureCounts(clusters.Count, runs.Count, runNodes.Count, points.Count, sets.Count, nodes.Count, artifacts.Count, copies.Count, drills.Count);

        var payload = new RecoveryCatalogPayload(
            clusters.Where(x => clusterIds.Contains(x.Id)).OrderBy(x => x.Id).Select(x => new CatalogCluster(x.Id,
                SafeName(x.Name), x.PostgreSqlVersion, x.CitusVersion,
                points.Where(p => p.ClusterId == x.Id).Select(p => p.TopologyFingerprint).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).Order().ToArray())).ToArray(),
            runs.Select(x => ProjectRun(x, artifacts)).ToArray(),
            runNodes.Select(ProjectRunNode).ToArray(),
            sets.Select(ProjectSet).ToArray(),
            points.Select(ProjectPoint).ToArray(),
            nodes.Select(ProjectPointNode).ToArray(),
            artifacts.Select(ProjectArtifact).ToArray(),
            copies.Select(x => ProjectCopy(x, runs.Single(r => r.Id == x.BackupRunId), artifacts)).ToArray(),
            drills.Select(ProjectDrill).ToArray());
        ValidatePayload(payload);
        if (manifestKeys is not null) ValidateEmbeddedManifests(payload, manifestKeys);
        var payloadBytes = Canonical(payload);
        var payloadSha = Hex(SHA256.HashData(payloadBytes));
        var unsigned = new { format = "citus-manager/recovery-catalog", formatVersion = 1, keyId, keyVersion, payloadSha256 = payloadSha, payload };
        var hmac = Convert.ToBase64String(HMACSHA256.HashData(key.Span, Canonical(unsigned)));
        var envelope = new RecoveryCatalogEnvelope("citus-manager/recovery-catalog", 1, keyId, keyVersion, payloadSha, payload, hmac);
        var bytes = Canonical(envelope);
        if (bytes.Length > _limits.MaxBytes) throw new RecoveryCatalogException("Recovery catalog exceeds size limit.");
        _ = Verify(bytes, new ExactCatalogKeyResolver(keyId, keyVersion, key.ToArray()));
        return bytes;
    }

    public RecoveryCatalogProof Verify(ReadOnlySpan<byte> bytes, IManifestKeyResolver keyResolver)
    {
        Scan(bytes);
        RecoveryCatalogEnvelope envelope;
        try { envelope = JsonSerializer.Deserialize<RecoveryCatalogEnvelope>(bytes, Json)!; }
        catch (JsonException ex) { throw new RecoveryCatalogException("Recovery catalog JSON is invalid.", ex); }
        if (envelope is null || envelope.Format != "citus-manager/recovery-catalog" || envelope.FormatVersion != 1)
            throw new RecoveryCatalogException("Recovery catalog format/version is unsupported.");
        if (string.IsNullOrWhiteSpace(envelope.KeyId) || envelope.KeyVersion < 1 ||
            string.IsNullOrWhiteSpace(envelope.PayloadSha256) || string.IsNullOrWhiteSpace(envelope.HmacSha256))
            throw new RecoveryCatalogException("Recovery catalog authentication metadata is missing.");
        ValidatePayload(envelope.Payload);
        var payloadBytes = Canonical(envelope.Payload);
        var actualSha = Hex(SHA256.HashData(payloadBytes));
        if (!FixedHex(envelope.PayloadSha256, actualSha)) throw new RecoveryCatalogIntegrityException("Recovery catalog payload checksum failed.");
        if (!keyResolver.TryResolve(envelope.KeyId, envelope.KeyVersion, out var resolved) || resolved is null)
            throw new RecoveryCatalogIntegrityException("Recovery catalog verification key is unavailable.");
        var key = resolved.ToArray();
        try
        {
            ValidateKey(envelope.KeyId, envelope.KeyVersion, key);
            byte[] expected;
            try { expected = Convert.FromBase64String(envelope.HmacSha256); }
            catch (FormatException ex) { throw new RecoveryCatalogIntegrityException("Recovery catalog HMAC encoding is invalid.", ex); }
            var unsigned = new
            {
                format = envelope.Format,
                formatVersion = envelope.FormatVersion,
                keyId = envelope.KeyId,
                keyVersion = envelope.KeyVersion,
                payloadSha256 = envelope.PayloadSha256,
                payload = envelope.Payload
            };
            var actual = HMACSHA256.HashData(key, Canonical(unsigned));
            if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
                throw new RecoveryCatalogIntegrityException("Recovery catalog authentication failed.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return new(envelope.Format, envelope.FormatVersion, $"sha256:{actualSha}", envelope.KeyId,
            envelope.KeyVersion, envelope.Payload.Clusters.Count, envelope.Payload.RecoveryPoints.Count, true);
    }

    public RecoveryCatalogProof VerifyAll(ReadOnlySpan<byte> bytes, IManifestKeyResolver catalogKeys,
        IManifestKeyResolver manifestKeys)
    {
        var proof = Verify(bytes, catalogKeys);
        var envelope = JsonSerializer.Deserialize<RecoveryCatalogEnvelope>(bytes, Json)!;
        ValidateEmbeddedManifests(envelope.Payload, manifestKeys);
        return proof;
    }

    public async Task<RecoveryCatalogProof> ImportAsync(ReadOnlyMemory<byte> bytes, IManifestKeyResolver catalogKeys,
        IManifestKeyResolver manifestKeys, CancellationToken ct = default)
    {
        var proof = Verify(bytes.Span, catalogKeys);
        var envelope = JsonSerializer.Deserialize<RecoveryCatalogEnvelope>(bytes.Span, Json)!;
        ValidateEmbeddedManifests(envelope.Payload, manifestKeys);
        await EnsureNoConflictsAsync(envelope.Payload, ct);
        if (importObserver is not null) await importObserver.BeforeSaveAsync("before-transaction", ct);
        IDbContextTransaction? tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await ApplyAsync(envelope.Payload, ct);
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally { if (tx is not null) await tx.DisposeAsync(); }
        return proof with { DatabaseApplied = true };
    }

    public void ValidateEmbeddedManifests(RecoveryCatalogPayload payload, IManifestKeyResolver keys)
    {
        foreach (var descriptor in payload.RecoveryPoints.Select(x => x.Manifest)
                     .Concat(payload.BackupRuns.Where(x => x.Manifest is not null).Select(x => x.Manifest!))
                     .Distinct())
        {
            if (descriptor.FormatVersion == 1)
            {
                if (!descriptor.ExternalManifestRequired || descriptor.CanonicalJson is not null)
                    throw new RecoveryCatalogException("Legacy manifest descriptors must remain external and secretless.");
                ValidateHmac(descriptor.PersistedHmac);
                continue;
            }
            if (descriptor.FormatVersion != 2 || descriptor.ExternalManifestRequired || string.IsNullOrWhiteSpace(descriptor.CanonicalJson))
                throw new RecoveryCatalogException("Embedded manifest descriptor is invalid.");
            var bytes = Encoding.UTF8.GetBytes(descriptor.CanonicalJson);
            using var doc = JsonDocument.Parse(bytes);
            if (!doc.RootElement.TryGetProperty("formatVersion", out var version) || version.GetInt32() != 2)
                throw new RecoveryCatalogException("Catalog embeds an unsupported or secret-bearing manifest version.");
            var manifest = new ManifestV2Reader(keys).Read(bytes);
            if (!FixedBase64(descriptor.PersistedHmac, manifest.Signature.Value))
                throw new RecoveryCatalogException("Manifest metadata does not bind to embedded immutable bytes.");
        }
    }

    private async Task EnsureNoConflictsAsync(RecoveryCatalogPayload p, CancellationToken ct)
    {
        var existingClusters = await db.Clusters.AsNoTracking().Where(x => p.Clusters.Select(y => y.Id).Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        foreach (var x in p.Clusters) if (existingClusters.TryGetValue(x.Id, out var e) &&
            ((!string.IsNullOrWhiteSpace(x.PostgreSqlVersion) && !string.IsNullOrWhiteSpace(e.PostgreSqlVersion) && x.PostgreSqlVersion != e.PostgreSqlVersion) ||
             (!string.IsNullOrWhiteSpace(x.CitusVersion) && !string.IsNullOrWhiteSpace(e.CitusVersion) && x.CitusVersion != e.CitusVersion)))
                throw new RecoveryCatalogException($"Cluster ID {x.Id} has incompatible version identity.");
        var runs = await db.BackupRuns.AsNoTracking().Where(x => p.BackupRuns.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var runNodes = await db.BackupRunNodes.AsNoTracking().Where(x => p.BackupRunNodes.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var sets = await db.NodeBackupSets.AsNoTracking().Where(x => p.NodeBackupSets.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var points = await db.ClusterRecoveryPoints.AsNoTracking().Where(x => p.RecoveryPoints.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var nodes = await db.ClusterRecoveryPointNodes.AsNoTracking().Where(x => p.RecoveryPointNodes.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var artifacts = await db.BackupArtifacts.AsNoTracking().Where(x => p.Artifacts.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var copies = await db.BackupDestinationCopies.AsNoTracking().Where(x => p.Copies.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var drills = await db.RestoreDrillRuns.AsNoTracking().Where(x => p.RestoreDrills.Select(y => y.Id).Contains(x.Id)).ToListAsync(ct);
        var profiles = await db.RestoreDrillEnvironmentProfiles.AsNoTracking().Where(x => p.RestoreDrills.Select(y => y.ProfileId).Contains(x.Id)).ToListAsync(ct);
        foreach (var x in p.BackupRuns) if (runs.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectRun(e, artifacts), x)) Conflict(x.Id);
        foreach (var x in p.BackupRunNodes) if (runNodes.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectRunNode(e), x)) Conflict(x.Id);
        foreach (var x in p.NodeBackupSets) if (sets.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectSet(e), x)) Conflict(x.Id);
        foreach (var x in p.RecoveryPoints) if (points.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectPoint(e), x)) Conflict(x.Id);
        foreach (var x in p.RecoveryPointNodes) if (nodes.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectPointNode(e), x)) Conflict(x.Id);
        foreach (var x in p.Artifacts) if (artifacts.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectArtifact(e), x)) Conflict(x.Id);
        foreach (var x in p.Copies) if (copies.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectCopy(e,
            runs.Single(r => r.Id == e.BackupRunId), artifacts), x)) Conflict(x.Id);
        foreach (var x in p.RestoreDrills) if (drills.FirstOrDefault(y => y.Id == x.Id) is { } e && !Same(ProjectDrill(e), x)) Conflict(x.Id);
        foreach (var group in p.RestoreDrills.GroupBy(x => x.ProfileId)) if (profiles.FirstOrDefault(x => x.Id == group.Key) is { } profile)
            { var x = group.First(); if (profile.SourceClusterId != x.SourceClusterId || profile.TargetClusterId != x.TargetClusterId || profile.Engine != x.Engine || profile.BackupRunId != x.BackupRunId || profile.RecoveryPointId != x.RecoveryPointId || profile.ManifestSha256 != x.ManifestSha256 || profile.TopologyFingerprint != x.TopologyFingerprint) Conflict(group.Key); }
    }

    private async Task ApplyAsync(RecoveryCatalogPayload p, CancellationToken ct)
    {
        var clusterIds = await db.Clusters.Where(x => p.Clusters.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.Clusters.Where(x => !clusterIds.Contains(x.Id))) db.Clusters.Add(new ClusterProfile
        {
            Id = x.Id,
            Name = SafeName(x.Name),
            Host = $"reconcile-{x.Id:N}.invalid",
            Port = 5432,
            Database = "postgres",
            Username = null,
            ProtectedPassword = null,
            PrometheusBaseUrl = null,
            ProtectedPrometheusToken = null,
            IsEnabled = false,
            PostgreSqlVersion = x.PostgreSqlVersion,
            CitusVersion = x.CitusVersion,
            CapabilityJson = "{\"recoveryCatalogImported\":true,\"operatorReconciliationRequired\":true}",
            LastError = "Imported recovery catalog placeholder; provider/topology reconciliation required."
        });
        await SaveStageAsync("clusters", ct);
        var runIds = await db.BackupRuns.Where(x => p.BackupRuns.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.BackupRuns.Where(x => !runIds.Contains(x.Id))) db.BackupRuns.Add(new BackupRun
        {
            Id = x.Id,
            ClusterId = x.ClusterId,
            Status = x.Status,
            Engine = x.Engine,
            OperationKind = x.OperationKind,
            ConsistencyClass = x.ConsistencyClass,
            Restorability = ImportedRestorability(x.Restorability),
            MandatoryNodeGroupCount = x.MandatoryNodeGroupCount,
            CompletedMandatoryNodeGroupCount = x.CompletedMandatoryNodeGroupCount,
            RecoverySetComplete = x.RecoverySetComplete,
            ManifestJson = x.Manifest?.CanonicalJson,
            ManifestHmac = x.Manifest?.PersistedHmac,
            EnginePlanJson = x.LogicalDirectory ? "{\"logicalArtifactMode\":\"Directory\"}" : null,
            PolicySnapshotJson = CreateImportedRunMarker(x),
            CreatedAt = x.CreatedAt,
            CompletedAt = x.CompletedAt,
            LastRestoreDrillAt = x.LastRestoreDrillAt,
            LastRestoreDrillRunId = x.LastRestoreDrillRunId,
            LastRestoreDrillReportSha256 = x.LastRestoreDrillReportSha256
        });
        await SaveStageAsync("backup-runs", ct);
        var runNodeIds = await db.BackupRunNodes.Where(x => p.BackupRunNodes.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.BackupRunNodes.Where(x => !runNodeIds.Contains(x.Id))) db.BackupRunNodes.Add(new BackupRunNode
        {
            Id = x.Id,
            BackupRunId = x.BackupRunId,
            CitusGroupId = x.CitusGroupId,
            CitusNodeId = x.CitusNodeId,
            LogicalRole = x.LogicalRole,
            SourceRole = x.SourceRole,
            InstanceId = x.InstanceId,
            SystemIdentifier = x.SystemIdentifier,
            TimelineId = x.TimelineId,
            PostgresMajor = x.PostgresMajor,
            CitusVersion = x.CitusVersion,
            ProviderBackupSetId = x.ProviderBackupSetId,
            ProviderStanza = x.ProviderStanza,
            BackupStartLsn = x.BackupStartLsn,
            BackupStopLsn = x.BackupStopLsn,
            WalCoverageProbeLsn = x.WalCoverageProbeLsn,
            WalCoverageSegment = x.WalCoverageSegment,
            Status = NodeOperationStatus.Succeeded
        });
        await SaveStageAsync("backup-run-nodes", ct);
        var setIds = await db.NodeBackupSets.Where(x => p.NodeBackupSets.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.NodeBackupSets.Where(x => !setIds.Contains(x.Id))) db.NodeBackupSets.Add(new NodeBackupSet
        {
            Id = x.Id,
            ClusterId = x.ClusterId,
            CitusGroupId = x.CitusGroupId,
            Provider = x.Provider,
            ProviderRepositoryId = x.ProviderRepositoryId,
            ProviderStanza = x.ProviderStanza,
            ProviderBackupSetId = x.ProviderBackupSetId,
            Type = x.Type,
            SystemIdentifier = x.SystemIdentifier,
            TimelineId = x.TimelineId,
            PostgresMajor = x.PostgresMajor,
            BackupStartLsn = x.BackupStartLsn,
            BackupStopLsn = x.BackupStopLsn,
            StartedAt = x.StartedAt,
            CompletedAt = x.CompletedAt,
            RepositorySizeBytes = x.RepositorySizeBytes,
            ProviderMetadataJson = JsonSerializer.Serialize(new { recoveryCatalogSha256 = x.ProviderMetadataSha256, recoveryCatalogAvailable = x.IsCurrentlyAvailable }),
            Origin = x.Origin,
            IsCurrentlyAvailable = false,
            LastReconciledAt = x.LastReconciledAt
        });
        await SaveStageAsync("backup-sets", ct);
        var pointIds = await db.ClusterRecoveryPoints.Where(x => p.RecoveryPoints.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.RecoveryPoints.Where(x => !pointIds.Contains(x.Id))) db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint
        {
            Id = x.Id,
            ClusterId = x.ClusterId,
            BackupRunId = x.BackupRunId,
            Name = x.Name,
            Engine = x.Engine,
            ConsistencyClass = x.ConsistencyClass,
            Restorability = ImportedRestorability(x.Restorability),
            CoordinatorRestorePointLsn = x.CoordinatorRestorePointLsn,
            TopologyFingerprint = x.TopologyFingerprint,
            MandatoryGroupCount = x.MandatoryGroupCount,
            CoveredGroupCount = x.CoveredGroupCount,
            ManifestJson = x.Manifest.CanonicalJson ?? string.Empty,
            ManifestHmac = x.Manifest.PersistedHmac,
            CreatedAt = x.CreatedAt,
            ValidatedAt = x.ValidatedAt,
            LastRestoreDrillAt = x.LastRestoreDrillAt,
            LastRestoreDrillRunId = x.LastRestoreDrillRunId,
            LastRestoreDrillReportSha256 = x.LastRestoreDrillReportSha256,
            ExpiresAt = x.ExpiresAt,
            ReconciliationDegraded = true,
            ReconciliationReason = "ImportedRecoveryCatalogRequiresProviderReconciliation",
            ReconciliationEvidenceJson = JsonSerializer.Serialize(new { catalogRestorability = x.Restorability })
        });
        await SaveStageAsync("recovery-points", ct);
        var nodeIds = await db.ClusterRecoveryPointNodes.Where(x => p.RecoveryPointNodes.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.RecoveryPointNodes.Where(x => !nodeIds.Contains(x.Id))) db.ClusterRecoveryPointNodes.Add(new ClusterRecoveryPointNode
        {
            Id = x.Id,
            RecoveryPointId = x.RecoveryPointId,
            CitusGroupId = x.CitusGroupId,
            NodeBackupSetId = x.NodeBackupSetId,
            SystemIdentifier = x.SystemIdentifier,
            TimelineId = x.TimelineId,
            WalCoverageProbeLsn = x.WalCoverageProbeLsn,
            WalCoverageSegment = x.WalCoverageSegment,
            ProviderSnapshotId = x.ProviderSnapshotId
        });
        var artifactIds = await db.BackupArtifacts.Where(x => p.Artifacts.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.Artifacts.Where(x => !artifactIds.Contains(x.Id))) db.BackupArtifacts.Add(new BackupArtifact
        {
            Id = x.Id,
            BackupRunId = x.BackupRunId,
            BackupRunNodeId = x.BackupRunNodeId,
            Kind = x.Kind,
            RelativePath = x.RelativePath,
            PlainLength = x.PlainLength,
            StoredLength = x.StoredLength,
            Sha256 = x.Sha256,
            ContentType = x.ContentType,
            RequiredForRestore = x.RequiredForRestore,
            EncryptionMetadataJson = x.EncryptionKeyId is null ? null : JsonSerializer.Serialize(new { algorithm = "external", keyId = x.EncryptionKeyId })
        });
        var storageIds = await db.StorageProfiles.Where(x => p.Copies.Select(y => y.StorageProfileId).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in p.Copies.Select(x => x.StorageProfileId).Distinct().Where(x => !storageIds.Contains(x))) db.StorageProfiles.Add(new StorageProfile { Id = id, Name = $"Recovered {id:N}", Type = StorageType.Local, CurrentVersion = 1, IsEnabled = false });
        await SaveStageAsync("artifacts-and-storage", ct);
        var copyIds = await db.BackupDestinationCopies.Where(x => p.Copies.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.Copies.Where(x => !copyIds.Contains(x.Id))) db.BackupDestinationCopies.Add(new BackupDestinationCopy { Id = x.Id, BackupRunId = x.BackupRunId, StorageProfileId = x.StorageProfileId, StorageProfileVersion = x.StorageProfileVersion, ProtectedStorageSnapshot = string.Empty, Status = x.Status, ManifestCommitted = x.ManifestCommitted, ObjectPrefix = x.ObjectPrefix });
        var profileIds = await db.RestoreDrillEnvironmentProfiles.Where(x => p.RestoreDrills.Select(y => y.ProfileId).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var group in p.RestoreDrills.GroupBy(x => x.ProfileId).Where(x => !profileIds.Contains(x.Key)))
        {
            var x = group.OrderBy(y => y.CreatedAt).First();
            db.RestoreDrillEnvironmentProfiles.Add(new RestoreDrillEnvironmentProfile { Id = x.ProfileId, Name = $"Recovered {x.ProfileId:N}", SourceClusterId = x.SourceClusterId, TargetClusterId = x.TargetClusterId, Engine = x.Engine, BackupRunId = x.BackupRunId, RecoveryPointId = x.RecoveryPointId, ManifestSha256 = x.ManifestSha256, TopologyFingerprint = x.TopologyFingerprint, EnginePlanJson = "{}", NetworkIsolated = true, CleanupAdapter = "RecoveryCatalogPlaceholder", CleanupConfigurationProfileId = string.Empty, IsEnabled = false });
        }
        await SaveStageAsync("copies-and-drill-profiles", ct);
        var drillIds = await db.RestoreDrillRuns.Where(x => p.RestoreDrills.Select(y => y.Id).Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var x in p.RestoreDrills.Where(x => !drillIds.Contains(x.Id))) db.RestoreDrillRuns.Add(new RestoreDrillRun { Id = x.Id, ProfileId = x.ProfileId, ProfileVersion = 1, SourceClusterId = x.SourceClusterId, TargetClusterId = x.TargetClusterId, Engine = x.Engine, BackupRunId = x.BackupRunId, RecoveryPointId = x.RecoveryPointId, ManifestSha256 = x.ManifestSha256, TopologyFingerprint = x.TopologyFingerprint, EnginePlanJson = "{}", EnginePlanSha256 = x.EnginePlanSha256, CleanupAdapter = "RecoveryCatalogPlaceholder", CleanupConfigurationProfileId = string.Empty, Status = x.Status, CleanupStatus = RestoreDrillCleanupStatus.Succeeded, CurrentPhase = "ImportedEvidence", ScheduledFor = x.ScheduledFor, CreatedAt = x.CreatedAt, CompletedAt = x.CompletedAt, ValidationPassed = x.ValidationPassed, EngineResultSha256 = x.EngineResultSha256, CleanupEvidenceSha256 = x.CleanupEvidenceSha256, ReportSha256 = x.ReportSha256 });
        await SaveStageAsync("restore-drills", ct);
    }

    private static BackupRestorability ImportedRestorability(BackupRestorability source) => source switch
    {
        BackupRestorability.Invalid or BackupRestorability.Expired => source,
        _ => BackupRestorability.Unknown
    };

    private static CatalogBackupRun ProjectRun(BackupRun x, IReadOnlyList<BackupArtifact> artifacts)
    {
        var marker = ReadImportedRunMarker(x.PolicySnapshotJson);
        var directory = marker?.LogicalDirectory ?? IsLogicalDirectory(x, artifacts);
        var manifest = directory ? marker?.Manifest : marker?.Manifest ?? ManifestDescriptor(x.ManifestJson, x.ManifestHmac);
        var restorability = marker?.Restorability ?? x.Restorability;
        return new(x.Id, x.ClusterId, x.Status, x.Engine, x.OperationKind, x.ConsistencyClass, restorability,
            x.MandatoryNodeGroupCount, x.CompletedMandatoryNodeGroupCount, x.RecoverySetComplete, manifest, directory,
            x.CreatedAt, x.CompletedAt, x.LastRestoreDrillAt, x.LastRestoreDrillRunId, x.LastRestoreDrillReportSha256);
    }

    private static CatalogBackupRunNode ProjectRunNode(BackupRunNode x) => new(x.Id, x.BackupRunId, x.CitusGroupId,
        x.CitusNodeId, x.LogicalRole, x.SourceRole, x.InstanceId, x.SystemIdentifier, x.TimelineId, x.PostgresMajor,
        x.CitusVersion, x.ProviderBackupSetId, x.ProviderStanza, x.BackupStartLsn, x.BackupStopLsn,
        x.WalCoverageProbeLsn, x.WalCoverageSegment);

    private static CatalogNodeBackupSet ProjectSet(NodeBackupSet x) => new(x.Id, x.ClusterId, x.CitusGroupId, x.Provider,
        x.ProviderRepositoryId, x.ProviderStanza, x.ProviderBackupSetId, x.Type, x.SystemIdentifier, x.TimelineId,
        x.PostgresMajor, x.BackupStartLsn, x.BackupStopLsn, x.StartedAt, x.CompletedAt, x.RepositorySizeBytes,
        ProviderMetadataProof(x.ProviderMetadataJson), x.Origin, ImportedAvailability(x.ProviderMetadataJson) ?? x.IsCurrentlyAvailable,
        x.LastReconciledAt);

    private static CatalogRecoveryPoint ProjectPoint(ClusterRecoveryPoint x) => new(x.Id, x.ClusterId, x.BackupRunId,
        x.Name, x.Engine, x.ConsistencyClass, ImportedPointRestorability(x.ReconciliationEvidenceJson) ?? x.Restorability,
        x.CoordinatorRestorePointLsn, x.TopologyFingerprint, x.MandatoryGroupCount, x.CoveredGroupCount,
        ManifestDescriptor(x.ManifestJson, x.ManifestHmac) ?? throw new RecoveryCatalogException("Recovery point manifest is missing."),
        x.CreatedAt, x.ValidatedAt, x.LastRestoreDrillAt, x.LastRestoreDrillRunId, x.LastRestoreDrillReportSha256, x.ExpiresAt);

    private static CatalogRecoveryPointNode ProjectPointNode(ClusterRecoveryPointNode x) => new(x.Id, x.RecoveryPointId,
        x.CitusGroupId, x.NodeBackupSetId, x.SystemIdentifier, x.TimelineId, x.WalCoverageProbeLsn, x.WalCoverageSegment,
        x.ProviderSnapshotId);

    private static CatalogArtifact ProjectArtifact(BackupArtifact x) => new(x.Id, x.BackupRunId, x.BackupRunNodeId, x.Kind,
        Services.BackupArtifacts.ArtifactRelativePath.Validate(x.RelativePath), x.PlainLength, x.StoredLength, x.Sha256,
        x.ContentType, x.RequiredForRestore, ExtractEncryptionKeyId(x.EncryptionMetadataJson));

    private static CatalogCopy ProjectCopy(BackupDestinationCopy x, BackupRun run, IReadOnlyList<BackupArtifact> artifacts)
    {
        var prefix = string.IsNullOrWhiteSpace(x.ObjectPrefix) ? null : Services.BackupArtifacts.ArtifactRelativePath.Validate(x.ObjectPrefix);
        if (prefix is null) return new(x.Id, x.BackupRunId, x.StorageProfileId, x.StorageProfileVersion, x.Status, x.ManifestCommitted, null, null, null);
        CatalogManifestObjectKind kind; string name;
        var projected = ProjectRun(run, artifacts);
        if (projected.LogicalDirectory) { kind = CatalogManifestObjectKind.LogicalDirectory; name = Services.BackupArtifacts.LogicalDirectoryArtifactProducer.ManifestFileName; }
        else if (projected.Manifest?.FormatVersion == 1) { kind = CatalogManifestObjectKind.LegacyV1; name = "manifest.v1.json"; }
        else { kind = CatalogManifestObjectKind.ManifestV2; name = "manifest.v2.json"; }
        return new(x.Id, x.BackupRunId, x.StorageProfileId, x.StorageProfileVersion, x.Status, x.ManifestCommitted, prefix,
            Services.BackupArtifacts.ArtifactRelativePath.Validate($"{prefix}/{name}"), kind);
    }

    private static CatalogRestoreDrill ProjectDrill(RestoreDrillRun x) => new(x.Id, x.ProfileId, x.SourceClusterId,
        x.TargetClusterId, x.BackupRunId, x.RecoveryPointId, x.Engine, x.Status, x.ValidationPassed, x.ManifestSha256,
        x.TopologyFingerprint, x.EnginePlanSha256, x.EngineResultSha256, x.CleanupEvidenceSha256, x.ReportSha256,
        x.ScheduledFor, x.CreatedAt, x.CompletedAt);

    private static bool Same<T>(T left, T right) => CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Canonical(left)), SHA256.HashData(Canonical(right)));

    private static CatalogManifestDescriptor? ManifestDescriptor(string? json, string? persistedHmac)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("formatVersion", out var versionElement) || !versionElement.TryGetInt32(out var version))
                throw new RecoveryCatalogException("Manifest version is missing.");
            if (version == 1)
            {
                var hmac = !string.IsNullOrWhiteSpace(persistedHmac) ? persistedHmac :
                    doc.RootElement.TryGetProperty("hmacSha256", out var h) ? h.GetString() : null;
                ValidateHmac(hmac); return new(1, null, hmac!, true);
            }
            if (version != 2) throw new RecoveryCatalogException("Manifest version is unsupported.");
            RejectSecretProperties(doc.RootElement); ValidateHmac(persistedHmac);
            return new(2, Encoding.UTF8.GetString(ManifestCanonicalizer.Canonicalize(doc.RootElement)), persistedHmac!, false);
        }
        catch (JsonException ex) { throw new RecoveryCatalogException("Embedded manifest JSON is invalid.", ex); }
    }

    private sealed record ImportedRunMarker(CatalogManifestDescriptor? Manifest, bool LogicalDirectory,
        BackupRestorability Restorability);
    private static string CreateImportedRunMarker(CatalogBackupRun x) => JsonSerializer.Serialize(new
    {
        recoveryCatalogImported = true,
        operatorReconciliationRequired = true,
        catalogManifest = x.Manifest,
        logicalDirectory = x.LogicalDirectory,
        catalogRestorability = x.Restorability
    }, Json);
    private static ImportedRunMarker? ReadImportedRunMarker(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var d = JsonDocument.Parse(json); var r = d.RootElement; if (!r.TryGetProperty("recoveryCatalogImported", out var imported) || !imported.GetBoolean()) return null;
            var manifest = r.TryGetProperty("catalogManifest", out var m) && m.ValueKind != JsonValueKind.Null ? m.Deserialize<CatalogManifestDescriptor>(Json) : null;
            var directory = r.TryGetProperty("logicalDirectory", out var ld) && ld.GetBoolean();
            var restorability = r.TryGetProperty("catalogRestorability", out var rr) ? rr.Deserialize<BackupRestorability>(Json) : BackupRestorability.Unknown;
            return new(manifest, directory, restorability);
        }
        catch (JsonException) { return null; }
    }
    private static bool IsLogicalDirectory(BackupRun run, IReadOnlyList<BackupArtifact> artifacts) =>
        run.Engine == BackupEngine.LogicalPortable && ((run.EnginePlanJson?.Contains("Directory", StringComparison.OrdinalIgnoreCase) ?? false) ||
        artifacts.Any(x => x.BackupRunId == run.Id && x.RelativePath.EndsWith(Services.BackupArtifacts.LogicalDirectoryArtifactProducer.ManifestFileName, StringComparison.Ordinal)));
    private static BackupRestorability? ImportedPointRestorability(string? json) { if (string.IsNullOrWhiteSpace(json)) return null; try { using var d = JsonDocument.Parse(json); return d.RootElement.TryGetProperty("catalogRestorability", out var x) ? x.Deserialize<BackupRestorability>(Json) : null; } catch (JsonException) { return null; } }
    private static bool? ImportedAvailability(string? json) { if (string.IsNullOrWhiteSpace(json)) return null; try { using var d = JsonDocument.Parse(json); return d.RootElement.TryGetProperty("recoveryCatalogAvailable", out var x) ? x.GetBoolean() : null; } catch (JsonException) { return null; } }
    private async Task SaveStageAsync(string stage, CancellationToken ct) { if (importObserver is not null) await importObserver.BeforeSaveAsync(stage, ct); await db.SaveChangesAsync(ct); }

    private void ValidatePayload(RecoveryCatalogPayload? p)
    {
        if (p is null) throw new RecoveryCatalogException("Recovery catalog payload is missing.");
        if (p.Clusters is null || p.BackupRuns is null || p.BackupRunNodes is null || p.NodeBackupSets is null ||
           p.RecoveryPoints is null || p.RecoveryPointNodes is null || p.Artifacts is null || p.Copies is null || p.RestoreDrills is null)
            throw new RecoveryCatalogException("Recovery catalog collection is missing.");
        if (p.Clusters.Any(x => x is null) || p.BackupRuns.Any(x => x is null) || p.BackupRunNodes.Any(x => x is null) ||
           p.NodeBackupSets.Any(x => x is null) || p.RecoveryPoints.Any(x => x is null) || p.RecoveryPointNodes.Any(x => x is null) ||
           p.Artifacts.Any(x => x is null) || p.Copies.Any(x => x is null) || p.RestoreDrills.Any(x => x is null))
            throw new RecoveryCatalogException("Recovery catalog collection contains null.");
        EnsureCounts(p.Clusters.Count, p.BackupRuns.Count, p.BackupRunNodes.Count, p.RecoveryPoints.Count,
            p.NodeBackupSets.Count, p.RecoveryPointNodes.Count, p.Artifacts.Count, p.Copies.Count, p.RestoreDrills.Count);
        Unique(p.Clusters.Select(x => x.Id), "cluster"); Unique(p.BackupRuns.Select(x => x.Id), "backup run");
        Unique(p.BackupRunNodes.Select(x => x.Id), "backup run node");
        Unique(p.NodeBackupSets.Select(x => x.Id), "backup set"); Unique(p.RecoveryPoints.Select(x => x.Id), "recovery point");
        Unique(p.RecoveryPointNodes.Select(x => x.Id), "recovery point node"); Unique(p.Artifacts.Select(x => x.Id), "artifact");
        Unique(p.Copies.Select(x => x.Id), "copy"); Unique(p.RestoreDrills.Select(x => x.Id), "restore drill");
        if (p.Clusters.Any(x => x.Id == Guid.Empty) || p.BackupRuns.Any(x => x.Id == Guid.Empty || x.ClusterId == Guid.Empty) ||
           p.NodeBackupSets.Any(x => x.Id == Guid.Empty || x.ClusterId == Guid.Empty) ||
           p.RecoveryPoints.Any(x => x.Id == Guid.Empty || x.ClusterId == Guid.Empty || x.BackupRunId == Guid.Empty) ||
           p.BackupRunNodes.Any(x => x.Id <= 0 || x.BackupRunId == Guid.Empty) || p.RecoveryPointNodes.Any(x => x.Id <= 0 || x.RecoveryPointId == Guid.Empty) ||
           p.Artifacts.Any(x => x.Id <= 0 || x.BackupRunId == Guid.Empty) || p.Copies.Any(x => x.Id <= 0 || x.BackupRunId == Guid.Empty || x.StorageProfileId == Guid.Empty) ||
           p.RestoreDrills.Any(x => x.Id == Guid.Empty || x.ProfileId == Guid.Empty || x.SourceClusterId == Guid.Empty || x.TargetClusterId == Guid.Empty || x.BackupRunId == Guid.Empty))
            throw new RecoveryCatalogException("Recovery catalog identity is invalid.");
        var clusters = p.Clusters.Select(x => x.Id).ToHashSet(); var runs = p.BackupRuns.Select(x => x.Id).ToHashSet();
        var sets = p.NodeBackupSets.Select(x => x.Id).ToHashSet(); var points = p.RecoveryPoints.Select(x => x.Id).ToHashSet();
        var runNodes = p.BackupRunNodes.Select(x => x.Id).ToHashSet();
        if (p.BackupRuns.Any(x => !clusters.Contains(x.ClusterId)) || p.NodeBackupSets.Any(x => !clusters.Contains(x.ClusterId)) ||
           p.BackupRunNodes.Any(x => !runs.Contains(x.BackupRunId)) ||
           p.RecoveryPoints.Any(x => !clusters.Contains(x.ClusterId) || !runs.Contains(x.BackupRunId)) ||
           p.RecoveryPointNodes.Any(x => !points.Contains(x.RecoveryPointId) || (x.NodeBackupSetId is not null && !sets.Contains(x.NodeBackupSetId.Value))) ||
           p.Artifacts.Any(x => !runs.Contains(x.BackupRunId) || (x.BackupRunNodeId is not null && !runNodes.Contains(x.BackupRunNodeId.Value))) || p.Copies.Any(x => !runs.Contains(x.BackupRunId)) ||
           p.RestoreDrills.Any(x => !clusters.Contains(x.SourceClusterId) || !clusters.Contains(x.TargetClusterId) || !runs.Contains(x.BackupRunId) || (x.RecoveryPointId is not null && !points.Contains(x.RecoveryPointId.Value))))
            throw new RecoveryCatalogException("Recovery catalog contains a missing dependency.");
        if (p.BackupRunNodes.GroupBy(x => new { x.BackupRunId, x.CitusGroupId }).Any(x => x.Count() != 1) ||
           p.RecoveryPointNodes.GroupBy(x => new { x.RecoveryPointId, x.CitusGroupId }).Any(x => x.Count() != 1) ||
           p.NodeBackupSets.GroupBy(x => new { x.Provider, x.ProviderRepositoryId, x.ProviderStanza, x.ProviderBackupSetId }).Any(x => x.Count() != 1) ||
           p.Artifacts.GroupBy(x => new { x.BackupRunId, x.RelativePath }).Any(x => x.Count() != 1) ||
           p.Copies.GroupBy(x => new { x.BackupRunId, x.StorageProfileId }).Any(x => x.Count() != 1) ||
           p.RestoreDrills.GroupBy(x => x.ProfileId).Any(g => g.Select(x => new { x.SourceClusterId, x.TargetClusterId, x.Engine }).Distinct().Count() != 1))
            throw new RecoveryCatalogException("Recovery catalog contains duplicate semantic identities.");
        foreach (var x in p.Clusters) { Required(x.Name); if (x.TopologyFingerprints is null || x.TopologyFingerprints.Any(y => string.IsNullOrWhiteSpace(y))) throw new RecoveryCatalogException("Cluster topology evidence is invalid."); foreach (var hash in x.TopologyFingerprints) ValidateSha(hash); }
        foreach (var x in p.BackupRuns) { Defined(x.Status); Defined(x.Engine); Defined(x.OperationKind); Defined(x.ConsistencyClass); Defined(x.Restorability); if (x.MandatoryNodeGroupCount < 0 || x.CompletedMandatoryNodeGroupCount < 0 || x.CompletedMandatoryNodeGroupCount > x.MandatoryNodeGroupCount || (x.CompletedAt is { } completed && completed < x.CreatedAt)) throw new RecoveryCatalogException("Backup run evidence is invalid."); ValidateManifestDescriptor(x.Manifest); OptionalSha(x.LastRestoreDrillReportSha256); }
        foreach (var x in p.BackupRunNodes) { Required(x.LogicalRole); Required(x.SourceRole); Required(x.SystemIdentifier); if (x.CitusGroupId < 0 || x.TimelineId <= 0 || x.PostgresMajor is < 10 or > 99) throw new RecoveryCatalogException("Backup run node evidence is invalid."); }
        foreach (var x in p.NodeBackupSets) { Defined(x.Type); Defined(x.Origin); Required(x.Provider); Required(x.ProviderRepositoryId); Required(x.ProviderStanza); Required(x.ProviderBackupSetId); Required(x.SystemIdentifier); Required(x.BackupStartLsn); Required(x.BackupStopLsn); ValidateSha(x.ProviderMetadataSha256); if (x.CitusGroupId < 0 || x.TimelineId <= 0 || x.PostgresMajor is < 10 or > 99 || x.CompletedAt < x.StartedAt || x.RepositorySizeBytes < 0) throw new RecoveryCatalogException("Backup set evidence is invalid."); }
        foreach (var x in p.Artifacts) { Defined(x.Kind); Services.BackupArtifacts.ArtifactRelativePath.Validate(x.RelativePath); ValidateSha(x.Sha256); if (x.PlainLength < 0 || x.StoredLength < 0) throw new RecoveryCatalogException("Artifact length is invalid."); if (x.BackupRunNodeId is { } nid && p.BackupRunNodes.Single(n => n.Id == nid).BackupRunId != x.BackupRunId) throw new RecoveryCatalogException("Artifact run-node binding is invalid."); }
        foreach (var x in p.RecoveryPoints) { Defined(x.Engine); Defined(x.ConsistencyClass); Defined(x.Restorability); Required(x.Name); Required(x.TopologyFingerprint); ValidateSha(x.TopologyFingerprint); if (x.CoveredGroupCount < 0 || x.MandatoryGroupCount < 0 || x.CoveredGroupCount > x.MandatoryGroupCount || (x.ValidatedAt is { } validated && validated < x.CreatedAt)) throw new RecoveryCatalogException("Recovery coverage is invalid."); ValidateManifestDescriptor(x.Manifest); OptionalSha(x.LastRestoreDrillReportSha256); }
        foreach (var x in p.RecoveryPointNodes) { Required(x.SystemIdentifier); if (x.CitusGroupId < 0 || x.TimelineId <= 0) throw new RecoveryCatalogException("Recovery point node evidence is invalid."); }
        foreach (var x in p.Copies)
        {
            Defined(x.Status); if (x.StorageProfileVersion < 1) throw new RecoveryCatalogException("Copy storage version is invalid.");
            if (x.ObjectPrefix is not null) Services.BackupArtifacts.ArtifactRelativePath.Validate(x.ObjectPrefix);
            if (x.ManifestObjectPath is not null) Services.BackupArtifacts.ArtifactRelativePath.Validate(x.ManifestObjectPath);
            if (x.ManifestCommitted && (x.ObjectPrefix is null || x.ManifestObjectPath is null || x.ManifestKind is null)) throw new RecoveryCatalogException("Committed copy manifest reference is missing.");
            if (x.ManifestKind is { } kind) { Defined(kind); var run = p.BackupRuns.Single(r => r.Id == x.BackupRunId); var expected = kind switch { CatalogManifestObjectKind.LegacyV1 => "manifest.v1.json", CatalogManifestObjectKind.ManifestV2 => "manifest.v2.json", CatalogManifestObjectKind.LogicalDirectory => Services.BackupArtifacts.LogicalDirectoryArtifactProducer.ManifestFileName, _ => throw new RecoveryCatalogException("Manifest kind is invalid.") }; if (x.ManifestObjectPath != $"{x.ObjectPrefix}/{expected}" || (kind == CatalogManifestObjectKind.LegacyV1 && (run.Engine != BackupEngine.LogicalPortable || run.Manifest?.FormatVersion != 1)) || (kind == CatalogManifestObjectKind.LogicalDirectory && (run.Engine != BackupEngine.LogicalPortable || !run.LogicalDirectory)) || (kind == CatalogManifestObjectKind.ManifestV2 && run.Manifest?.FormatVersion != 2)) throw new RecoveryCatalogException("Copy manifest reference is incompatible with backup engine."); }
        }
        foreach (var x in p.RestoreDrills) { Defined(x.Engine); Defined(x.Status); if (x.ValidationPassed) { ValidateSha(x.ManifestSha256); ValidateSha(x.TopologyFingerprint); ValidateSha(x.EnginePlanSha256); } else { OptionalSha(x.ManifestSha256); OptionalSha(x.TopologyFingerprint); OptionalSha(x.EnginePlanSha256); } OptionalSha(x.EngineResultSha256); OptionalSha(x.CleanupEvidenceSha256); OptionalSha(x.ReportSha256); if (x.CompletedAt is { } completed && completed < x.CreatedAt) throw new RecoveryCatalogException("Restore drill timestamps are invalid."); }
    }

    private void EnsureCounts(int clusters, int runs, int runNodes, int points, int sets, int nodes, int artifacts, int copies, int drills)
    {
        if (clusters > _limits.MaxClusters || runs > _limits.MaxBackupRuns || runNodes > _limits.MaxBackupRunNodes || points > _limits.MaxRecoveryPoints || sets > _limits.MaxNodeBackupSets || nodes > _limits.MaxRecoveryPointNodes || artifacts > _limits.MaxArtifacts || copies > _limits.MaxCopies || drills > _limits.MaxDrills)
            throw new RecoveryCatalogException("Recovery catalog count limit exceeded.");
    }

    private void Scan(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > _limits.MaxBytes) throw new RecoveryCatalogException("Recovery catalog size is invalid.");
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 }); var objects = new Stack<HashSet<string>>(); var tokens = 0;
        try
        {
            while (reader.Read())
            {
                if (++tokens > _limits.MaxTokens) throw new RecoveryCatalogException("Recovery catalog token limit exceeded.");
                if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName && !objects.Peek().Add(reader.GetString()!)) throw new RecoveryCatalogException("Recovery catalog contains duplicate JSON properties.");
                else if (reader.TokenType == JsonTokenType.String && (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) > _limits.MaxStringBytes) throw new RecoveryCatalogException("Recovery catalog string limit exceeded.");
            }
        }
        catch (JsonException ex) { throw new RecoveryCatalogException("Recovery catalog JSON is invalid.", ex); }
    }

    private static void RejectSecretProperties(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject())
            {
                var normalized = p.Name.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
                var allowedId = normalized.EndsWith("keyid", StringComparison.Ordinal) || normalized.EndsWith("keyversion", StringComparison.Ordinal) || normalized == "containssecrets";
                if (!allowedId && (normalized.Contains("password", StringComparison.Ordinal) || normalized.Contains("credential", StringComparison.Ordinal) ||
                    normalized.Contains("privatekey", StringComparison.Ordinal) || normalized.Contains("protected", StringComparison.Ordinal) ||
                    normalized.Contains("connectionstring", StringComparison.Ordinal) || normalized.Contains("secret", StringComparison.Ordinal) ||
                    normalized.Contains("token", StringComparison.Ordinal) || normalized.Contains("apikey", StringComparison.Ordinal) ||
                    normalized.Contains("accesskey", StringComparison.Ordinal) || normalized.Contains("bearer", StringComparison.Ordinal) ||
                    normalized.Contains("enrollment", StringComparison.Ordinal) || normalized.Contains("certificateprivate", StringComparison.Ordinal)))
                    throw new RecoveryCatalogException("Recovery catalog source contains a secret-bearing field.");
                RejectSecretProperties(p.Value);
            }
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) RejectSecretProperties(x);
    }
    private static string? ExtractEncryptionKeyId(string? json) { if (string.IsNullOrWhiteSpace(json)) return null; using var d = JsonDocument.Parse(json); RejectSecretProperties(d.RootElement); return d.RootElement.TryGetProperty("keyId", out var x) ? x.GetString() : null; }
    private static string ProviderMetadataProof(string? json) { if (string.IsNullOrWhiteSpace(json)) return Hex(SHA256.HashData("{}"u8)); try { using var d = JsonDocument.Parse(json); if (d.RootElement.TryGetProperty("recoveryCatalogSha256", out var p) && p.ValueKind == JsonValueKind.String) { var value = p.GetString()!; ValidateSha(value); return value; } return Hex(SHA256.HashData(ManifestCanonicalizer.Canonicalize(d.RootElement))); } catch (JsonException ex) { throw new RecoveryCatalogException("Provider metadata JSON is invalid.", ex); } }
    private static void Conflict(object id) => throw new RecoveryCatalogException($"Immutable ID {id} already exists with different content.");
    private static string SafeName(string value) => value.Length <= 120 ? value : value[..120];
    private static void ValidateSha(string value) { var v = value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value; if (v.Length != 64) throw new RecoveryCatalogException("SHA-256 metadata is invalid."); try { Convert.FromHexString(v); } catch (FormatException ex) { throw new RecoveryCatalogException("SHA-256 metadata is invalid.", ex); } }
    private static void OptionalSha(string? value) { if (!string.IsNullOrWhiteSpace(value)) ValidateSha(value); }
    private static void ValidateHmac(string? value) { if (string.IsNullOrWhiteSpace(value)) throw new RecoveryCatalogException("Manifest HMAC metadata is missing."); try { var bytes = Convert.FromBase64String(value); if (bytes.Length != 32) throw new RecoveryCatalogException("Manifest HMAC metadata is invalid."); } catch (FormatException ex) { throw new RecoveryCatalogException("Manifest HMAC metadata is invalid.", ex); } }
    private static bool FixedBase64(string left, string right) { try { var a = Convert.FromBase64String(left); var b = Convert.FromBase64String(right); return a.Length == 32 && b.Length == 32 && CryptographicOperations.FixedTimeEquals(a, b); } catch (FormatException) { return false; } }
    private static void ValidateManifestDescriptor(CatalogManifestDescriptor? descriptor) { if (descriptor is null) return; if (descriptor.FormatVersion == 1) { if (!descriptor.ExternalManifestRequired || descriptor.CanonicalJson is not null) throw new RecoveryCatalogException("Legacy manifest descriptor is invalid."); ValidateHmac(descriptor.PersistedHmac); return; } if (descriptor.FormatVersion != 2 || descriptor.ExternalManifestRequired || string.IsNullOrWhiteSpace(descriptor.CanonicalJson)) throw new RecoveryCatalogException("Manifest descriptor is invalid."); ValidateHmac(descriptor.PersistedHmac); using var d = JsonDocument.Parse(descriptor.CanonicalJson); RejectSecretProperties(d.RootElement); }
    private static void Required(string? value) { if (string.IsNullOrWhiteSpace(value) || value.Length > 4096) throw new RecoveryCatalogException("Required catalog text is invalid."); }
    private static void Defined<T>(T value) where T : struct, Enum { if (!Enum.IsDefined(value)) throw new RecoveryCatalogException("Catalog enum value is unknown."); }
    private static void ValidateKey(string id, int version, ReadOnlySpan<byte> key) { if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || version < 1 || key.Length < 32) throw new RecoveryCatalogException("Catalog key identity/version/material is invalid."); }
    private static byte[] Canonical<T>(T value) { using var d = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(value, Json)); return ManifestCanonicalizer.Canonicalize(d.RootElement); }
    private static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexStringLower(b);
    private static bool FixedHex(string expected, string actual) { try { var e = Convert.FromHexString(expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? expected[7..] : expected); var a = Convert.FromHexString(actual); return e.Length == a.Length && CryptographicOperations.FixedTimeEquals(e, a); } catch { return false; } }
    private static void Unique<T>(IEnumerable<T> ids, string kind) where T : notnull { var s = new HashSet<T>(); foreach (var id in ids) if (!s.Add(id)) throw new RecoveryCatalogException($"Recovery catalog contains duplicate {kind} IDs."); }
    private static string CatalogHash(object value) => Hex(SHA256.HashData(Canonical(value)));
}

public sealed class ExactCatalogKeyResolver(string keyId, int keyVersion, byte[] key) : IManifestKeyResolver
{
    public bool TryResolve(string id, int version, out byte[] value) { if (id == keyId && version == keyVersion) { value = key.ToArray(); return true; } value = []; return false; }
}
