using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryObservabilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PrometheusFormatter_EmitsHelpTypesStableLabelsAndEscapesValues()
    {
        var text = PrometheusTextFormatter.Format([
            new("z_total", RecoveryMetricType.Counter, 2, new Dictionary<string, string> { ["status"] = "ok\n\"x\\" }),
            new("a_value", RecoveryMetricType.Gauge, 1.5, new Dictionary<string, string>())]);
        Assert.StartsWith("# HELP a_value Citus Manager recovery metric a_value.\n# TYPE a_value gauge\n", text);
        Assert.Contains("status=\"ok\\n\\\"x\\\\\"", text);
        Assert.Equal(1, Count(text, "# HELP z_total "));
        Assert.Equal(1, Count(text, "# TYPE z_total "));
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", PrometheusTextFormatter.ContentType);
        Assert.Throws<InvalidOperationException>(() => PrometheusTextFormatter.Format([
            new("duplicate", RecoveryMetricType.Gauge, 1, new Dictionary<string, string>()),
            new("duplicate", RecoveryMetricType.Gauge, 2, new Dictionary<string, string>())]));
    }

    [Fact]
    public async Task Ledger_CountersSurviveSourceDeletionAndRestart_WithoutDoubleCount()
    {
        var database = Guid.NewGuid().ToString();
        await using var db = Db(database); var cluster = Cluster(); db.Clusters.Add(cluster);
        var run = new BackupRun
        {
            ClusterId = cluster.Id,
            PolicySnapshotJson = "{}",
            Engine = BackupEngine.PhysicalPitr,
            Status = BackupRunStatus.Succeeded,
            StartedAt = Now.AddMinutes(-2),
            CompletedAt = Now.AddMinutes(-1)
        };
        db.BackupRuns.Add(run); await db.SaveChangesAsync();
        var ledger = new RecoveryMetricsLedger(db);
        await ledger.ReconcileClusterAsync(cluster.Id, default);
        await ledger.ReconcileClusterAsync(cluster.Id, default);
        var first = await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default);
        db.BackupRuns.Remove(run); await db.SaveChangesAsync();
        await using var restarted = Db(database);
        var second = await new RecoveryMetricsSnapshotCollector(restarted, new FixedTime(Now)).CollectAsync(default);
        Assert.Equal(PrometheusTextFormatter.Format(first), PrometheusTextFormatter.Format(second));
        Assert.Equal(1, Assert.Single(second, x => x.Name == "citus_manager_backup_runs_total").Value);
        Assert.Equal(1, Assert.Single(second, x => x.Name == "citus_manager_backup_run_duration_seconds" && x.Suffix == "_count").Value);
        Assert.Single(restarted.RecoveryMetricObservations);
    }

    [Fact]
    public async Task Ledger_ReconcilesLargeHistoryInBoundedCrashResumableBatches()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        for (var i = 0; i < 250; i++) db.BackupRuns.Add(new BackupRun
        {
            ClusterId = cluster.Id,
            PolicySnapshotJson = "{}",
            Status = BackupRunStatus.Succeeded,
            CreatedAt = Now.AddMinutes(-i - 2),
            StartedAt = Now.AddMinutes(-i - 2),
            CompletedAt = Now.AddMinutes(-i - 1)
        });
        await db.SaveChangesAsync(); var ledger = new RecoveryMetricsLedger(db);
        await ledger.ReconcileClusterAsync(cluster.Id, default);
        Assert.Equal(RecoveryMetricsLedger.BatchSize, await db.RecoveryMetricObservations.CountAsync(x => x.Kind == RecoveryMetricObservationKind.BackupRun));
        await ledger.ReconcileClusterAsync(cluster.Id, default);
        Assert.Equal(200, await db.RecoveryMetricObservations.CountAsync(x => x.Kind == RecoveryMetricObservationKind.BackupRun));
        await ledger.ReconcileClusterAsync(cluster.Id, default);
        Assert.Equal(250, await db.RecoveryMetricObservations.CountAsync(x => x.Kind == RecoveryMetricObservationKind.BackupRun));
    }

    [Fact]
    public async Task ScrapeDoesNotMaterializeTenThousandRawFacts()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        for (var i = 0; i < 10_000; i++) db.RecoveryMetricObservations.Add(new RecoveryMetricObservation
        {
            SourceKey = $"raw:{i}",
            SourceId = Guid.NewGuid(),
            Kind = RecoveryMetricObservationKind.BackupRun,
            ClusterId = cluster.Id,
            Engine = BackupEngine.LogicalPortable,
            Operation = BackupOperationKind.LogicalExport,
            Status = BackupRunStatus.Succeeded.ToString(),
            OccurredAt = Now,
            AppliedToAggregates = true
        });
        db.RecoveryMetricAggregates.Add(new RecoveryMetricAggregate
        {
            SeriesKey = "stable",
            Name = "citus_manager_backup_runs_total",
            Type = RecoveryMetricTypeCode.Counter,
            LabelsJson = "{\"engine\":\"LogicalPortable\",\"status\":\"Succeeded\"}",
            Value = 10_000,
            UpdatedAt = Now
        });
        await db.SaveChangesAsync();
        var metrics = await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default);
        Assert.Equal(10_000, Assert.Single(metrics, x => x.Name == "citus_manager_backup_runs_total").Value);
        Assert.Single(metrics);
    }

    [Fact]
    public async Task ConcurrentReconcileAndDeleteFlushConvergeExactlyOnce()
    {
        var database = Guid.NewGuid().ToString(); Guid clusterId; Guid runId;
        await using (var seed = Db(database))
        {
            var cluster = Cluster(); clusterId = cluster.Id; seed.Clusters.Add(cluster);
            var run = new BackupRun
            {
                ClusterId = clusterId,
                PolicySnapshotJson = "{}",
                Status = BackupRunStatus.Succeeded,
                StartedAt = Now.AddMinutes(-2),
                CompletedAt = Now.AddMinutes(-1)
            }; runId = run.Id; seed.BackupRuns.Add(run); await seed.SaveChangesAsync();
        }
        await using var first = Db(database); await using var second = Db(database);
        await Task.WhenAll(new RecoveryMetricsLedger(first).ReconcileClusterAsync(clusterId, default),
            new RecoveryMetricsLedger(second).FlushBackupRunAsync(runId, default));
        await using var verify = Db(database);
        Assert.Single(verify.RecoveryMetricObservations.Where(x => x.Kind == RecoveryMetricObservationKind.BackupRun));
        Assert.Equal(1, (await verify.RecoveryMetricAggregates.SingleAsync(x => x.Name == "citus_manager_backup_runs_total")).Value);
    }

    [Fact]
    public async Task ConcurrentDifferentClustersMergeGlobalSeriesWithoutLostUpdates()
    {
        var database = Guid.NewGuid().ToString(); Guid firstId; Guid secondId;
        await using (var seed = Db(database))
        {
            var first = Cluster(); var second = Cluster(); second.Host = "two.internal"; second.Name = "two";
            firstId = first.Id; secondId = second.Id; seed.Clusters.AddRange(first, second);
            var one = TerminalRun(firstId, "first-1"); var two = TerminalRun(secondId, "second-1");
            seed.BackupRuns.AddRange(one, two); seed.RestoreRuns.AddRange(TerminalRestore(one, firstId), TerminalRestore(two, secondId)); await seed.SaveChangesAsync();
        }
        await ReconcileConcurrently(database, firstId, secondId);
        await using (var add = Db(database))
        {
            var one = TerminalRun(firstId, "first-2"); var two = TerminalRun(secondId, "second-2");
            add.BackupRuns.AddRange(one, two); add.RestoreRuns.AddRange(TerminalRestore(one, firstId), TerminalRestore(two, secondId)); await add.SaveChangesAsync();
        }
        await ReconcileConcurrently(database, firstId, secondId);
        await using var verify = Db(database);
        Assert.Equal(2, await verify.RecoveryMetricAggregates.CountAsync(x => x.Name == "citus_manager_backup_runs_total"));
        var metric = Assert.Single(await new RecoveryMetricsSnapshotCollector(verify, new FixedTime(Now)).CollectAsync(default), x => x.Name == "citus_manager_backup_runs_total");
        Assert.Equal(4, metric.Value);
        var all = await new RecoveryMetricsSnapshotCollector(verify, new FixedTime(Now)).CollectAsync(default);
        Assert.Equal(4, Assert.Single(all, x => x.Name == "citus_manager_backup_run_duration_seconds" && x.Suffix == "_count").Value);
        Assert.Equal(240, Assert.Single(all, x => x.Name == "citus_manager_backup_run_duration_seconds" && x.Suffix == "_sum").Value);
        Assert.Equal(4, Assert.Single(all, x => x.Name == "citus_manager_restore_duration_seconds" && x.Suffix == "_count").Value);
    }

    [Fact]
    public async Task WalBatchFiltersClusterBeforeTakeAndCannotMutateForeignCluster()
    {
        await using var db = Db(); var target = Cluster(); var foreign = Cluster(); foreign.Host = "foreign.internal"; foreign.Name = "foreign";
        db.Clusters.AddRange(target, foreign);
        var targetRun = TerminalRun(target.Id, "target"); var targetNode = new BackupRunNode { BackupRun = targetRun, CitusGroupId = 0 };
        targetRun.Nodes.Add(targetNode); db.BackupRuns.Add(targetRun);
        var foreignRun = TerminalRun(foreign.Id, "foreign"); db.BackupRuns.Add(foreignRun);
        for (var i = 0; i < 501; i++) foreignRun.Nodes.Add(new BackupRunNode { CitusGroupId = i });
        await db.SaveChangesAsync();
        db.BackupAgentJobs.Add(new BackupAgentJob
        {
            AgentId = Guid.NewGuid(),
            BackupRunNodeId = targetNode.Id,
            Operation = BackupAgentOperation.CaptureWalCoverageProbe,
            Status = NodeOperationStatus.Succeeded,
            ResultJson = WalJson(targetNode.Id, Now.AddSeconds(-10)),
            IssuedAt = Now.AddSeconds(-20),
            IdempotencyKey = "target",
            Nonce = "target",
            PayloadJson = "{}",
            ExpiresAt = Now.AddHours(1)
        });
        foreach (var node in foreignRun.Nodes) db.BackupAgentJobs.Add(new BackupAgentJob
        {
            AgentId = Guid.NewGuid(),
            BackupRunNodeId = node.Id,
            Operation = BackupAgentOperation.CaptureWalCoverageProbe,
            Status = NodeOperationStatus.Succeeded,
            ResultJson = WalJson(node.Id, Now),
            IssuedAt = Now.AddSeconds(-1),
            IdempotencyKey = "f" + node.Id,
            Nonce = "f" + node.Id,
            PayloadJson = "{}",
            ExpiresAt = Now.AddHours(1)
        });
        await db.SaveChangesAsync(); await new RecoveryMetricsLedger(db).ReconcileClusterAsync(target.Id, default);
        var wal = await db.RecoveryMetricObservations.Where(x => x.Kind == RecoveryMetricObservationKind.WalCoverage).ToListAsync();
        Assert.Single(wal); Assert.Equal(target.Id, wal[0].ClusterId); Assert.Equal(targetNode.Id, wal[0].SourceNodeId);
    }

    [Fact]
    public async Task ApplyPendingTouchesOnlyRequiredComponentKeysWithLargeUnrelatedCardinality()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        for (var i = 0; i < 10_000; i++) db.RecoveryMetricAggregates.Add(new RecoveryMetricAggregate
        {
            ComponentClusterId = cluster.Id,
            SeriesKey = $"unrelated:{i}",
            Name = "unrelated_metric",
            Type = RecoveryMetricTypeCode.Counter,
            LabelsJson = "{\"k\":\"" + i + "\"}",
            Value = i,
            UpdatedAt = Now
        });
        db.BackupRuns.Add(TerminalRun(cluster.Id, "touch")); await db.SaveChangesAsync();
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(cluster.Id, default);
        Assert.Equal(10_000, await db.RecoveryMetricAggregates.CountAsync(x => x.Name == "unrelated_metric"));
        Assert.Single(db.RecoveryMetricAggregates.Where(x => x.Name == "citus_manager_backup_runs_total"));
    }

    [Fact]
    public async Task ClusterSweepCursorEventuallyVisitsAllClustersWhenCapIsSmaller()
    {
        await using var db = Db(); for (var i = 0; i < 5; i++) { var cluster = Cluster(); cluster.Host = $"h{i}"; cluster.Name = $"c{i}"; db.Clusters.Add(cluster); }
        await db.SaveChangesAsync(); var seen = new HashSet<Guid>(); var time = new FixedTime(Now);
        for (var i = 0; i < 3; i++) seen.UnionWith(await RecoveryClusterSweep.NextAsync(db, "test", true, 2, time, default));
        Assert.Equal(5, seen.Count);
    }

    [Fact]
    public async Task HistogramBucketsAreCumulativeAndSumCountMatch()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        db.RecoveryMetricObservations.AddRange(
            new RecoveryMetricObservation
            {
                SourceKey = "backup:one",
                SourceId = Guid.NewGuid(),
                Kind = RecoveryMetricObservationKind.BackupRun,
                ClusterId = cluster.Id,
                Engine = BackupEngine.LogicalPortable,
                Operation = BackupOperationKind.LogicalExport,
                Status = BackupRunStatus.Succeeded.ToString(),
                DurationSeconds = 2,
                OccurredAt = Now
            },
            new RecoveryMetricObservation
            {
                SourceKey = "backup:two",
                SourceId = Guid.NewGuid(),
                Kind = RecoveryMetricObservationKind.BackupRun,
                ClusterId = cluster.Id,
                Engine = BackupEngine.LogicalPortable,
                Operation = BackupOperationKind.LogicalExport,
                Status = BackupRunStatus.Succeeded.ToString(),
                DurationSeconds = 7,
                OccurredAt = Now
            });
        await db.SaveChangesAsync();
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(cluster.Id, default);
        var histogram = (await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default))
            .Where(x => x.Name == "citus_manager_backup_run_duration_seconds").ToList();
        Assert.Equal(0, Assert.Single(histogram, x => x.Suffix == "_bucket" && x.Labels["le"] == "1").Value);
        Assert.Equal(1, Assert.Single(histogram, x => x.Suffix == "_bucket" && x.Labels["le"] == "5").Value);
        Assert.Equal(2, Assert.Single(histogram, x => x.Suffix == "_bucket" && x.Labels["le"] == "+Inf").Value);
        Assert.Equal(2, Assert.Single(histogram, x => x.Suffix == "_count").Value);
        Assert.Equal(9, Assert.Single(histogram, x => x.Suffix == "_sum").Value);
    }

    [Fact]
    public async Task Collector_FiftyGroupsHaveUniqueBoundedSeries()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        for (var i = 0; i < 50; i++) db.RecoveryMetricObservations.Add(NodeFact(cluster.Id, i, "Full", $"node:{i}"));
        await db.SaveChangesAsync();
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(cluster.Id, default);
        var metrics = await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default);
        var keys = metrics.Select(x => x.Name + x.Suffix + "|" + string.Join(',', x.Labels.OrderBy(y => y.Key).Select(y => y.Key + "=" + y.Value))).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(50, metrics.Count(x => x.Name == "citus_manager_node_backup_bytes_total"));
    }

    [Fact]
    public async Task Collector_SameGroupAcrossClustersUsesClusterLabelAndActualType()
    {
        await using var db = Db(); var first = Cluster(); var second = Cluster(); second.Host = "other.internal"; second.Name = "other";
        db.Clusters.AddRange(first, second);
        db.RecoveryMetricObservations.AddRange(NodeFact(first.Id, 0, "Differential", "node:first"), NodeFact(second.Id, 0, "Differential", "node:second"));
        await db.SaveChangesAsync();
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(first.Id, default);
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(second.Id, default);
        var metrics = await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default);
        var bytes = metrics.Where(x => x.Name == "citus_manager_node_backup_bytes_total").ToList();
        Assert.Equal(2, bytes.Count);
        Assert.Equal(2, bytes.Select(x => x.Labels["cluster"]).Distinct().Count());
        Assert.All(metrics.Where(x => x.Name == "citus_manager_node_backup_duration_seconds"), x => Assert.Equal("Differential", x.Labels["type"]));
        _ = PrometheusTextFormatter.Format(metrics);
    }

    [Fact]
    public async Task Ledger_PhysicalNodeUsesProviderActualTypeAndSize()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        var run = new BackupRun
        {
            ClusterId = cluster.Id,
            PolicySnapshotJson = "{}",
            Engine = BackupEngine.PhysicalPitr,
            OperationKind = BackupOperationKind.PhysicalBaseBackupRefresh,
            Status = BackupRunStatus.Succeeded,
            StartedAt = Now.AddMinutes(-3),
            CompletedAt = Now.AddMinutes(-1)
        };
        run.Nodes.Add(new BackupRunNode
        {
            CitusGroupId = 2,
            ProviderBackupSetId = "set-2",
            Status = NodeOperationStatus.Succeeded,
            ProcessedBytes = 1,
            StartedAt = Now.AddMinutes(-3),
            CompletedAt = Now.AddMinutes(-1)
        });
        db.BackupRuns.Add(run);
        db.NodeBackupSets.Add(new NodeBackupSet
        {
            ClusterId = cluster.Id,
            CitusGroupId = 2,
            ProviderBackupSetId = "set-2",
            Type = PhysicalBackupType.Incremental,
            RepositorySizeBytes = 999,
            CompletedAt = Now.AddMinutes(-1),
            StartedAt = Now.AddMinutes(-3)
        });
        await db.SaveChangesAsync();
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(cluster.Id, default);
        var fact = await db.RecoveryMetricObservations.SingleAsync(x => x.Kind == RecoveryMetricObservationKind.NodeBackup);
        Assert.Equal("Incremental", fact.BackupType);
        Assert.Equal(999, fact.Bytes);
    }

    [Fact]
    public async Task Collector_WalLagUsesCoveredAtAndOmitsUnknown()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint
        {
            ClusterId = cluster.Id,
            BackupRunId = Guid.NewGuid(),
            CreatedAt = Now.AddDays(-10),
            Restorability = BackupRestorability.RecoverySetValidated
        });
        await db.SaveChangesAsync();
        Assert.DoesNotContain(await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default), x => x.Name == "citus_manager_wal_archive_lag_seconds");
        db.RecoveryMetricObservations.Add(new RecoveryMetricObservation
        {
            SourceKey = "wal:1",
            SourceId = Guid.NewGuid(),
            Kind = RecoveryMetricObservationKind.WalCoverage,
            ClusterId = cluster.Id,
            Engine = BackupEngine.PhysicalPitr,
            Operation = BackupOperationKind.ClusterRecoveryPoint,
            Status = "Covered",
            CitusGroupId = 0,
            DurationSeconds = 45,
            OccurredAt = Now.AddSeconds(-45)
        });
        await db.SaveChangesAsync();
        await new RecoveryMetricsLedger(db).ReconcileClusterAsync(cluster.Id, default);
        var metric = Assert.Single(await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now)).CollectAsync(default), x => x.Name == "citus_manager_wal_archive_lag_seconds");
        Assert.Equal(45, metric.Value);
        var later = Assert.Single(await new RecoveryMetricsSnapshotCollector(db, new FixedTime(Now.AddDays(1))).CollectAsync(default),
            x => x.Name == "citus_manager_wal_archive_lag_seconds");
        Assert.Equal(45, later.Value);
    }

    [Fact]
    public async Task AlertEvaluator_FiresDeduplicatesAndResolvesAfterConsecutiveEvidence()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        db.ClusterBackupPolicies.Add(new ClusterBackupPolicy { ClusterId = cluster.Id, IsEnabled = true, Engine = BackupEngine.PhysicalPitr, RecoveryPointIntervalMinutes = 60 });
        await db.SaveChangesAsync();
        var evaluator = new RecoveryAlertEvaluator(db, Options.Create(new RecoveryObservabilityOptions { FireAfterObservations = 2, ResolveAfterObservations = 2 }), new FixedTime(Now));
        await evaluator.EvaluateClusterAsync(cluster.Id, default);
        var alert = await db.Alerts.SingleAsync(x => x.Fingerprint == "recovery-rpo");
        Assert.Equal(AlertState.Pending, alert.State);
        await evaluator.EvaluateClusterAsync(cluster.Id, default);
        Assert.Equal(AlertState.Open, alert.State);
        Assert.Single(db.Alerts.Where(x => x.Fingerprint == "recovery-rpo"));
        var run = new BackupRun { ClusterId = cluster.Id, PolicySnapshotJson = "{}" }; db.BackupRuns.Add(run);
        db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint
        {
            ClusterId = cluster.Id,
            BackupRun = run,
            Restorability = BackupRestorability.RecoverySetValidated,
            CreatedAt = Now
        });
        await db.SaveChangesAsync();
        await evaluator.EvaluateClusterAsync(cluster.Id, default); await evaluator.EvaluateClusterAsync(cluster.Id, default);
        Assert.Equal(AlertState.Resolved, alert.State);
    }

    [Fact]
    public async Task AlertEvaluator_UnknownProviderEvidenceDoesNotFalseResolve()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        db.Alerts.Add(new AlertRecord
        {
            ClusterId = cluster.Id,
            Fingerprint = "wal-archive-gap",
            Title = "safe",
            Detail = "safe",
            EvidenceCode = "WalArchiveGap",
            Severity = AlertSeverity.Critical,
            State = AlertState.Open,
            ActiveObservationCount = 2
        });
        await db.SaveChangesAsync();
        await new RecoveryAlertEvaluator(db, Options.Create(new RecoveryObservabilityOptions { FireAfterObservations = 1, ResolveAfterObservations = 1 }), new FixedTime(Now))
            .EvaluateClusterAsync(cluster.Id, default);
        Assert.Equal(AlertState.Open, (await db.Alerts.SingleAsync(x => x.Fingerprint == "wal-archive-gap")).State);
    }

    [Fact]
    public async Task AlertEvaluator_NoPolicyDoesNotCreatePolicyAlerts()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster); await db.SaveChangesAsync();
        await new RecoveryAlertEvaluator(db, Options.Create(new RecoveryObservabilityOptions { FireAfterObservations = 1 }), new FixedTime(Now)).EvaluateClusterAsync(cluster.Id, default);
        Assert.DoesNotContain(db.Alerts, x => x.Fingerprint is "recovery-rpo" or "restore-drill-overdue" or "base-backup-stale");
    }

    [Fact]
    public async Task AlertEvaluator_PlannedExpirationDoesNotRaiseIntegrityAlert()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint
        {
            ClusterId = cluster.Id,
            BackupRunId = Guid.NewGuid(),
            MandatoryGroupCount = 4,
            ManifestHmac = new string('a', 64),
            Restorability = BackupRestorability.Expired,
            ReconciliationDegraded = true,
            ReconciliationReason = "RetentionMutationInProgress",
            LastReconciledAt = Now
        });
        await db.SaveChangesAsync();
        await new RecoveryAlertEvaluator(db, Options.Create(new RecoveryObservabilityOptions { FireAfterObservations = 1 }), new FixedTime(Now)).EvaluateClusterAsync(cluster.Id, default);
        Assert.DoesNotContain(db.Alerts, x => x.Fingerprint == "recovery-evidence-lost");
    }

    [Fact]
    public async Task AlertEvaluator_OnlyPreviouslyValidatedCompletePointRaisesEvidenceLost()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint
        {
            ClusterId = cluster.Id,
            BackupRunId = Guid.NewGuid(),
            MandatoryGroupCount = 3,
            CoveredGroupCount = 1,
            ManifestHmac = new string('a', 64),
            Restorability = BackupRestorability.Invalid,
            ReconciliationDegraded = true,
            ReconciliationReason = "DependencyLost",
            LastReconciledAt = Now
        });
        await db.SaveChangesAsync(); var evaluator = new RecoveryAlertEvaluator(db,
            Options.Create(new RecoveryObservabilityOptions { FireAfterObservations = 1 }), new FixedTime(Now));
        await evaluator.EvaluateClusterAsync(cluster.Id, default);
        Assert.DoesNotContain(db.Alerts, x => x.Fingerprint == "recovery-evidence-lost");

        db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint
        {
            ClusterId = cluster.Id,
            BackupRunId = Guid.NewGuid(),
            MandatoryGroupCount = 3,
            CoveredGroupCount = 3,
            ValidatedAt = Now.AddHours(-1),
            ManifestHmac = new string('b', 64),
            Restorability = BackupRestorability.Invalid,
            ReconciliationDegraded = true,
            ReconciliationReason = "DependencyLost",
            LastReconciledAt = Now
        });
        await db.SaveChangesAsync(); await evaluator.EvaluateClusterAsync(cluster.Id, default);
        Assert.Equal(AlertState.Open, (await db.Alerts.SingleAsync(x => x.Fingerprint == "recovery-evidence-lost")).State);
    }

    [Fact]
    public async Task AlertEvaluator_PhysicalFullCoverageRequiresEveryMandatoryGroup()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        var policy = new ClusterBackupPolicy { ClusterId = cluster.Id, IsEnabled = true, Engine = BackupEngine.PhysicalPitr };
        var run = new BackupRun
        {
            ClusterId = cluster.Id,
            Engine = BackupEngine.PhysicalPitr,
            PolicySnapshotJson = "{}",
            CreatedAt = Now.AddMinutes(-2),
            CompletedAt = Now.AddMinutes(-1),
            Status = BackupRunStatus.Succeeded
        };
        run.Nodes.Add(new BackupRunNode { CitusGroupId = 0 }); run.Nodes.Add(new BackupRunNode { CitusGroupId = 1 });
        db.ClusterBackupPolicies.Add(policy); db.BackupRuns.Add(run);
        db.NodeBackupSets.Add(new NodeBackupSet
        {
            ClusterId = cluster.Id,
            CitusGroupId = 0,
            Type = PhysicalBackupType.Full,
            IsCurrentlyAvailable = true,
            StartedAt = Now.AddHours(-2),
            CompletedAt = Now.AddHours(-1)
        });
        await db.SaveChangesAsync();
        await new RecoveryAlertEvaluator(db, Options.Create(new RecoveryObservabilityOptions { FireAfterObservations = 1 }), new FixedTime(Now)).EvaluateClusterAsync(cluster.Id, default);
        Assert.Equal(AlertState.Open, (await db.Alerts.SingleAsync(x => x.Fingerprint == "base-backup-stale")).State);
    }

    [Fact]
    public async Task AlertEvaluator_LatestRepairedRestoreResolvesOldFailure()
    {
        await using var db = Db(); var cluster = Cluster(); db.Clusters.Add(cluster);
        var backup = new BackupRun { ClusterId = cluster.Id, PolicySnapshotJson = "{}" }; db.BackupRuns.Add(backup);
        db.RestoreRuns.Add(new RestoreRun
        {
            BackupRun = backup,
            SourceClusterId = cluster.Id,
            RequestedBy = Guid.NewGuid(),
            Status = RestoreRunStatus.RecoveryRequired,
            CompletedAt = Now.AddHours(-2)
        });
        db.RestoreRuns.Add(new RestoreRun
        {
            BackupRun = backup,
            SourceClusterId = cluster.Id,
            RequestedBy = Guid.NewGuid(),
            Status = RestoreRunStatus.Succeeded,
            CompletedAt = Now.AddHours(-1)
        });
        db.Alerts.Add(new AlertRecord
        {
            ClusterId = cluster.Id,
            Fingerprint = "restore-target-failed",
            EvidenceCode = "RestoreTargetFailed",
            Title = "safe",
            Detail = "safe",
            Severity = AlertSeverity.Critical,
            State = AlertState.Open
        });
        await db.SaveChangesAsync();
        await new RecoveryAlertEvaluator(db, Options.Create(new RecoveryObservabilityOptions { ResolveAfterObservations = 1 }), new FixedTime(Now)).EvaluateClusterAsync(cluster.Id, default);
        Assert.Equal(AlertState.Resolved, (await db.Alerts.SingleAsync(x => x.Fingerprint == "restore-target-failed")).State);
    }

    [Theory]
    [InlineData("DiscoverPhysicalTopology", BackupPhaseCode.Discovering)]
    [InlineData("WaitingForWalArchive", BackupPhaseCode.WaitingForWalArchive)]
    [InlineData("legacy-unmapped", BackupPhaseCode.Unknown)]
    public void StructuredPhaseMapper_IsVersionedAndBackwardSafe(string stored, BackupPhaseCode expected)
    {
        Assert.Equal(1, RecoveryPhaseCodes.SchemaVersion);
        Assert.Equal(expected, RecoveryPhaseCodes.Backup(stored));
    }

    private static RecoveryMetricObservation NodeFact(Guid clusterId, int group, string type, string key) => new()
    {
        SourceKey = key,
        SourceId = Guid.NewGuid(),
        Kind = RecoveryMetricObservationKind.NodeBackup,
        ClusterId = clusterId,
        Engine = BackupEngine.PhysicalPitr,
        Operation = BackupOperationKind.PhysicalBaseBackupRefresh,
        Status = NodeOperationStatus.Succeeded.ToString(),
        CitusGroupId = group,
        BackupType = type,
        Bytes = 1000 + group,
        DurationSeconds = 60,
        OccurredAt = Now.AddMinutes(-2)
    };
    private static BackupRun TerminalRun(Guid clusterId, string marker) => new()
    {
        ClusterId = clusterId,
        PolicySnapshotJson = "{\"marker\":\"" + marker + "\"}",
        Status = BackupRunStatus.Succeeded,
        CreatedAt = Now.AddMinutes(-2),
        StartedAt = Now.AddMinutes(-2),
        CompletedAt = Now.AddMinutes(-1)
    };
    private static RestoreRun TerminalRestore(BackupRun backup, Guid clusterId) => new()
    {
        BackupRun = backup,
        SourceClusterId = clusterId,
        RequestedBy = Guid.NewGuid(),
        Status = RestoreRunStatus.Succeeded,
        StartedAt = Now.AddMinutes(-2),
        CompletedAt = Now.AddMinutes(-1)
    };
    private static async Task ReconcileConcurrently(string database, Guid first, Guid second)
    {
        await using var one = Db(database); await using var two = Db(database);
        await Task.WhenAll(new RecoveryMetricsLedger(one).ReconcileClusterAsync(first, default),
            new RecoveryMetricsLedger(two).ReconcileClusterAsync(second, default));
    }
    private static string WalJson(long nodeId, DateTimeOffset coveredAt) =>
        "{\"coverageProven\":true,\"backupRunNodeId\":" + nodeId + ",\"coveredAt\":\"" + coveredAt.ToString("O") + "\"}";
    private static int Count(string value, string fragment) => value.Split(fragment, StringSplitOptions.None).Length - 1;
    private static ControlDbContext Db(string? name = null) => new(new DbContextOptionsBuilder<ControlDbContext>()
        .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString()).Options);
    private static ClusterProfile Cluster() => new() { Name = "secret-name", Host = "private-db.internal", Database = "payroll", Username = "admin" };
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
