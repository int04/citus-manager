using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;
using CaptureWalCoverageProbePayloadV1 = CitusManager.Contracts.CaptureWalCoverageProbePayloadV1;
using CaptureWalCoverageProbeResultV1 = CitusManager.Contracts.CaptureWalCoverageProbeResultV1;

namespace CitusManager.Services;

public sealed record CommitPhysicalRecoveryPointRequestV1(
    int SchemaVersion, Guid BackupRunId, Guid RestorePointOperationId, string IdempotencyKey);

public sealed record PhysicalRecoveryPointNodeResponseV1(
    int CitusGroupId, Guid NodeBackupSetId, string Provider, string RepositoryId, string Stanza,
    string BackupSetId, string SystemIdentifier, int TimelineId, int PostgresMajor,
    string BackupStopLsn, string WalCoverageProbeLsn, string WalCoverageSegment,
    DateTimeOffset BackupCompletedAt, DateTimeOffset WalCoveredAt, long BaseBackupAgeAtPointSeconds);

public sealed record PhysicalRecoveryPointResponseV1(
    Guid Id, Guid ClusterId, Guid BackupRunId, string Name, string Status,
    string CoordinatorRestorePointLsn, string TopologyFingerprint,
    int MandatoryGroupCount, int CoveredGroupCount, double CoveragePercent,
    DateTimeOffset CapturedAt, DateTimeOffset ValidatedAt, long AgeSeconds, long RpoSeconds,
    bool RequiredManifestCommitted, bool SecondaryCopiesHealthy,
    bool ReconciliationDegraded, string? ReconciliationReason,
    DateTimeOffset? LastReconciledAt, DateTimeOffset? NextReconcileAt,
    IReadOnlyList<PhysicalRecoveryPointNodeResponseV1> Nodes);

public sealed record PhysicalRecoveryPointListResponseV1(
    Guid ClusterId, int Page, int PageSize, int TotalCount, bool HasMore,
    IReadOnlyList<PhysicalRecoveryPointResponseV1> RecoveryPoints);

public interface IPhysicalRecoveryPointManifestService
{
    Task<PhysicalRecoveryPointResponseV1> CommitAsync(
        CommitPhysicalRecoveryPointRequestV1 request, CancellationToken cancellationToken);
    Task<PhysicalRecoveryPointListResponseV1> ListAsync(
        Guid clusterId, int page, int pageSize, CancellationToken cancellationToken);
}

