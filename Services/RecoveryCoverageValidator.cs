using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public sealed record RecoveryCoverageTopologyGroupV1(
    int CitusGroupId, string SystemIdentifier, int TimelineId, int PostgresMajor);

public sealed record RecoveryCoverageValidationRequestV1(
    int SchemaVersion, Guid BackupRunId, Guid RestorePointOperationId,
    CitusPhysicalTopologySnapshot EligibilityTopology,
    CitusPhysicalTopologySnapshot CaptureTopology);

public sealed record RecoveryCoverageNodeEvidenceV1(
    int CitusGroupId, long BackupRunNodeId, Guid NodeBackupSetId, Guid WalProbeJobId,
    string RepositoryId, string Stanza, string ProviderBackupSetId,
    string SystemIdentifier, int TimelineId, int PostgresMajor,
    DateTimeOffset BackupCompletedAt, string BackupStopLsn,
    string ProbeLsn, string ProbeSegment, DateTimeOffset CoveredAt);

public sealed record RecoveryCoverageValidationIssueV1(string Code, int? CitusGroupId = null);

public sealed record RecoveryCoveragePrimaryNodeV1(int CitusGroupId, int CitusNodeId, string Host, int Port,
    string Role, string Cluster, string SystemIdentifier, int TimelineId, int PostgresMajor);

public sealed record RecoveryCoverageValidationReportV1(
    int SchemaVersion, Guid BackupRunId, Guid RestorePointOperationId, Guid ClusterId,
    string EligibilityTopologyFingerprint, string CaptureTopologyFingerprint,
    string CoordinatorRestorePointLsn, DateTimeOffset RestorePointCreatedAt,
    int MandatoryGroupCount, int CoveredGroupCount, bool Passed,
    string InputSha256, IReadOnlyList<RecoveryCoverageNodeEvidenceV1> Nodes,
    IReadOnlyList<RecoveryCoverageValidationIssueV1> Issues,
    IReadOnlyList<RecoveryCoveragePrimaryNodeV1>? CapturedPrimaryNodes = null);

internal sealed record RecoveryCoverageValidationInput(
    RecoveryCoverageValidationRequestV1 Request, Guid ClusterId,
    string PlanTopologyFingerprint, string CoordinatorRestorePointLsn,
    DateTimeOffset RestorePointCreatedAt, int MandatoryGroupCount,
    IReadOnlyList<RecoveryCoverageTopologyGroupV1> PlanGroups,
    IReadOnlyList<RecoveryCoverageCandidate> Candidates, string InputSha256);

internal sealed record RecoveryCoverageCandidate(
    BackupRunNode Node, NodeBackupSet? Set,
    NodeBackupSetReconciliationObservation? LatestObservation,
    Guid? WalProbeJobId, CaptureWalCoverageProbePayloadV1? ProbePayload,
    CaptureWalCoverageProbeResultV1? ProbeResult, string RepositoryId, string Stanza,
    long ExpectedAgentInstanceId, Guid? JobAgentId, long? JobAgentInstanceId,
    int WalProbeEvidenceCount);

public interface IRecoveryCoverageValidationService
{
    Task<RecoveryCoverageValidationReportV1> ValidateAsync(
        RecoveryCoverageValidationRequestV1 request, CancellationToken cancellationToken);
}

