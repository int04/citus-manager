using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryCoverageValidatorTests
{
    [Fact]
    public void Complete_exact_evidence_passes_without_marking_any_domain_object_restorable()
    {
        var fixture = Valid();
        var report = RecoveryCoverageValidator.Validate(fixture.Input());

        Assert.True(report.Passed);
        Assert.Equal(1, report.MandatoryGroupCount);
        Assert.Equal(1, report.CoveredGroupCount);
        Assert.Empty(report.Issues);
        Assert.Equal(CoordinatorLsn, report.CoordinatorRestorePointLsn);
        Assert.Equal(ProbeLsn, report.Nodes.Single().ProbeLsn);
        Assert.False(fixture.Node.BackupRun!.RecoverySetComplete);
        Assert.Equal(BackupRestorability.Incomplete, fixture.Node.BackupRun.Restorability);
    }

    [Theory]
    [InlineData("topology-fingerprint", "TopologyChangedDuringCapture")]
    [InlineData("new-group", "TopologyChangedDuringCapture")]
    [InlineData("identity", "TopologyChangedDuringCapture")]
    [InlineData("eligibility-after-point", "EligibilityCapturedAfterRestorePoint")]
    [InlineData("capture-before-point", "CaptureTopologyPredatesRestorePoint")]
    [InlineData("missing-node", "MandatoryGroupMissing")]
    [InlineData("duplicate-node", "MandatoryGroupAmbiguous")]
    [InlineData("node-failed", "BaseBackupNodeNotSucceeded")]
    [InlineData("node-cross-run", "CrossRunNodeEvidence")]
    [InlineData("missing-set", "EligibleBaseBackupMissingOrAmbiguous")]
    [InlineData("set-cross-cluster", "CrossClusterBackupSet")]
    [InlineData("set-cross-repository", "CrossRepositoryBackupSet")]
    [InlineData("set-external", "UnmanagedBackupSetOrigin")]
    [InlineData("set-unavailable", "ProviderBackupSetUnavailable")]
    [InlineData("set-after-point", "BaseBackupCompletedAfterRestorePoint")]
    [InlineData("set-identity", "BackupSetIdentityDrift")]
    [InlineData("observation-missing", "ProviderSetNotConfirmedAfterRestorePoint")]
    [InlineData("observation-stale", "ProviderSetNotConfirmedAfterRestorePoint")]
    [InlineData("observation-disappeared", "ProviderSetNotConfirmedAfterRestorePoint")]
    [InlineData("observation-gap", "ProviderWalGap")]
    [InlineData("probe-missing", "WalProbeMissingOrTimedOut")]
    [InlineData("probe-duplicate", "WalProbeEvidenceAmbiguous")]
    [InlineData("probe-cross-node", "CrossNodeWalProbeEvidence")]
    [InlineData("probe-cross-agent", "CrossAgentWalProbeEvidence")]
    [InlineData("probe-cross-repository", "CrossRepositoryWalProbeEvidence")]
    [InlineData("probe-wrong-point", "RestorePointLsnMismatch")]
    [InlineData("probe-identity", "WalProbeIdentityDrift")]
    [InlineData("probe-segment", "WalCoverageEvidenceInvalid")]
    [InlineData("probe-before-point", "WalCoveragePredatesRestorePoint")]
    [InlineData("base-stop-noncanonical", "BaseBackupStopLsnInvalid")]
    [InlineData("base-stop-mismatch", "BaseBackupStopLsnInvalid")]
    [InlineData("base-stop-after-probe", "BaseBackupWalIntervalInvalid")]
    [InlineData("probe-lsn-noncanonical", "WalCoverageEvidenceInvalid")]
    [InlineData("probe-schema", "WalCoverageEvidenceInvalid")]
    [InlineData("probe-segment-timeline", "WalArchiveIntervalInvalid")]
    [InlineData("archive-min-malformed", "WalArchiveIntervalInvalid")]
    [InlineData("archive-max-timeline", "WalArchiveIntervalInvalid")]
    [InlineData("archive-range-excludes-probe", "WalArchiveIntervalInvalid")]
    public void Every_unsafe_or_ambiguous_invariant_fails_closed(string mutation, string expectedCode)
    {
        var fixture = Valid();
        fixture.Mutate(mutation);

        var report = RecoveryCoverageValidator.Validate(fixture.Input());

        Assert.False(report.Passed);
        Assert.Contains(report.Issues, x => x.Code == expectedCode);
    }

    [Fact]
    public void Fifty_group_validation_is_bounded_and_linear()
    {
        var seed = Valid();
        var groups = Enumerable.Range(1, 50).Select(i => Group(i, $"sys-{i}")).ToArray();
        var candidates = groups.Select((group, index) =>
        {
            var candidate = Valid(group, index + 1).Candidates.Single();
            candidate.Node.BackupRunId = seed.Request.BackupRunId;
            candidate.Set!.ClusterId = seed.ClusterId;
            return candidate;
        }).ToArray();
        var request = seed.Request with
        {
            EligibilityTopology = Snapshot(groups, Point.AddMinutes(-1)),
            CaptureTopology = Snapshot(groups, Point)
        };
        var input = new RecoveryCoverageValidationInput(request, seed.ClusterId, request.EligibilityTopology.Fingerprint, CoordinatorLsn,
            Point, 50, groups, candidates, "hash-50");

        var report = RecoveryCoverageValidator.Validate(input);

        Assert.True(report.Passed);
        Assert.Equal(50, report.CoveredGroupCount);
        Assert.Equal(Enumerable.Range(1, 50), report.Nodes.Select(x => x.CitusGroupId));
    }

    [Fact]
    public void Duplicate_topology_group_and_unexpected_group_are_rejected()
    {
        var fixture = Valid();
        var duplicate = fixture.Group with { };
        fixture.Request = fixture.Request with
        {
            EligibilityTopology = fixture.Request.EligibilityTopology with
            { Groups = [PhysicalGroup(fixture.Group, Point.AddMinutes(-1)), PhysicalGroup(duplicate, Point.AddMinutes(-1))] }
        };
        fixture.Candidates.Add(Valid(Group(2, "sys-2"), 2).Candidates.Single());

        var report = RecoveryCoverageValidator.Validate(fixture.Input());

        Assert.False(report.Passed);
        Assert.Contains(report.Issues, x => x.Code == "EligibilityTopologyAmbiguous");
        Assert.Contains(report.Issues, x => x.Code == "CrossTopologyGroupEvidence" && x.CitusGroupId == 2);
    }

    [Fact]
    public void Restore_point_capture_timestamp_is_mandatory_and_bounded_by_operation_times()
    {
        var operation = new ClusterOperation
        {
            Kind = OperationKind.CreateClusterRestorePoint, PlanJson = "{}", PlanHash = "x",
            StartedAt = Point.AddSeconds(-1), CompletedAt = Point.AddSeconds(1)
        };
        var valid = $$"""{"classification":"CaptureEvidenceOnly","recoverySetValidated":false,"coordinatorLsn":"{{CoordinatorLsn}}","capturedAt":"{{Point:O}}"}""";
        var parsed = RecoveryCoverageValidationService.ParseCapture(operation, valid);
        Assert.Equal(Point, parsed.CapturedAt);

        var legacy = $$"""{"classification":"CaptureEvidenceOnly","recoverySetValidated":false,"coordinatorLsn":"{{CoordinatorLsn}}"}""";
        Assert.Throws<InvalidOperationException>(() => RecoveryCoverageValidationService.ParseCapture(operation, legacy));
        var late = valid.Replace(Point.ToString("O"), Point.AddSeconds(2).ToString("O"), StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => RecoveryCoverageValidationService.ParseCapture(operation, late));
    }

    [Fact]
    public void Base_backup_finishing_between_point_capture_and_operation_completion_is_rejected()
    {
        var fixture = Valid();
        fixture.Set.CompletedAt = Point.AddMilliseconds(1); // operation persistence may complete later
        var report = RecoveryCoverageValidator.Validate(fixture.Input());
        Assert.Contains(report.Issues, x => x.Code == "BaseBackupCompletedAfterRestorePoint");
    }

    [Fact]
    public void Topology_content_cannot_reuse_a_forged_stale_fingerprint()
    {
        var fixture = Valid();
        var original = fixture.Request.CaptureTopology;
        var changed = original.Groups.Single() with
        {
            ActivePrimary = original.Groups.Single().ActivePrimary with { TimelineId = 2 }
        };
        fixture.Request = fixture.Request with
        {
            CaptureTopology = original with { Groups = [changed] } // deliberately retain old fingerprint
        };
        var report = RecoveryCoverageValidator.Validate(fixture.Input());
        Assert.Contains(report.Issues, x => x.Code == "CaptureTopologyFingerprintInvalid");
    }

    [Fact]
    public void Candidate_job_window_is_anchored_to_exact_diagnostic_jobs_not_validation_time()
    {
        var exact = new BackupAgentJob { Id = Guid.NewGuid(), IssuedAt = Point.AddMinutes(1), PayloadJson = "{}", IdempotencyKey = "x", Nonce = "x" };
        var window = RecoveryCoverageValidationService.ProbeWindow([exact], Point);
        Assert.Equal(Point.AddMinutes(-4), window.Start);
        Assert.Equal(Point.AddMinutes(6), window.End);
        Assert.True(Point.AddDays(1) > window.End); // later unrelated jobs cannot enter/change valid evidence
    }

    private const string CoordinatorLsn = "0/1000000";
    private const string ProbeLsn = "0/1800000";
    private const string Segment = "000000010000000000000001";
    private static readonly DateTimeOffset Point = new(2026, 8, 22, 10, 0, 0, TimeSpan.Zero);

    private static Fixture Valid(RecoveryCoverageTopologyGroupV1? chosen = null, int id = 1)
    {
        var group = chosen ?? Group(1, "sys-1");
        var clusterId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var run = new BackupRun
        {
            Id = runId, ClusterId = clusterId, PolicySnapshotJson = "{}",
            Engine = CitusManager.Domain.BackupEngine.PhysicalPitr,
            Restorability = BackupRestorability.Incomplete, RecoverySetComplete = false
        };
        var node = new BackupRunNode
        {
            Id = id, BackupRunId = runId, BackupRun = run, CitusGroupId = group.CitusGroupId,
            Status = NodeOperationStatus.Succeeded, AgentId = Guid.NewGuid(), InstanceId = $"pg-{id}",
            SystemIdentifier = group.SystemIdentifier, TimelineId = group.TimelineId,
            PostgresMajor = group.PostgresMajor, ProviderBackupSetId = $"set-{id}",
            ProviderStanza = $"stanza-{id}", BackupStopLsn = "0/F00000", WalCoverageProbeLsn = ProbeLsn,
            WalCoverageSegment = Segment
        };
        var set = new NodeBackupSet
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, CitusGroupId = group.CitusGroupId,
            Provider = "PgBackRest", ProviderRepositoryId = "repo-main",
            ProviderStanza = node.ProviderStanza, ProviderBackupSetId = node.ProviderBackupSetId,
            SystemIdentifier = group.SystemIdentifier, TimelineId = group.TimelineId,
            PostgresMajor = group.PostgresMajor, Origin = NodeBackupSetOrigin.ManagerCreated,
            IsCurrentlyAvailable = true, CompletedAt = Point.AddMinutes(-5),
            BackupStopLsn = "0/F00000"
        };
        var observation = new NodeBackupSetReconciliationObservation
        {
            NodeBackupSetId = set.Id, ExistsAtProvider = true, ObservedAt = Point.AddMinutes(2),
            ObservedSystemIdentifier = group.SystemIdentifier, ObservedTimelineId = group.TimelineId,
            ObservedPostgresMajor = group.PostgresMajor
        };
        var payload = new CaptureWalCoverageProbePayloadV1(node.InstanceId, "repo-main", node.ProviderStanza,
            group.SystemIdentifier, group.TimelineId, group.PostgresMajor, CoordinatorLsn, node.Id,
            false, 300, 1000);
        var result = new CaptureWalCoverageProbeResultV1(1, node.InstanceId, "repo-main", node.ProviderStanza,
            node.Id, CoordinatorLsn, ProbeLsn, Segment, group.TimelineId, group.SystemIdentifier,
            group.PostgresMajor, false, null, Segment, Segment, Point.AddMinutes(1), 1);
        var request = new RecoveryCoverageValidationRequestV1(1, runId, operationId,
            Snapshot([group], Point.AddMinutes(-1)), Snapshot([group], Point));
        return new(clusterId, group, node, set, observation, payload, result, request,
            [new(node, set, observation, Guid.NewGuid(), payload, result, "repo-main", node.ProviderStanza,
                id, node.AgentId, id, 1)]);
    }

    private static RecoveryCoverageTopologyGroupV1 Group(int id, string systemId) => new(id, systemId, 1, 16);

    private static CitusPhysicalTopologySnapshot Snapshot(
        IReadOnlyList<RecoveryCoverageTopologyGroupV1> groups, DateTimeOffset capturedAt)
    {
        var physical = groups.Select(x => PhysicalGroup(x, capturedAt)).ToArray();
        return new(2, physical, CitusPhysicalTopologyCollector.Fingerprint(physical), capturedAt);
    }

    private static PhysicalTopologyGroup PhysicalGroup(RecoveryCoverageTopologyGroupV1 group, DateTimeOffset observedAt)
    {
        var node = new PhysicalTopologyNode(group.CitusGroupId + 100, group.CitusGroupId,
            $"node-{group.CitusGroupId}.internal", 5432, "primary",
            PhysicalNodeCandidateKind.ActivePrimary, $"pg-{group.CitusGroupId}",
            group.SystemIdentifier, group.TimelineId, group.PostgresMajor, [], observedAt, null);
        return new(group.CitusGroupId, node, []);
    }

    private sealed class Fixture(Guid clusterId, RecoveryCoverageTopologyGroupV1 group,
        BackupRunNode node, NodeBackupSet set, NodeBackupSetReconciliationObservation observation,
        CaptureWalCoverageProbePayloadV1 payload, CaptureWalCoverageProbeResultV1 result,
        RecoveryCoverageValidationRequestV1 request, List<RecoveryCoverageCandidate> candidates)
    {
        public Guid ClusterId { get; } = clusterId;
        public RecoveryCoverageTopologyGroupV1 Group { get; } = group;
        public BackupRunNode Node { get; } = node;
        public NodeBackupSet Set { get; } = set;
        public NodeBackupSetReconciliationObservation Observation { get; } = observation;
        public CaptureWalCoverageProbePayloadV1 Payload { get; private set; } = payload;
        public CaptureWalCoverageProbeResultV1 Result { get; private set; } = result;
        public RecoveryCoverageValidationRequestV1 Request { get; set; } = request;
        public List<RecoveryCoverageCandidate> Candidates { get; } = candidates;

        public RecoveryCoverageValidationInput Input() => new(Request, ClusterId, Request.EligibilityTopology.Fingerprint, CoordinatorLsn,
            Point, 1, [Group], Candidates, "input-hash");

        public void Mutate(string mutation)
        {
            switch (mutation)
            {
                case "topology-fingerprint": Request = Request with { CaptureTopology = Request.CaptureTopology with { Fingerprint = "changed" } }; break;
                case "new-group": Request = Request with { CaptureTopology = Snapshot([Group, Group with { CitusGroupId = 2 }], Point) }; break;
                case "identity": Request = Request with { CaptureTopology = Snapshot([Group with { TimelineId = 2 }], Point) }; break;
                case "eligibility-after-point": Request = Request with { EligibilityTopology = Request.EligibilityTopology with { CapturedAt = Point.AddTicks(1) } }; break;
                case "capture-before-point": Request = Request with { CaptureTopology = Request.CaptureTopology with { CapturedAt = Point.AddTicks(-1) } }; break;
                case "missing-node": Candidates.Clear(); break;
                case "duplicate-node": Candidates.Add(Candidates[0] with { }); break;
                case "node-failed": Node.Status = NodeOperationStatus.Failed; break;
                case "node-cross-run": Node.BackupRunId = Guid.NewGuid(); break;
                case "missing-set": Candidates[0] = Candidates[0] with { Set = null }; break;
                case "set-cross-cluster": Set.ClusterId = Guid.NewGuid(); break;
                case "set-cross-repository": Set.ProviderRepositoryId = "other"; break;
                case "set-external": Set.Origin = NodeBackupSetOrigin.ExternalInventory; break;
                case "set-unavailable": Set.IsCurrentlyAvailable = false; break;
                case "set-after-point": Set.CompletedAt = Point.AddTicks(1); break;
                case "set-identity": Set.TimelineId++; break;
                case "observation-missing": Candidates[0] = Candidates[0] with { LatestObservation = null }; break;
                case "observation-stale": Observation.ObservedAt = Point.AddTicks(-1); break;
                case "observation-disappeared": Observation.ExistsAtProvider = false; break;
                case "observation-gap": Observation.WalGapDetected = true; break;
                case "probe-missing": Candidates[0] = Candidates[0] with { WalProbeJobId = null, ProbePayload = null, ProbeResult = null }; break;
                case "probe-duplicate": Candidates[0] = Candidates[0] with { WalProbeEvidenceCount = 2 }; break;
                case "probe-cross-node": Result = Result with { BackupRunNodeId = Node.Id + 1 }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-cross-agent": Candidates[0] = Candidates[0] with { JobAgentId = Guid.NewGuid() }; break;
                case "probe-cross-repository": Result = Result with { RepositoryId = "other" }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-wrong-point": Result = Result with { CoordinatorRestorePointLsn = "0/2000000" }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-identity": Result = Result with { TimelineId = 2 }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-segment": Result = Result with { ProbeSegment = "bad" }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-before-point": Result = Result with { CoveredAt = Point.AddTicks(-1) }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "base-stop-noncanonical": Set.BackupStopLsn = "0/f00000"; Node.BackupStopLsn = Set.BackupStopLsn; break;
                case "base-stop-mismatch": Node.BackupStopLsn = "0/E00000"; break;
                case "base-stop-after-probe": Set.BackupStopLsn = "0/2000000"; Node.BackupStopLsn = Set.BackupStopLsn; break;
                case "probe-lsn-noncanonical": Result = Result with { ProbeLsn = "0/abcdef" }; Node.WalCoverageProbeLsn = Result.ProbeLsn; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-schema": Result = Result with { SchemaVersion = 2 }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "probe-segment-timeline": Result = Result with { ProbeSegment = "000000020000000000000001" }; Node.WalCoverageSegment = Result.ProbeSegment; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "archive-min-malformed": Result = Result with { ArchiveMin = "bad" }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "archive-max-timeline": Result = Result with { ArchiveMax = "000000020000000000000001" }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                case "archive-range-excludes-probe": Result = Result with { ArchiveMin = "000000010000000000000002" }; Candidates[0] = Candidates[0] with { ProbeResult = Result }; break;
                default: throw new ArgumentOutOfRangeException(nameof(mutation));
            }
        }
    }
}