public sealed partial class PhysicalRecoveryPointManifestService(
    ControlDbContext db,
    IArtifactCommitter committer,
    IBackupStorageProviderFactory storageFactory,
    IBackupSecretProtector secrets,
    IManifestKeyResolver keyResolver,
    IPhysicalBackupLeaseService leases,
    TimeProvider timeProvider) : IPhysicalRecoveryPointManifestService
{
    internal const string ManifestPathName = "manifest.v2.json";
    internal const string CommitStepName = "CommitRecoveryManifestV2";
    private const int MaximumGroups = RecoveryScaleGuards.MaximumMandatoryGroups;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PhysicalRecoveryPointResponseV1> CommitAsync(
        CommitPhysicalRecoveryPointRequestV1 request, CancellationToken cancellationToken)
    {
        ValidateRequest(request);
        var owner = $"manifest-{Guid.NewGuid():N}";
        await using var lease = await leases.TryAcquireAsync(
            $"recovery-point-commit:{request.BackupRunId:N}", request.BackupRunId, owner, cancellationToken)
            ?? throw new InvalidOperationException("Another manager owns this recovery-point manifest commit.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.LeaseLost);
        var ct = linked.Token;

        var evidence = await LoadEvidenceAsync(request, ct);
        var inputHash = CommitInputHash(request, evidence.Report);
        var pointId = DeterministicGuid(inputHash);
        var existing = await db.ClusterRecoveryPoints.AsNoTracking().Include(x => x.Nodes)
            .SingleOrDefaultAsync(x => x.BackupRunId == request.BackupRunId, ct);
        if (existing is not null)
        {
            EnsureExistingMatches(existing, pointId, inputHash);
            await RetrySecondaryCopiesAsync(evidence, existing.ManifestJson, inputHash, ct);
            return await MapAsync(existing.ClusterId, existing.Id, ct);
        }

        var manifest = BuildManifest(pointId, evidence, inputHash);
        if (await db.ClusterRecoveryPoints.AsNoTracking().AnyAsync(x => x.ClusterId == evidence.Run.ClusterId &&
                x.Name == manifest.RecoveryPoint!.Name && x.BackupRunId != evidence.Run.Id, ct))
            throw new InvalidOperationException("This captured restore-point name is already bound to another immutable recovery set.");
        var writer = new ManifestV2Writer(keyResolver);
        var written = writer.Write(manifest);
        _ = new ManifestV2Reader(keyResolver).Read(written.CanonicalBytes);
        var path = ManifestPath(evidence.Run.ClusterId, pointId);
        var commitResult = await CommitDestinationsAsync(evidence, written.CanonicalBytes, path, ct);
        if (!commitResult.RequiredDestinationsSatisfied)
            throw new InvalidOperationException("Required recovery-point manifest destination commit failed.");
        try
        {
            await VerifyRequiredReadbackAsync(evidence, commitResult, path, written, pointId, ct);
        }
        catch (OperationCanceledException)
        {
            await MarkRequiredReadbackFailedAsync(evidence.Run.Id, commitResult,
                "Required manifest readback was cancelled before validation.");
            throw;
        }
        catch
        {
            await MarkRequiredReadbackFailedAsync(evidence.Run.Id, commitResult,
                "Required manifest readback validation failed.");
            throw;
        }

        await PersistCommittedPointAsync(evidence, pointId, inputHash, path, written, commitResult, ct);
        return await MapAsync(evidence.Run.ClusterId, pointId, ct);
    }

    public async Task<PhysicalRecoveryPointListResponseV1> ListAsync(
        Guid clusterId, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (clusterId == Guid.Empty) throw new ArgumentException("Cluster ID is required.", nameof(clusterId));
        page = Math.Clamp(page, 1, 10_000); pageSize = Math.Clamp(pageSize, 1, 100);
        if (!await db.Clusters.AsNoTracking().AnyAsync(x => x.Id == clusterId, cancellationToken))
            throw new KeyNotFoundException("Cluster not found.");
        var query = db.ClusterRecoveryPoints.AsNoTracking().Where(x => x.ClusterId == clusterId &&
            (x.Restorability == BackupRestorability.RecoverySetValidated ||
             x.Restorability == BackupRestorability.RestoreDrillPassed ||
             x.Restorability == BackupRestorability.Invalid || x.Restorability == BackupRestorability.Expired));
        var total = await query.CountAsync(cancellationToken);
        var ids = await query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).Select(x => x.Id).ToArrayAsync(cancellationToken);
        var items = new List<PhysicalRecoveryPointResponseV1>(ids.Length);
        foreach (var id in ids) items.Add(await MapAsync(clusterId, id, cancellationToken));
        return new(clusterId, page, pageSize, total, page * pageSize < total, items);
    }

    private async Task<CommitEvidence> LoadEvidenceAsync(
        CommitPhysicalRecoveryPointRequestV1 request, CancellationToken ct)
    {
        var run = await db.BackupRuns.AsNoTracking().Include(x => x.Cluster).Include(x => x.Nodes)
            .Include(x => x.DestinationCopies).SingleOrDefaultAsync(x => x.Id == request.BackupRunId, ct)
            ?? throw new KeyNotFoundException("Physical backup run not found.");
        if (run.Engine != BackupEngine.PhysicalPitr || run.ClusterId == Guid.Empty || run.Cluster is null ||
            run.Status is not (BackupRunStatus.Succeeded or BackupRunStatus.PartialSucceeded) ||
            run.DestinationCopies.Count == 0 || run.Nodes.Count is < 1 or > MaximumGroups)
            throw new InvalidOperationException("Physical recovery-point run is not eligible for manifest commit.");
        var step = await db.BackupRunSteps.AsNoTracking().Where(x => x.BackupRunId == run.Id &&
                x.Name == RecoveryCoverageValidationService.StepName && x.Status == "EvidencePassed")
            .OrderByDescending(x => x.Sequence).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("A durable PASSED recovery coverage report is required.");
        var report = ParsePassedReport(step.DetailJson, request);
        if (!report.Passed || report.Issues.Count != 0 || report.ClusterId != run.ClusterId ||
            report.MandatoryGroupCount != run.MandatoryNodeGroupCount ||
            report.CoveredGroupCount != report.MandatoryGroupCount || report.Nodes.Count != report.MandatoryGroupCount ||
            report.CapturedPrimaryNodes is null || report.CapturedPrimaryNodes.Count != report.MandatoryGroupCount)
            throw new InvalidOperationException("Recovery coverage report is incomplete or has failed gates.");
        var operation = await db.Operations.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == request.RestorePointOperationId && x.ClusterId == run.ClusterId, ct)
            ?? throw new InvalidOperationException("Restore-point capture evidence is unavailable.");
        if (operation.Kind != OperationKind.CreateClusterRestorePoint || operation.Status != OperationStatus.Succeeded ||
            operation.CompletedAt is null)
            throw new InvalidOperationException("Restore-point capture operation is not durably successful.");
        var capture = RecoveryCoverageValidationService.ParseCapture(operation, operation.ResultJson);
        var captureName = ParseCaptureName(operation.ResultJson);
        if (capture.CoordinatorLsn != report.CoordinatorRestorePointLsn || capture.CapturedAt != report.RestorePointCreatedAt)
            throw new InvalidOperationException("Restore-point capture evidence drifted after coverage validation.");
        var plan = ParsePlan(run.EnginePlanJson, run.Id, run.ClusterId);
        if (plan.TopologyFingerprint != report.EligibilityTopologyFingerprint ||
            report.EligibilityTopologyFingerprint != report.CaptureTopologyFingerprint)
            throw new InvalidOperationException("Topology evidence does not match the passed report.");
        var setIds = report.Nodes.Select(x => x.NodeBackupSetId).Distinct().ToArray();
        var sets = await db.NodeBackupSets.AsNoTracking().Where(x => setIds.Contains(x.Id)).ToArrayAsync(ct);
        if (sets.Length != report.Nodes.Count) throw new InvalidOperationException("Exact base-backup sets are unavailable.");
        var jobs = await db.BackupAgentJobs.AsNoTracking().Where(x => report.Nodes.Select(n => n.WalProbeJobId).Contains(x.Id))
            .ToArrayAsync(ct);
        if (jobs.Length != report.Nodes.Count) throw new InvalidOperationException("Exact WAL probe jobs are unavailable.");
        var agentIds = run.Nodes.Where(x => x.AgentId.HasValue).Select(x => x.AgentId!.Value).Distinct().ToArray();
        var agents = await db.BackupAgentRegistrations.AsNoTracking().Where(x => agentIds.Contains(x.Id)).ToArrayAsync(ct);
        ValidateExactEvidence(run, report, sets, jobs, plan);
        var versions = await LoadStorageVersionsAsync(run.DestinationCopies, ct);
        return new(run, report, plan, sets.ToDictionary(x => x.Id), agents, versions, captureName);
    }

    internal static void ValidateExactEvidence(BackupRun run, RecoveryCoverageValidationReportV1 report,
        IReadOnlyList<NodeBackupSet> sets, IReadOnlyList<BackupAgentJob> jobs, PhysicalBackupExecutionPlanV1 plan)
    {
        foreach (var item in report.Nodes)
        {
            var node = run.Nodes.SingleOrDefault(x => x.Id == item.BackupRunNodeId && x.CitusGroupId == item.CitusGroupId)
                ?? throw new InvalidOperationException("Recovery report references a foreign run node.");
            var set = sets.Single(x => x.Id == item.NodeBackupSetId);
            var job = jobs.Single(x => x.Id == item.WalProbeJobId);
            var binding = plan.Bindings.SingleOrDefault(x => x.GroupId == item.CitusGroupId)
                ?? throw new InvalidOperationException("Recovery report group is absent from the frozen plan.");
            CaptureWalCoverageProbePayloadV1 payload;
            CaptureWalCoverageProbeResultV1 result;
            try
            {
                payload = JsonSerializer.Deserialize<CaptureWalCoverageProbePayloadV1>(job.PayloadJson, JsonOptions) ?? throw new JsonException();
                result = JsonSerializer.Deserialize<CaptureWalCoverageProbeResultV1>(job.ResultJson ?? string.Empty, JsonOptions) ?? throw new JsonException();
            }
            catch (JsonException) { throw new InvalidOperationException("Exact WAL probe payload/result evidence is invalid."); }
            if (set.ClusterId != run.ClusterId || set.CitusGroupId != item.CitusGroupId || set.Provider != "PgBackRest" ||
                set.ProviderRepositoryId != item.RepositoryId || set.ProviderStanza != item.Stanza ||
                set.ProviderBackupSetId != item.ProviderBackupSetId || set.SystemIdentifier != item.SystemIdentifier ||
                set.TimelineId != item.TimelineId || set.PostgresMajor != item.PostgresMajor ||
                set.BackupStopLsn != item.BackupStopLsn || set.CompletedAt != item.BackupCompletedAt ||
                !set.IsCurrentlyAvailable || set.Origin != NodeBackupSetOrigin.ManagerCreated ||
                job.Operation != BackupAgentOperation.CaptureWalCoverageProbe || job.Status != NodeOperationStatus.Succeeded ||
                job.AgentId != node.AgentId || job.AgentInstanceId != binding.AgentInstanceRowId ||
                node.WalCoverageProbeLsn != item.ProbeLsn || node.WalCoverageSegment != item.ProbeSegment ||
                payload.BackupRunNodeId != node.Id || result.BackupRunNodeId != node.Id ||
                payload.CoordinatorRestorePointLsn != report.CoordinatorRestorePointLsn ||
                result.CoordinatorRestorePointLsn != report.CoordinatorRestorePointLsn ||
                payload.RepositoryId != item.RepositoryId || result.RepositoryId != item.RepositoryId ||
                payload.Stanza != item.Stanza || result.Stanza != item.Stanza ||
                result.ProbeLsn != item.ProbeLsn || result.ProbeSegment != item.ProbeSegment ||
                result.SystemIdentifier != item.SystemIdentifier || result.TimelineId != item.TimelineId ||
                result.PostgresMajor != item.PostgresMajor || result.CoveredAt != item.CoveredAt)
                throw new InvalidOperationException("Recovery evidence changed after the PASSED validation report.");
        }
    }

    private ManifestV2 BuildManifest(Guid pointId, CommitEvidence evidence, string inputHash)
    {
        var report = evidence.Report;
        var majors = report.Nodes.Select(x => x.PostgresMajor).Distinct().ToArray();
        var citusVersion = evidence.Run.Cluster?.CitusVersion;
        if (majors.Length != 1 || string.IsNullOrWhiteSpace(citusVersion))
            throw new InvalidOperationException("Physical manifest requires one exact PostgreSQL major and Citus version.");
        var captureName = evidence.CaptureName;
        var nodes = report.Nodes.OrderBy(x => x.CitusGroupId).Select(item =>
        {
            var set = evidence.Sets[item.NodeBackupSetId];
            var runNode = evidence.Run.Nodes.Single(x => x.Id == item.BackupRunNodeId);
            var binding = evidence.Plan.Bindings.Single(x => x.GroupId == item.CitusGroupId);
            var metadataHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(set.ProviderMetadataJson ?? string.Empty)));
            return new ManifestNodeBackup
            {
                CitusGroupId = item.CitusGroupId,
                LogicalRole = item.CitusGroupId == 0 ? "coordinator" : "worker",
                SourceRole = binding.SourceRole,
                SourceNodeId = binding.NodeId,
                SystemIdentifier = item.SystemIdentifier, TimelineId = item.TimelineId, PostgresMajor = item.PostgresMajor,
                Provider = set.Provider, RepositoryId = item.RepositoryId, Stanza = item.Stanza,
                BackupSetId = item.ProviderBackupSetId, BackupType = set.Type.ToString(),
                BackupStartLsn = set.BackupStartLsn, BackupStopLsn = item.BackupStopLsn,
                WalCoverageProbeLsn = item.ProbeLsn, WalCoverageSegment = item.ProbeSegment,
                Tablespaces = [], ProviderMetadataSha256 = metadataHash,
                OptionalExtensions = Ext(new { walProbeJobId = item.WalProbeJobId, backupRunNodeId = runNode.Id,
                    walCoveredAt = item.CoveredAt })
            };
        }).ToArray();
        var topologyNodes = report.CapturedPrimaryNodes!.OrderBy(x => x.CitusGroupId).Select(x => JsonSerializer.SerializeToElement(new
        {
            x.CitusGroupId, x.CitusNodeId, sourceHost = x.Host, sourcePort = x.Port,
            sourceRole = x.Role, nodeCluster = x.Cluster,
            x.SystemIdentifier, x.TimelineId, x.PostgresMajor
        }, JsonOptions)).ToArray();
        var coordinator = topologyNodes.FirstOrDefault(x => x.GetProperty("citusGroupId").GetInt32() == 0);
        if (coordinator.ValueKind == JsonValueKind.Undefined) coordinator = topologyNodes[0];
        return new ManifestV2
        {
            Format = "citus-manager-backup", FormatVersion = 2, BackupId = pointId,
            OperationKind = "ClusterRecoveryPoint", Engine = "PhysicalPitr", ConsistencyClass = "ClusterRestorePoint",
            CreatedAt = report.RestorePointCreatedAt,
            Cluster = new ManifestCluster
            {
                ClusterId = evidence.Run.ClusterId, Name = evidence.Run.Cluster!.Name, PostgresMajor = majors[0],
                CitusVersion = citusVersion, DatabaseName = evidence.Run.Cluster.Database,
                TopologyFingerprint = report.CaptureTopologyFingerprint,
                TopologySnapshot = new ManifestTopologySnapshot
                {
                    Coordinator = coordinator, Nodes = topologyNodes, DistributedTables = [], ReferenceTables = [],
                    ColocationGroups = [], OptionalExtensions = Ext(new
                    {
                        eligibilityFingerprint = report.EligibilityTopologyFingerprint,
                        captureFingerprint = report.CaptureTopologyFingerprint
                    })
                }
            },
            RecoveryPoint = new ManifestRecoveryPoint
            {
                Name = captureName, CoordinatorLsn = report.CoordinatorRestorePointLsn,
                CreatedAt = report.RestorePointCreatedAt,
                OptionalExtensions = Ext(new { restorePointOperationId = report.RestorePointOperationId })
            },
            RecoverySet = new ManifestRecoverySet
            {
                MandatoryGroupCount = report.MandatoryGroupCount, CoveredGroupCount = report.CoveredGroupCount,
                Complete = true, Nodes = nodes, OptionalExtensions = Ext(new { coverageValidationInputSha256 = report.InputSha256 })
            },
            Artifacts = [],
            Validation = new ManifestValidation { PreflightPassed = true, WalCoveragePassed = true, ArtifactValidationPassed = true },
            Compatibility = new ManifestCompatibility
            {
                PhysicalRestoreRequiresSamePostgresMajor = true, RequiredPostgresMajor = majors[0],
                RequiredCitusVersion = citusVersion, RequiredAgentMinimumVersion = MinimumAgentVersion(evidence.Agents)
            },
            Security = new ManifestSecurity
            {
                ManifestKeyId = ConfiguredManifestKeyResolver.DefaultKeyId,
                ManifestKeyVersion = ConfiguredManifestKeyResolver.DefaultKeyVersion, ContainsSecrets = false
            },
            Signature = new ManifestSignature { Algorithm = "HMAC-SHA256", Value = string.Empty },
            OptionalExtensions = Ext(new { commitInputSha256 = inputHash, validationReportInputSha256 = report.InputSha256 })
        };
    }

    private async Task<ArtifactCommitResult> CommitDestinationsAsync(
        CommitEvidence evidence, byte[] bytes, string path, CancellationToken ct)
    {
        var ordered = evidence.Run.DestinationCopies.OrderBy(x => x.StorageProfileId).ToArray();
        await MarkRequiredAwaitingReadbackAsync(evidence.Run.Id, ordered[0].StorageProfileId, ct);
        var destinations = ordered.Select((copy, index) => new ArtifactCommitDestination(
            copy.StorageProfileId.ToString("N"), new ImmutableManifestStorage(
                storageFactory.Create(evidence.StorageVersions[copy.StorageProfileId]), path, bytes),
            index == 0 ? ArtifactDestinationRequirement.RequiredCandidate : ArtifactDestinationRequirement.Optional,
            copy.ProviderResumeStateJson)).ToArray();
        var producer = new SingleManifestProducer(path, bytes);
        var result = await committer.CommitAsync(new(producer, destinations,
            new ArtifactCommitOptions { MaxConcurrency = 4, MaxDestinations = 64, MaxArtifacts = 1,
                MinimumRequiredDestinationCopies = 1, MaxArtifactPlainBytes = 8 * 1024 * 1024,
                MaxArtifactStoredBytes = 8 * 1024 * 1024, MaxTotalPlainBytes = 8 * 1024 * 1024,
                MaxTotalStoredBytes = 8 * 1024 * 1024 }), ct);
        await PersistCopyResultsAsync(evidence.Run.Id, result, requiredReadbackVerified: false, ct);
        return result;
    }

    private async Task MarkRequiredAwaitingReadbackAsync(Guid runId, Guid storageProfileId, CancellationToken ct)
    {
        var copy = await db.BackupDestinationCopies.SingleAsync(x => x.BackupRunId == runId &&
            x.StorageProfileId == storageProfileId, ct);
        copy.ManifestCommitted = false; copy.Status = BackupCopyStatus.Uploading;
        copy.SafeError = null; copy.CompletedAt = null;
        await db.SaveChangesAsync(ct);
    }

    private async Task VerifyRequiredReadbackAsync(CommitEvidence evidence, ArtifactCommitResult result,
        string path, ManifestWriteResult written, Guid pointId, CancellationToken ct)
    {
        var required = result.Destinations.Single(x => x.Requirement == ArtifactDestinationRequirement.RequiredCandidate);
        if (!required.RequiredArtifactsCommitted) throw new InvalidOperationException("Required manifest is not committed.");
        var copyId = Guid.ParseExact(required.DestinationId, "N");
        var provider = storageFactory.Create(evidence.StorageVersions[copyId]);
        await using var stream = await provider.OpenReadAsync(path, ct);
        var read = await new ManifestV2Reader(keyResolver).ReadAsync(stream, ct);
        if (read.BackupId != pointId || read.Cluster.ClusterId != evidence.Run.ClusterId ||
            read.RecoverySet.CoveredGroupCount != evidence.Report.MandatoryGroupCount)
            throw new ManifestIntegrityException("Required manifest readback binding failed.");
        await using var hashStream = await provider.OpenReadAsync(path, ct);
        var hashed = await ArtifactHashing.HashStreamAsync(hashStream, written.CanonicalBytes.Length, ct);
        if ($"sha256:{hashed.Sha256}" != written.Sha256)
            throw new ManifestIntegrityException("Required manifest readback checksum failed.");
    }

    private async Task PersistCommittedPointAsync(CommitEvidence evidence, Guid pointId, string inputHash,
        string path, ManifestWriteResult written, ArtifactCommitResult commit, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var run = await db.BackupRuns.Include(x => x.Nodes).SingleAsync(x => x.Id == evidence.Run.Id, ct);
        var passed = await db.BackupRunSteps.AsNoTracking().AnyAsync(x => x.BackupRunId == run.Id &&
            x.Name == RecoveryCoverageValidationService.StepName && x.Status == "EvidencePassed", ct);
        if (!passed || run.RecoveryPointId.HasValue || run.RecoverySetComplete ||
            run.Restorability == BackupRestorability.RecoverySetValidated)
            throw new InvalidOperationException("Recovery-point state changed before durable commit.");
        var point = new ClusterRecoveryPoint
        {
            Id = pointId, ClusterId = run.ClusterId, BackupRunId = run.Id,
            Name = written.Manifest.RecoveryPoint!.Name, Engine = BackupEngine.PhysicalPitr,
            ConsistencyClass = BackupConsistencyClass.ClusterRestorePoint,
            Restorability = BackupRestorability.RecoverySetValidated,
            CoordinatorRestorePointLsn = evidence.Report.CoordinatorRestorePointLsn,
            TopologyFingerprint = evidence.Report.CaptureTopologyFingerprint,
            MandatoryGroupCount = evidence.Report.MandatoryGroupCount,
            CoveredGroupCount = evidence.Report.CoveredGroupCount,
            ManifestJson = Encoding.UTF8.GetString(written.CanonicalBytes),
            ManifestHmac = written.Manifest.Signature.Value,
            CreatedAt = evidence.Report.RestorePointCreatedAt, ValidatedAt = now,
            Nodes = evidence.Report.Nodes.OrderBy(x => x.CitusGroupId).Select(x => new ClusterRecoveryPointNode
            {
                CitusGroupId = x.CitusGroupId, NodeBackupSetId = x.NodeBackupSetId,
                SystemIdentifier = x.SystemIdentifier, TimelineId = x.TimelineId,
                WalCoverageProbeLsn = x.ProbeLsn, WalCoverageSegment = x.ProbeSegment
            }).ToList()
        };
        db.ClusterRecoveryPoints.Add(point);
        run.RecoveryPointId = point.Id; run.OperationKind = BackupOperationKind.ClusterRecoveryPoint;
        run.ConsistencyClass = BackupConsistencyClass.ClusterRestorePoint;
        run.Restorability = BackupRestorability.RecoverySetValidated; run.RecoverySetComplete = true;
        run.CompletedMandatoryNodeGroupCount = evidence.Report.CoveredGroupCount;
        run.ManifestJson = point.ManifestJson; run.ManifestHmac = point.ManifestHmac;
        run.CurrentPhase = "RecoverySetValidated"; run.Version++;
        var requiredDestinationId = Guid.ParseExact(commit.Destinations.Single(x =>
            x.Requirement == ArtifactDestinationRequirement.RequiredCandidate).DestinationId, "N");
        var requiredCopy = await db.BackupDestinationCopies.SingleAsync(x => x.BackupRunId == run.Id &&
            x.StorageProfileId == requiredDestinationId, ct);
        requiredCopy.ManifestCommitted = true; requiredCopy.Status = BackupCopyStatus.Succeeded;
        requiredCopy.SafeError = null; requiredCopy.CompletedAt = now;
        var sequence = await db.BackupRunSteps.Where(x => x.BackupRunId == run.Id).MaxAsync(x => (int?)x.Sequence, ct) ?? 0;
        db.BackupRunSteps.Add(new BackupRunStep
        {
            BackupRunId = run.Id, Sequence = sequence + 1, Name = CommitStepName, Status = "Committed",
            StartedAt = now, CompletedAt = now,
            DetailJson = JsonSerializer.Serialize(new { kind = "PhysicalManifestCommitV2", inputHash,
                manifestSha256 = written.Sha256, path, requiredCopies = commit.RequiredCopiesCommitted,
                secondaryCopiesHealthy = commit.OptionalCopyHealthHealthy }, JsonOptions)
        });
        if (!await db.BackupArtifacts.AnyAsync(x => x.BackupRunId == run.Id && x.Kind == BackupArtifactKind.ClusterManifest, ct))
            db.BackupArtifacts.Add(new BackupArtifact { BackupRunId = run.Id, Kind = BackupArtifactKind.ClusterManifest,
                RelativePath = path, PlainLength = written.CanonicalBytes.Length, StoredLength = written.CanonicalBytes.Length,
                Sha256 = written.Sha256[7..], ContentType = "application/json", RequiredForRestore = true });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task RetrySecondaryCopiesAsync(CommitEvidence evidence, string manifestJson,
        string inputHash, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(manifestJson);
        var ext = doc.RootElement.GetProperty("x-commitInputSha256").GetString();
        if (ext != inputHash) throw new InvalidOperationException("A different evidence set cannot overwrite this immutable recovery point.");
        var bytes = Encoding.UTF8.GetBytes(manifestJson);
        _ = new ManifestV2Reader(keyResolver).Read(bytes);
        var path = ManifestPath(evidence.Run.ClusterId, DeterministicGuid(inputHash));
        var secondary = evidence.Run.DestinationCopies.OrderBy(x => x.StorageProfileId).Skip(1)
            .Where(x => !x.ManifestCommitted).ToArray();
        if (secondary.Length == 0) return;
        var destinations = secondary.Select(copy => new ArtifactCommitDestination(
            copy.StorageProfileId.ToString("N"), new ImmutableManifestStorage(
                storageFactory.Create(evidence.StorageVersions[copy.StorageProfileId]), path, bytes),
            ArtifactDestinationRequirement.Optional, copy.ProviderResumeStateJson)).ToArray();
        var result = await committer.CommitAsync(new(new SingleManifestProducer(path, bytes), destinations,
            new ArtifactCommitOptions { MaxConcurrency = 4, MaxDestinations = 64, MaxArtifacts = 1,
                MinimumRequiredDestinationCopies = 0, MaxArtifactPlainBytes = 8 * 1024 * 1024,
                MaxArtifactStoredBytes = 8 * 1024 * 1024, MaxTotalPlainBytes = 8 * 1024 * 1024,
                MaxTotalStoredBytes = 8 * 1024 * 1024 }), ct);
        await PersistCopyResultsAsync(evidence.Run.Id, result, requiredReadbackVerified: true, ct);
    }

    private async Task PersistCopyResultsAsync(Guid runId, ArtifactCommitResult result,
        bool requiredReadbackVerified, CancellationToken ct)
    {
        var copies = await db.BackupDestinationCopies.Where(x => x.BackupRunId == runId).ToArrayAsync(ct);
        foreach (var destination in result.Destinations)
        {
            var id = Guid.ParseExact(destination.DestinationId, "N");
            var copy = copies.Single(x => x.StorageProfileId == id);
            copy.ProviderResumeStateJson = destination.ResumeStateJson; copy.AttemptCount++;
            copy.UploadedBytes += destination.UploadedBytes; copy.UploadedObjects += destination.UploadedArtifacts;
            var requiredAwaitingReadback = destination.Requirement == ArtifactDestinationRequirement.RequiredCandidate &&
                destination.RequiredArtifactsCommitted && !requiredReadbackVerified;
            copy.ManifestCommitted = destination.RequiredArtifactsCommitted && !requiredAwaitingReadback;
            copy.Status = requiredAwaitingReadback ? BackupCopyStatus.Uploading :
                destination.RequiredArtifactsCommitted ? BackupCopyStatus.Succeeded : BackupCopyStatus.Failed;
            copy.SafeError = requiredAwaitingReadback ? null : destination.SafeError;
            copy.CompletedAt = requiredAwaitingReadback ? null : timeProvider.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkRequiredReadbackFailedAsync(Guid runId, ArtifactCommitResult result, string safeError)
    {
        var required = result.Destinations.Single(x => x.Requirement == ArtifactDestinationRequirement.RequiredCandidate);
        var destinationId = Guid.ParseExact(required.DestinationId, "N");
        try
        {
            db.ChangeTracker.Clear();
            var copy = await db.BackupDestinationCopies.SingleAsync(x => x.BackupRunId == runId &&
                x.StorageProfileId == destinationId, CancellationToken.None);
            copy.ManifestCommitted = false; copy.Status = BackupCopyStatus.Failed;
            copy.SafeError = safeError; copy.CompletedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // Best-effort compensation only. The provisional write already persisted a non-success state.
            db.ChangeTracker.Clear();
        }
    }

    private async Task<Dictionary<Guid, StorageProfileVersion>> LoadStorageVersionsAsync(
        IReadOnlyList<BackupDestinationCopy> copies, CancellationToken ct)
    {
        var result = new Dictionary<Guid, StorageProfileVersion>();
        foreach (var copy in copies)
        {
            var snapshot = JsonSerializer.Deserialize<StorageProfileVersion>(secrets.Unprotect(copy.ProtectedStorageSnapshot), JsonOptions)
                ?? throw new InvalidOperationException("Storage snapshot is invalid.");
            if (snapshot.StorageProfileId != copy.StorageProfileId || snapshot.Version != copy.StorageProfileVersion)
                throw new InvalidOperationException("Storage snapshot binding is invalid.");
            result.Add(copy.StorageProfileId, snapshot);
        }
        return result;
    }

    private async Task<PhysicalRecoveryPointResponseV1> MapAsync(Guid clusterId, Guid pointId, CancellationToken ct)
    {
        var point = await db.ClusterRecoveryPoints.AsNoTracking().Include(x => x.Nodes).ThenInclude(x => x.NodeBackupSet)
            .Include(x => x.BackupRun!).ThenInclude(x => x!.DestinationCopies)
            .SingleOrDefaultAsync(x => x.Id == pointId && x.ClusterId == clusterId, ct)
            ?? throw new KeyNotFoundException("Recovery point not found for this cluster.");
        var now = timeProvider.GetUtcNow(); var validatedAt = point.ValidatedAt ?? point.CreatedAt;
        var nodes = point.Nodes.OrderBy(x => x.CitusGroupId).Select(x =>
        {
            var set = x.NodeBackupSet ?? throw new InvalidOperationException("Recovery point base-backup mapping is unavailable.");
            var reportNode = ParseManifestNode(point.ManifestJson, x.CitusGroupId);
            return new PhysicalRecoveryPointNodeResponseV1(x.CitusGroupId, set.Id, set.Provider,
                set.ProviderRepositoryId, set.ProviderStanza, set.ProviderBackupSetId, x.SystemIdentifier,
                x.TimelineId, set.PostgresMajor, set.BackupStopLsn, x.WalCoverageProbeLsn ?? string.Empty,
                x.WalCoverageSegment ?? string.Empty, set.CompletedAt, reportNode,
                Math.Max(0, (long)(point.CreatedAt - set.CompletedAt).TotalSeconds));
        }).ToArray();
        var copies = point.BackupRun?.DestinationCopies.OrderBy(x => x.StorageProfileId).ToArray() ?? [];
        return new(point.Id, point.ClusterId, point.BackupRunId, point.Name, point.Restorability.ToString(),
            point.CoordinatorRestorePointLsn, point.TopologyFingerprint, point.MandatoryGroupCount,
            point.CoveredGroupCount, point.MandatoryGroupCount == 0 ? 0 : point.CoveredGroupCount * 100d / point.MandatoryGroupCount,
            point.CreatedAt, validatedAt, Math.Max(0, (long)(now - point.CreatedAt).TotalSeconds),
            Math.Max(0, (long)(now - point.CreatedAt).TotalSeconds),
            copies.FirstOrDefault()?.ManifestCommitted == true,
            copies.Skip(1).All(x => x.ManifestCommitted), point.ReconciliationDegraded,
            point.ReconciliationReason, point.LastReconciledAt, point.NextReconcileAt, nodes);
    }

    private static DateTimeOffset ParseManifestNode(string json, int groupId)
    {
        using var doc = JsonDocument.Parse(json);
        var node = doc.RootElement.GetProperty("recoverySet").GetProperty("nodes").EnumerateArray()
            .Single(x => x.GetProperty("citusGroupId").GetInt32() == groupId);
        return node.GetProperty("x-walCoveredAt").GetDateTimeOffset();
    }

    internal static RecoveryCoverageValidationReportV1 ParsePassedReport(string? detailJson,
        CommitPhysicalRecoveryPointRequestV1 request)
    {
        try
        {
            using var doc = JsonDocument.Parse(detailJson ?? string.Empty);
            if (doc.RootElement.GetProperty("kind").GetString() != "RecoveryCoverageValidationReportV1") throw new JsonException();
            var report = doc.RootElement.GetProperty("report").Deserialize<RecoveryCoverageValidationReportV1>(JsonOptions)
                ?? throw new JsonException();
            if (report.SchemaVersion != 1 || report.BackupRunId != request.BackupRunId ||
                report.RestorePointOperationId != request.RestorePointOperationId ||
                doc.RootElement.GetProperty("inputHash").GetString() != report.InputSha256)
                throw new JsonException();
            return report;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { throw new InvalidOperationException("Durable recovery coverage report is invalid."); }
    }

    private static PhysicalBackupExecutionPlanV1 ParsePlan(string? json, Guid runId, Guid clusterId)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<PhysicalBackupExecutionPlanV1>(json ?? string.Empty, JsonOptions) ?? throw new JsonException();
            if (plan.SchemaVersion != 1 || plan.RunId != runId || plan.ClusterId != clusterId ||
                plan.Bindings.Count is < 1 or > MaximumGroups || plan.Bindings.Select(x => x.GroupId).Distinct().Count() != plan.Bindings.Count)
                throw new JsonException();
            return plan;
        }
        catch (JsonException) { throw new InvalidOperationException("Frozen physical plan is invalid."); }
    }

    internal static string ParseCaptureName(string? resultJson)
    {
        using var doc = JsonDocument.Parse(resultJson ?? string.Empty);
        var name = doc.RootElement.GetProperty("name").GetString() ?? string.Empty;
        if (!RecoveryNameRegex().IsMatch(name)) throw new InvalidOperationException("Restore-point capture name is invalid.");
        return name;
    }

    internal static void EnsureExistingMatches(ClusterRecoveryPoint existing, Guid expectedId, string inputHash)
    {
        if (existing.Id != expectedId || existing.Restorability is not (BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed))
            throw new InvalidOperationException("A different immutable recovery point already exists for this run.");
        using var doc = JsonDocument.Parse(existing.ManifestJson);
        if (doc.RootElement.GetProperty("x-commitInputSha256").GetString() != inputHash)
            throw new InvalidOperationException("A different evidence set cannot overwrite this immutable recovery point.");
    }

    internal static string CommitInputHash(CommitPhysicalRecoveryPointRequestV1 request, RecoveryCoverageValidationReportV1 report)
    {
        var canonical = JsonSerializer.Serialize(new { request.SchemaVersion, request.BackupRunId,
            request.RestorePointOperationId, request.IdempotencyKey, report.InputSha256 }, JsonOptions);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static Guid DeterministicGuid(string hash)
    {
        var bytes = Convert.FromHexString(hash)[..16]; bytes[6] = (byte)((bytes[6] & 0x0f) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80); return new Guid(bytes);
    }

    internal static string ManifestPath(Guid clusterId, Guid pointId) =>
        ArtifactRelativePath.Validate($"clusters/{clusterId:N}/recovery-points/{pointId:N}/{ManifestPathName}");

    private static IDictionary<string, JsonElement> Ext(object value)
    {
        var element = JsonSerializer.SerializeToElement(value, JsonOptions);
        return element.EnumerateObject().ToDictionary(x => "x-" + char.ToLowerInvariant(x.Name[0]) + x.Name[1..], x => x.Value.Clone(), StringComparer.Ordinal);
    }

    private static string MinimumAgentVersion(IReadOnlyList<BackupAgentRegistration> agents) =>
        agents.Select(x => x.AgentVersion).Where(x => !string.IsNullOrWhiteSpace(x)).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault() ?? "0.0.0";

    internal static void ValidateRequest(CommitPhysicalRecoveryPointRequestV1 request)
    {
        if (request.SchemaVersion != 1 || request.BackupRunId == Guid.Empty || request.RestorePointOperationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 128 ||
            request.IdempotencyKey.Any(char.IsControl))
            throw new ArgumentException("Recovery-point manifest commit request is invalid.", nameof(request));
    }

    private sealed record CommitEvidence(BackupRun Run, RecoveryCoverageValidationReportV1 Report,
        PhysicalBackupExecutionPlanV1 Plan, IReadOnlyDictionary<Guid, NodeBackupSet> Sets,
        IReadOnlyList<BackupAgentRegistration> Agents, IReadOnlyDictionary<Guid, StorageProfileVersion> StorageVersions,
        string CaptureName);

    private sealed class SingleManifestProducer(string path, byte[] bytes) : IBackupArtifactProducer
    {
        public async IAsyncEnumerable<ProducedArtifact> ProduceAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            yield return new(BackupArtifactKind.ClusterManifest, path, bytes.Length, bytes.Length, hash, hash,
                "application/json", true, null, _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)), CommitLast: true);
            await Task.CompletedTask;
        }
    }

    internal sealed class ImmutableManifestStorage(IBackupStorageProvider inner, string exactPath, byte[] expected)
        : IBackupStorageProvider
    {
        public string ProviderType => inner.ProviderType;
        public async Task WriteAsync(string key, Stream content, long contentLength, string contentType, CancellationToken ct)
        {
            if (key != exactPath) throw new InvalidOperationException("Immutable manifest storage accepts only the exact manifest path.");
            if (await inner.ExistsAsync(key, ct))
            {
                await using var existing = await inner.OpenReadAsync(key, ct);
                var hash = await ArtifactHashing.HashStreamAsync(existing, expected.Length, ct);
                if (hash.Length != expected.Length || hash.Sha256 != Convert.ToHexStringLower(SHA256.HashData(expected)))
                    throw new ManifestIntegrityException("Immutable recovery-point manifest path already contains different bytes.");
                return;
            }
            await inner.WriteAsync(key, content, contentLength, contentType, ct);
        }
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => inner.OpenReadAsync(key, ct);
        public Task<bool> ExistsAsync(string key, CancellationToken ct) => inner.ExistsAsync(key, ct);
        public Task DeleteAsync(string key, CancellationToken ct) => throw new NotSupportedException("Committed recovery manifests are immutable.");
        public Task TestConnectionAsync(CancellationToken ct) => inner.TestConnectionAsync(ct);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex RecoveryNameRegex();
}