public sealed class RecoveryCoverageValidationService(ControlDbContext db, TimeProvider timeProvider)
    : IRecoveryCoverageValidationService
{
    internal const int MaximumGroups = RecoveryScaleGuards.MaximumMandatoryGroups;
    internal const string StepName = "ValidateRecoveryCoverage";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RecoveryCoverageValidationReportV1> ValidateAsync(
        RecoveryCoverageValidationRequestV1 request, CancellationToken cancellationToken)
    {
        ValidateRequestShape(request);
        var run = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.BackupRunId,
            cancellationToken) ?? throw new KeyNotFoundException("Physical backup run not found.");
        var operation = await db.Operations.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == request.RestorePointOperationId, cancellationToken)
            ?? throw new KeyNotFoundException("Restore-point capture operation not found.");
        if (run.ClusterId != operation.ClusterId || run.Engine != Domain.BackupEngine.PhysicalPitr ||
            operation.Kind != OperationKind.CreateClusterRestorePoint || operation.Status != OperationStatus.Succeeded ||
            operation.CompletedAt is null)
            throw new InvalidOperationException("Recovery coverage evidence binding is invalid.");

        var plan = ParsePlan(run.EnginePlanJson, run.Id, run.ClusterId);
        var capture = ParseCapture(operation, operation.ResultJson);
        var nodes = await db.BackupRunNodes.AsNoTracking().Where(x => x.BackupRunId == run.Id)
            .OrderBy(x => x.CitusGroupId).Take(MaximumGroups + 1).ToArrayAsync(cancellationToken);
        if (nodes.Length > MaximumGroups)
            throw new InvalidOperationException("Recovery coverage exceeds the configured group safety bound.");

        var setIds = new List<Guid>();
        var nodeSetKeys = nodes.Where(x => x.ProviderBackupSetId != null && x.ProviderStanza != null)
            .Select(x => (x.CitusGroupId, x.ProviderBackupSetId!, x.ProviderStanza!)).ToArray();
        var repositoryIds = plan.Bindings.Select(x => x.RepositoryId).Distinct(StringComparer.Ordinal).ToArray();
        var stanzas = nodeSetKeys.Select(x => x.Item3).Distinct(StringComparer.Ordinal).ToArray();
        var labels = nodeSetKeys.Select(x => x.Item2).Distinct(StringComparer.Ordinal).ToArray();
        var sets = await db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == run.ClusterId &&
                repositoryIds.Contains(x.ProviderRepositoryId) && stanzas.Contains(x.ProviderStanza) &&
                labels.Contains(x.ProviderBackupSetId))
            .Take(MaximumGroups + 1).ToArrayAsync(cancellationToken);
        if (sets.Length > MaximumGroups)
            throw new InvalidOperationException("Recovery coverage contains ambiguous provider backup evidence.");
        setIds.AddRange(sets.Select(x => x.Id));
        var observations = setIds.Count == 0 ? [] : await db.NodeBackupSetReconciliationObservations.AsNoTracking()
            .Where(x => setIds.Contains(x.NodeBackupSetId))
            .GroupBy(x => x.NodeBackupSetId)
            .Select(g => g.OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.Id).First())
            .ToArrayAsync(cancellationToken);
        var latest = observations.ToDictionary(x => x.NodeBackupSetId);

        var parsedDiagnostics = nodes.ToDictionary(x => x.Id, ParseDiagnostic);
        var jobIds = parsedDiagnostics.Values.Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var exactJobs = jobIds.Length == 0 ? [] : await db.BackupAgentJobs.AsNoTracking()
            .Where(x => jobIds.Contains(x.Id) && x.Operation == BackupAgentOperation.CaptureWalCoverageProbe)
            .OrderBy(x => x.Id).Take(MaximumGroups + 1).ToArrayAsync(cancellationToken);
        if (exactJobs.Length > MaximumGroups)
            throw new InvalidOperationException("WAL probe evidence exceeds the configured group safety bound.");
        var agentIds = exactJobs.Select(x => x.AgentId).Distinct().ToArray();
        var (probeWindowStart, probeWindowEnd) = ProbeWindow(exactJobs, capture.CapturedAt);
        var jobs = exactJobs.Length == 0 ? [] : await db.BackupAgentJobs.AsNoTracking().Where(x =>
                x.Operation == BackupAgentOperation.CaptureWalCoverageProbe && agentIds.Contains(x.AgentId) &&
                x.IssuedAt >= probeWindowStart && x.IssuedAt <= probeWindowEnd)
            .OrderBy(x => x.IssuedAt).ThenBy(x => x.Id).Take((MaximumGroups * 2) + 1)
            .ToArrayAsync(cancellationToken);
        if (jobs.Length > MaximumGroups * 2)
            throw new InvalidOperationException("WAL probe evidence exceeds the bounded ambiguity limit.");
        var jobsById = jobs.ToDictionary(x => x.Id);
        var parsedJobPayloads = jobs.ToDictionary(x => x.Id, ParsePayload);
        var candidates = new List<RecoveryCoverageCandidate>(nodes.Length);
        foreach (var node in nodes)
        {
            var binding = plan.Bindings.SingleOrDefault(x => x.GroupId == node.CitusGroupId);
            var repositoryId = binding?.RepositoryId ?? string.Empty;
            var matchingSets = sets.Where(x => x.CitusGroupId == node.CitusGroupId &&
                x.ProviderRepositoryId == repositoryId && x.ProviderStanza == node.ProviderStanza &&
                x.ProviderBackupSetId == node.ProviderBackupSetId).ToArray();
            var set = matchingSets.Length == 1 ? matchingSets[0] : null;
            var diagnostic = parsedDiagnostics[node.Id];
            BackupAgentJob? job = null;
            if (diagnostic.HasValue) jobsById.TryGetValue(diagnostic.Value, out job);
            candidates.Add(new(node, set,
                set is not null && latest.TryGetValue(set.Id, out var observation) ? observation : null,
                job?.Id, ParsePayload(job), ParseResult(job), repositoryId, node.ProviderStanza ?? string.Empty,
                binding?.AgentInstanceRowId ?? 0, job?.AgentId, job?.AgentInstanceId,
                parsedJobPayloads.Values.Count(x => x?.BackupRunNodeId == node.Id &&
                    x.CoordinatorRestorePointLsn == capture.CoordinatorLsn)));
        }

        var canonicalEvidence = JsonSerializer.Serialize(new
        {
            request, run.ClusterId, plan.TopologyFingerprint, capture,
            restorePointCreatedAt = capture.CapturedAt, run.MandatoryNodeGroupCount,
            planGroups = plan.Bindings.Select(x => new { x.GroupId, x.SystemIdentifier, x.TimelineId,
                x.PostgresMajor, x.RepositoryId, x.Stanza, x.AgentInstanceRowId }),
            candidates = candidates.Select(x => new
            {
                node = new { x.Node.Id, x.Node.BackupRunId, x.Node.CitusGroupId, x.Node.AgentId,
                    x.Node.InstanceId, x.Node.SystemIdentifier, x.Node.TimelineId, x.Node.PostgresMajor,
                    x.Node.Status, x.Node.ProviderBackupSetId, x.Node.ProviderStanza,
                    x.Node.WalCoverageProbeLsn, x.Node.WalCoverageSegment },
                set = x.Set is null ? null : new { x.Set.Id, x.Set.ClusterId, x.Set.CitusGroupId,
                    x.Set.Provider, x.Set.ProviderRepositoryId, x.Set.ProviderStanza,
                    x.Set.ProviderBackupSetId, x.Set.SystemIdentifier, x.Set.TimelineId,
                    x.Set.PostgresMajor, x.Set.Origin, x.Set.IsCurrentlyAvailable, x.Set.CompletedAt,
                    x.Set.BackupStopLsn },
                observation = x.LatestObservation is null ? null : new { x.LatestObservation.Id,
                    x.LatestObservation.NodeBackupSetId, x.LatestObservation.ExistsAtProvider,
                    x.LatestObservation.SystemIdentifierDrifted, x.LatestObservation.TimelineDrifted,
                    x.LatestObservation.PostgresMajorDrifted, x.LatestObservation.WalGapDetected,
                    x.LatestObservation.ObservedAt },
                x.WalProbeJobId, x.ProbePayload, x.ProbeResult, x.RepositoryId, x.Stanza,
                x.ExpectedAgentInstanceId, x.JobAgentId, x.JobAgentInstanceId, x.WalProbeEvidenceCount
            })
        }, JsonOptions);
        var inputHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalEvidence))).ToLowerInvariant();

        var input = new RecoveryCoverageValidationInput(request, run.ClusterId, plan.TopologyFingerprint,
            capture.CoordinatorLsn, capture.CapturedAt, run.MandatoryNodeGroupCount,
            plan.Bindings.Select(x => new RecoveryCoverageTopologyGroupV1(x.GroupId, x.SystemIdentifier,
                x.TimelineId, x.PostgresMajor)).ToArray(), candidates, inputHash);
        var report = RecoveryCoverageValidator.Validate(input);
        await PersistReportAsync(run.Id, report, inputHash, cancellationToken);
        return report;
    }

    private async Task PersistReportAsync(Guid runId, RecoveryCoverageValidationReportV1 report,
        string inputHash, CancellationToken ct)
    {
        var detail = JsonSerializer.Serialize(new { kind = "RecoveryCoverageValidationReportV1", inputHash, report }, JsonOptions);
        var existing = await db.BackupRunSteps.Where(x => x.BackupRunId == runId && x.Name == StepName)
            .OrderByDescending(x => x.Sequence).FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            using var prior = JsonDocument.Parse(existing.DetailJson ?? "{}");
            if (prior.RootElement.TryGetProperty("inputHash", out var value) && value.GetString() == inputHash)
                return;
            if (existing.Status == "EvidencePassed")
                throw new InvalidOperationException("A different immutable successful recovery coverage validation already exists.");
        }
        var maximumSequence = await db.BackupRunSteps.Where(x => x.BackupRunId == runId)
            .Select(x => (int?)x.Sequence).MaxAsync(ct) ?? 0;
        db.BackupRunSteps.Add(new BackupRunStep
        {
            BackupRunId = runId, Sequence = maximumSequence + 1, Name = StepName,
            Status = report.Passed ? "EvidencePassed" : "EvidenceRejected", DetailJson = detail,
            StartedAt = timeProvider.GetUtcNow(), CompletedAt = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    private static PhysicalBackupExecutionPlanV1 ParsePlan(string? json, Guid runId, Guid clusterId)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<PhysicalBackupExecutionPlanV1>(json ?? string.Empty, JsonOptions)
                ?? throw new JsonException();
            if (plan.SchemaVersion != 1 || plan.RunId != runId || plan.ClusterId != clusterId ||
                plan.Bindings.Count is < 1 or > MaximumGroups || plan.Bindings.Select(x => x.GroupId).Distinct().Count() != plan.Bindings.Count)
                throw new JsonException();
            return plan;
        }
        catch (JsonException) { throw new InvalidOperationException("Frozen physical topology plan is invalid."); }
    }

    internal static (string CoordinatorLsn, DateTimeOffset CapturedAt) ParseCapture(
        ClusterOperation operation, string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? string.Empty);
            var root = doc.RootElement;
            if (root.GetProperty("classification").GetString() != "CaptureEvidenceOnly" ||
                root.GetProperty("recoverySetValidated").GetBoolean() ||
                !CitusRecoveryPointService.IsValidLsn(root.GetProperty("coordinatorLsn").GetString()) ||
                !root.GetProperty("capturedAt").TryGetDateTimeOffset(out var capturedAt) ||
                operation.StartedAt is null || operation.CompletedAt is null ||
                capturedAt < operation.StartedAt.Value || capturedAt > operation.CompletedAt.Value)
                throw new JsonException();
            return (root.GetProperty("coordinatorLsn").GetString()!.ToUpperInvariant(), capturedAt);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { throw new InvalidOperationException("Restore-point capture evidence is invalid."); }
    }

    internal static (DateTimeOffset Start, DateTimeOffset End) ProbeWindow(
        IReadOnlyList<BackupAgentJob> exactJobs, DateTimeOffset capturedAt) => exactJobs.Count == 0
        ? (capturedAt, capturedAt)
        : (exactJobs.Min(x => x.IssuedAt).AddMinutes(-5),
            exactJobs.Max(x => x.IssuedAt).AddMinutes(5));

    private static Guid? ParseDiagnostic(BackupRunNode node)
    {
        try
        {
            using var doc = JsonDocument.Parse(node.DiagnosticJson ?? string.Empty);
            var root = doc.RootElement;
            if (root.GetProperty("kind").GetString() != "WalCoverageProbeEvidenceV1") return null;
            return root.GetProperty("jobId").GetGuid();
        }
        catch { return null; }
    }

    private static CaptureWalCoverageProbePayloadV1? ParsePayload(BackupAgentJob? job)
    {
        if (job is null || job.Operation != BackupAgentOperation.CaptureWalCoverageProbe ||
            job.Status != NodeOperationStatus.Succeeded) return null;
        try { return JsonSerializer.Deserialize<CaptureWalCoverageProbePayloadV1>(job.PayloadJson, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static CaptureWalCoverageProbeResultV1? ParseResult(BackupAgentJob? job)
    {
        if (job?.ResultJson is null) return null;
        try { return JsonSerializer.Deserialize<CaptureWalCoverageProbeResultV1>(job.ResultJson, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static void ValidateRequestShape(RecoveryCoverageValidationRequestV1 request)
    {
        if (request.SchemaVersion != 1 || request.BackupRunId == Guid.Empty ||
            request.RestorePointOperationId == Guid.Empty || request.EligibilityTopology is null ||
            request.CaptureTopology is null || request.EligibilityTopology.Groups is null ||
            request.CaptureTopology.Groups is null || request.EligibilityTopology.Groups.Count is < 1 or > MaximumGroups ||
            request.CaptureTopology.Groups.Count is < 1 or > MaximumGroups)
            throw new ArgumentException("Recovery coverage validation request is invalid.", nameof(request));
    }
}

internal static partial class RecoveryCoverageValidator
{
    internal static RecoveryCoverageValidationReportV1 Validate(RecoveryCoverageValidationInput input)
    {
        var issues = new List<RecoveryCoverageValidationIssueV1>();
        var evidence = new List<RecoveryCoverageNodeEvidenceV1>();
        var eligibility = ValidateTopology(input.Request.EligibilityTopology, "Eligibility", issues);
        var capture = ValidateTopology(input.Request.CaptureTopology, "Capture", issues);
        var plan = UniqueGroups(input.PlanGroups, "FrozenPlanAmbiguous", issues);
        if (!Fixed(input.PlanTopologyFingerprint, input.Request.EligibilityTopology.Fingerprint))
            Add(issues, "EligibilityFingerprintMismatch");
        if (!Fixed(input.Request.EligibilityTopology.Fingerprint, input.Request.CaptureTopology.Fingerprint) ||
            !SameTopology(eligibility, capture))
            Add(issues, "TopologyChangedDuringCapture");
        if (input.Request.EligibilityTopology.CapturedAt > input.RestorePointCreatedAt)
            Add(issues, "EligibilityCapturedAfterRestorePoint");
        if (input.Request.CaptureTopology.CapturedAt < input.RestorePointCreatedAt ||
            input.Request.CaptureTopology.CapturedAt < input.Request.EligibilityTopology.CapturedAt)
            Add(issues, "CaptureTopologyPredatesRestorePoint");
        if (!SameTopology(plan, eligibility)) Add(issues, "EligibilityTopologyDoesNotMatchFrozenPlan");
        if (input.MandatoryGroupCount != plan.Count || input.MandatoryGroupCount is < 1 or > RecoveryCoverageValidationService.MaximumGroups)
            Add(issues, "MandatoryGroupCountMismatch");

        var candidates = input.Candidates.GroupBy(x => x.Node.CitusGroupId).ToDictionary(x => x.Key, x => x.ToArray());
        foreach (var group in plan.Values.OrderBy(x => x.CitusGroupId))
        {
            if (!candidates.TryGetValue(group.CitusGroupId, out var matches) || matches.Length != 1)
            {
                Add(issues, matches is null ? "MandatoryGroupMissing" : "MandatoryGroupAmbiguous", group.CitusGroupId);
                continue;
            }
            ValidateNode(input, group, matches[0], issues, evidence);
        }
        foreach (var unexpected in candidates.Keys.Except(plan.Keys)) Add(issues, "CrossTopologyGroupEvidence", unexpected);
        var orderedIssues = issues.Distinct().OrderBy(x => x.CitusGroupId).ThenBy(x => x.Code, StringComparer.Ordinal).ToArray();
        var orderedEvidence = evidence.OrderBy(x => x.CitusGroupId).ToArray();
        return new(1, input.Request.BackupRunId, input.Request.RestorePointOperationId, input.ClusterId,
            input.Request.EligibilityTopology.Fingerprint, input.Request.CaptureTopology.Fingerprint,
            input.CoordinatorRestorePointLsn, input.RestorePointCreatedAt, input.MandatoryGroupCount,
            orderedEvidence.Length, orderedIssues.Length == 0 && orderedEvidence.Length == input.MandatoryGroupCount,
            input.InputSha256, orderedEvidence, orderedIssues,
            input.Request.CaptureTopology.Groups.OrderBy(x => x.CitusGroupId).Select(x => new RecoveryCoveragePrimaryNodeV1(
                x.CitusGroupId, x.ActivePrimary.CitusNodeId, x.ActivePrimary.Host, x.ActivePrimary.Port,
                x.ActivePrimary.CitusRole, "default", x.ActivePrimary.SystemIdentifier,
                x.ActivePrimary.TimelineId, x.ActivePrimary.PostgresMajor)).ToArray());
    }

    private static void ValidateNode(RecoveryCoverageValidationInput input, RecoveryCoverageTopologyGroupV1 group,
        RecoveryCoverageCandidate candidate, List<RecoveryCoverageValidationIssueV1> issues,
        List<RecoveryCoverageNodeEvidenceV1> evidence)
    {
        var node = candidate.Node; var set = candidate.Set; var payload = candidate.ProbePayload; var result = candidate.ProbeResult;
        var before = issues.Count;
        if (node.BackupRunId != input.Request.BackupRunId) Add(issues, "CrossRunNodeEvidence", group.CitusGroupId);
        if (node.Status != NodeOperationStatus.Succeeded) Add(issues, "BaseBackupNodeNotSucceeded", group.CitusGroupId);
        if (!Identity(group, node.SystemIdentifier, node.TimelineId, node.PostgresMajor)) Add(issues, "NodeIdentityDrift", group.CitusGroupId);
        if (set is null) Add(issues, "EligibleBaseBackupMissingOrAmbiguous", group.CitusGroupId);
        else
        {
            if (set.ClusterId != input.ClusterId || set.CitusGroupId != group.CitusGroupId) Add(issues, "CrossClusterBackupSet", group.CitusGroupId);
            if (set.Provider != "PgBackRest" || set.ProviderRepositoryId != candidate.RepositoryId || set.ProviderStanza != candidate.Stanza)
                Add(issues, "CrossRepositoryBackupSet", group.CitusGroupId);
            if (set.Origin != NodeBackupSetOrigin.ManagerCreated) Add(issues, "UnmanagedBackupSetOrigin", group.CitusGroupId);
            if (!set.IsCurrentlyAvailable) Add(issues, "ProviderBackupSetUnavailable", group.CitusGroupId);
            if (set.CompletedAt > input.RestorePointCreatedAt) Add(issues, "BaseBackupCompletedAfterRestorePoint", group.CitusGroupId);
            if (!Identity(group, set.SystemIdentifier, set.TimelineId, set.PostgresMajor)) Add(issues, "BackupSetIdentityDrift", group.CitusGroupId);
            if (!TryCanonicalLsn(set.BackupStopLsn, out _) ||
                !Fixed(node.BackupStopLsn, set.BackupStopLsn))
                Add(issues, "BaseBackupStopLsnInvalid", group.CitusGroupId);
            var observation = candidate.LatestObservation;
            if (observation is null || observation.ObservedAt < input.RestorePointCreatedAt || !observation.ExistsAtProvider)
                Add(issues, "ProviderSetNotConfirmedAfterRestorePoint", group.CitusGroupId);
            else if (observation.SystemIdentifierDrifted || observation.TimelineDrifted || observation.PostgresMajorDrifted ||
                     observation.WalGapDetected)
                Add(issues, observation.WalGapDetected ? "ProviderWalGap" : "ProviderIdentityDrift", group.CitusGroupId);
        }
        if (candidate.WalProbeJobId is null || payload is null || result is null)
            Add(issues, "WalProbeMissingOrTimedOut", group.CitusGroupId);
        else
        {
            if (candidate.WalProbeEvidenceCount != 1)
                Add(issues, "WalProbeEvidenceAmbiguous", group.CitusGroupId);
            if (candidate.ExpectedAgentInstanceId <= 0 || !node.AgentId.HasValue ||
                candidate.JobAgentId != node.AgentId ||
                candidate.JobAgentInstanceId != candidate.ExpectedAgentInstanceId)
                Add(issues, "CrossAgentWalProbeEvidence", group.CitusGroupId);
            if (payload.BackupRunNodeId != node.Id || result.BackupRunNodeId != node.Id ||
                payload.InstanceId != node.InstanceId || result.InstanceId != node.InstanceId)
                Add(issues, "CrossNodeWalProbeEvidence", group.CitusGroupId);
            if (payload.RepositoryId != candidate.RepositoryId || result.RepositoryId != candidate.RepositoryId ||
                payload.Stanza != candidate.Stanza || result.Stanza != candidate.Stanza)
                Add(issues, "CrossRepositoryWalProbeEvidence", group.CitusGroupId);
            if (!Fixed(payload.CoordinatorRestorePointLsn, input.CoordinatorRestorePointLsn) ||
                !Fixed(result.CoordinatorRestorePointLsn, input.CoordinatorRestorePointLsn))
                Add(issues, "RestorePointLsnMismatch", group.CitusGroupId);
            if (!Identity(group, result.SystemIdentifier, result.TimelineId, result.PostgresMajor) ||
                !Identity(group, payload.ExpectedSystemIdentifier, payload.ExpectedTimelineId, payload.ExpectedPostgresMajor))
                Add(issues, "WalProbeIdentityDrift", group.CitusGroupId);
            if (result.SchemaVersion != 1 || !TryCanonicalLsn(result.ProbeLsn, out var probeLsn) ||
                !ValidSegment(result.ProbeSegment) ||
                !Fixed(node.WalCoverageProbeLsn, result.ProbeLsn) || !Fixed(node.WalCoverageSegment, result.ProbeSegment))
                Add(issues, "WalCoverageEvidenceInvalid", group.CitusGroupId);
            if (set is not null && (!TryCanonicalLsn(set.BackupStopLsn, out var backupStopLsn) ||
                !TryCanonicalLsn(result.ProbeLsn, out probeLsn) || backupStopLsn > probeLsn))
                Add(issues, "BaseBackupWalIntervalInvalid", group.CitusGroupId);
            if (!ValidArchiveInterval(result, group.TimelineId))
                Add(issues, "WalArchiveIntervalInvalid", group.CitusGroupId);
            if (result.CoveredAt < input.RestorePointCreatedAt) Add(issues, "WalCoveragePredatesRestorePoint", group.CitusGroupId);
        }
        if (issues.Count == before && set is not null && candidate.WalProbeJobId.HasValue && result is not null)
            evidence.Add(new(group.CitusGroupId, node.Id, set.Id, candidate.WalProbeJobId.Value,
                candidate.RepositoryId, candidate.Stanza, set.ProviderBackupSetId, set.SystemIdentifier,
                set.TimelineId, set.PostgresMajor, set.CompletedAt, set.BackupStopLsn,
                result.ProbeLsn.ToUpperInvariant(), result.ProbeSegment.ToUpperInvariant(), result.CoveredAt));
    }

    private static Dictionary<int, RecoveryCoverageTopologyGroupV1> UniqueGroups(
        IReadOnlyList<RecoveryCoverageTopologyGroupV1> groups, string code,
        List<RecoveryCoverageValidationIssueV1> issues)
    {
        var result = new Dictionary<int, RecoveryCoverageTopologyGroupV1>();
        foreach (var group in groups)
            if (!result.TryAdd(group.CitusGroupId, group)) Add(issues, code, group.CitusGroupId);
        return result;
    }

    private static Dictionary<int, RecoveryCoverageTopologyGroupV1> ValidateTopology(
        CitusPhysicalTopologySnapshot snapshot, string scope,
        List<RecoveryCoverageValidationIssueV1> issues)
    {
        if (snapshot.FormatVersion != 2 ||
            !Fixed(snapshot.Fingerprint, CitusPhysicalTopologyCollector.Fingerprint(snapshot.Groups)))
            Add(issues, $"{scope}TopologyFingerprintInvalid");
        var projected = new List<RecoveryCoverageTopologyGroupV1>(snapshot.Groups.Count);
        foreach (var group in snapshot.Groups)
        {
            var primary = group.ActivePrimary;
            if (group.CitusGroupId < 0 || primary.CitusGroupId != group.CitusGroupId ||
                primary.CitusNodeId <= 0 || string.IsNullOrWhiteSpace(primary.InstanceId) ||
                primary.CandidateKind != PhysicalNodeCandidateKind.ActivePrimary ||
                string.IsNullOrWhiteSpace(primary.SystemIdentifier) || primary.TimelineId <= 0 ||
                primary.PostgresMajor is < 14 or > 18 || primary.ObservedAt == default ||
                primary.ObservedAt > snapshot.CapturedAt)
                Add(issues, $"{scope}TopologyIdentityInvalid", group.CitusGroupId);
            projected.Add(new(group.CitusGroupId, primary.SystemIdentifier,
                primary.TimelineId, primary.PostgresMajor));
        }
        var result = UniqueGroups(projected, $"{scope}TopologyAmbiguous", issues);
        foreach (var duplicate in projected.GroupBy(x => x.SystemIdentifier, StringComparer.Ordinal)
                     .Where(x => x.Count() > 1))
            foreach (var group in duplicate) Add(issues, $"{scope}TopologyIdentityAmbiguous", group.CitusGroupId);
        return result;
    }

    private static bool SameTopology(IReadOnlyDictionary<int, RecoveryCoverageTopologyGroupV1> left,
        IReadOnlyDictionary<int, RecoveryCoverageTopologyGroupV1> right) => left.Count == right.Count &&
        left.All(x => right.TryGetValue(x.Key, out var value) && Identity(x.Value,
            value.SystemIdentifier, value.TimelineId, value.PostgresMajor));
    private static bool Identity(RecoveryCoverageTopologyGroupV1 expected, string systemId, int timeline, int major) =>
        Fixed(expected.SystemIdentifier, systemId) && expected.TimelineId == timeline && expected.PostgresMajor == major;
    private static bool Fixed(string? left, string? right) => !string.IsNullOrEmpty(left) &&
        left.Length == right?.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    private static bool TryCanonicalLsn(string? value, out ulong result)
    {
        result = 0;
        if (value is null || !CanonicalLsnRegex().IsMatch(value)) return false;
        var parts = value.Split('/');
        if (!uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var high) ||
            !uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var low)) return false;
        result = ((ulong)high << 32) | low;
        return result != 0;
    }
    private static bool ValidArchiveInterval(CaptureWalCoverageProbeResultV1 result, int timeline)
    {
        if (!ValidSegment(result.ProbeSegment) || !ValidSegment(result.ArchiveMin) ||
            !ValidSegment(result.ArchiveMax) ||
            !TrySegmentTimeline(result.ProbeSegment, out var probeTimeline) ||
            !TrySegmentTimeline(result.ArchiveMin, out var minimumTimeline) ||
            !TrySegmentTimeline(result.ArchiveMax, out var maximumTimeline) ||
            probeTimeline != timeline || minimumTimeline != timeline || maximumTimeline != timeline)
            return false;
        return string.CompareOrdinal(result.ArchiveMin, result.ProbeSegment) <= 0 &&
            string.CompareOrdinal(result.ProbeSegment, result.ArchiveMax) <= 0;
    }
    private static bool TrySegmentTimeline(string value, out int timeline) =>
        int.TryParse(value[..8], System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out timeline);
    private static bool ValidSegment(string value) => value.Length == 24 && WalSegmentRegex().IsMatch(value);
    private static void Add(List<RecoveryCoverageValidationIssueV1> issues, string code, int? group = null) => issues.Add(new(code, group));
    [GeneratedRegex("^[0-9A-F]{24}$", RegexOptions.CultureInvariant)] private static partial Regex WalSegmentRegex();
    [GeneratedRegex("^[0-9A-F]{1,8}/[0-9A-F]{1,8}$", RegexOptions.CultureInvariant)] private static partial Regex CanonicalLsnRegex();
}
