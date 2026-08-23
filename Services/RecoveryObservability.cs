using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services;

public sealed class RecoveryObservabilityOptions
{
    public const string SectionName = "Monitoring:Recovery";
    public bool Enabled { get; init; } = true;
    public int PollSeconds { get; init; } = 60;
    public int RpoMinutes { get; init; } = 60;
    public int AgentOfflineMinutes { get; init; } = 5;
    public int SnapshotBlockSeconds { get; init; } = 60;
    public int BaseBackupMaxAgeHours { get; init; } = 24;
    public int RestoreDrillMaxAgeDays { get; init; } = 30;
    public int FireAfterObservations { get; init; } = 2;
    public int ResolveAfterObservations { get; init; } = 2;
    public int MaximumClustersPerSweep { get; init; } = 100;
}

public enum RecoveryMetricType { Counter, Gauge, Histogram }
public sealed record RecoveryMetric(string Name, RecoveryMetricType Type, double Value,
    IReadOnlyDictionary<string, string> Labels, string Suffix = "");

public interface IRecoveryMetricsSnapshotCollector
{
    Task<IReadOnlyList<RecoveryMetric>> CollectAsync(CancellationToken ct);
}

public interface IRecoveryMetricsLedger
{
    Task ReconcileClusterAsync(Guid clusterId, CancellationToken ct);
    Task FlushBackupRunAsync(Guid backupRunId, CancellationToken ct);
    Task FlushClusterAsync(Guid clusterId, CancellationToken ct);
}

/// <summary>Copies terminal workflow facts to an append-only ledger. SourceKey makes retries harmless.</summary>
public sealed class RecoveryMetricsLedger(ControlDbContext db) : IRecoveryMetricsLedger
{
    internal const int BatchSize = 100;
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();
    public async Task ReconcileClusterAsync(Guid clusterId, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd(clusterId, _ => new(1, 1)); await gate.WaitAsync(ct);
        try
        {
            var ids = await UnobservedBackupIds(clusterId, BatchSize, ct);
            await ObserveBackupRunsAsync(ids, ct); await ObserveRestoresAsync(clusterId, ct); await ObserveWalAsync(clusterId, ct);
            await db.SaveChangesAsync(ct); await ApplyPendingAsync(clusterId, ct);
        }
        finally { gate.Release(); }
    }

    public async Task FlushBackupRunAsync(Guid backupRunId, CancellationToken ct)
    {
        var clusterId = await db.BackupRuns.Where(x => x.Id == backupRunId).Select(x => (Guid?)x.ClusterId).SingleOrDefaultAsync(ct);
        if (clusterId is null) return;
        var gate = Gates.GetOrAdd(clusterId.Value, _ => new(1, 1)); await gate.WaitAsync(ct);
        try
        {
            await ObserveBackupRunsAsync([backupRunId], ct); await ObserveRestoresAsync(clusterId.Value, ct, backupRunId);
            await db.SaveChangesAsync(ct); await ApplyPendingAsync(clusterId.Value, ct);
        }
        finally { gate.Release(); }
    }

    public async Task FlushClusterAsync(Guid clusterId, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd(clusterId, _ => new(1, 1)); await gate.WaitAsync(ct);
        try
        {
            while (true)
            {
                var ids = await UnobservedBackupIds(clusterId, BatchSize, ct);
                if (ids.Count == 0) break;
                await ObserveBackupRunsAsync(ids, ct); await db.SaveChangesAsync(ct); await ApplyPendingAsync(clusterId, ct);
            }
            while (await ObserveRestoresAsync(clusterId, ct)) { await db.SaveChangesAsync(ct); await ApplyPendingAsync(clusterId, ct); }
            while (await ApplyPendingAsync(clusterId, ct)) { }
        }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<Guid>> UnobservedBackupIds(Guid clusterId, int take, CancellationToken ct) =>
        await db.BackupRuns.AsNoTracking().Where(x => x.ClusterId == clusterId && x.CompletedAt != null &&
                !db.RecoveryMetricObservations.Any(o => o.Kind == RecoveryMetricObservationKind.BackupRun && o.SourceId == x.Id))
            .OrderBy(x => x.CompletedAt).Select(x => x.Id).Take(take).ToListAsync(ct);

    private async Task ObserveBackupRunsAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var runs = await db.BackupRuns.AsNoTracking().Where(x => ids.Contains(x.Id) && x.CompletedAt != null).ToListAsync(ct);
        var nodes = await db.BackupRunNodes.AsNoTracking().Where(x => ids.Contains(x.BackupRunId) && x.CompletedAt != null).ToListAsync(ct);
        var providerIds = nodes.Where(x => x.ProviderBackupSetId != null).Select(x => x.ProviderBackupSetId!).Distinct().ToList();
        var actualTypes = await db.NodeBackupSets.AsNoTracking().Where(x => providerIds.Contains(x.ProviderBackupSetId))
            .Select(x => new { x.ClusterId, x.CitusGroupId, x.ProviderBackupSetId, x.Type, x.RepositorySizeBytes }).ToListAsync(ct);
        var known = (await db.RecoveryMetricObservations.Where(x => ids.Contains(x.SourceId)).Select(x => x.SourceKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        known.UnionWith(db.RecoveryMetricObservations.Local.Select(x => x.SourceKey));
        foreach (var run in runs.Where(x => Terminal(x.Status)))
        {
            var runKey = $"backup:{run.Id:N}";
            if (known.Add(runKey)) db.RecoveryMetricObservations.Add(new RecoveryMetricObservation
            {
                SourceKey = runKey,
                SourceId = run.Id,
                Kind = RecoveryMetricObservationKind.BackupRun,
                ClusterId = run.ClusterId,
                Engine = run.Engine,
                Operation = run.OperationKind,
                Status = run.Status.ToString(),
                DurationSeconds = Duration(run.StartedAt, run.CompletedAt),
                OccurredAt = run.CompletedAt!.Value
            });
            foreach (var node in nodes.Where(x => x.BackupRunId == run.Id && Terminal(x.Status)))
            {
                var key = $"node:{run.Id:N}:{node.Id}"; if (!known.Add(key)) continue;
                var physical = actualTypes.SingleOrDefault(x => x.ClusterId == run.ClusterId && x.CitusGroupId == node.CitusGroupId && x.ProviderBackupSetId == node.ProviderBackupSetId);
                var type = run.Engine switch { BackupEngine.LogicalPortable or BackupEngine.CoordinatedSnapshot => run.OperationKind.ToString(), BackupEngine.PhysicalPitr => physical?.Type.ToString(), _ => null };
                if (type is null) continue;
                db.RecoveryMetricObservations.Add(new RecoveryMetricObservation
                {
                    SourceKey = key,
                    SourceId = run.Id,
                    SourceNodeId = node.Id,
                    Kind = RecoveryMetricObservationKind.NodeBackup,
                    ClusterId = run.ClusterId,
                    Engine = run.Engine,
                    Operation = run.OperationKind,
                    Status = node.Status.ToString(),
                    CitusGroupId = node.CitusGroupId,
                    BackupType = type,
                    DurationSeconds = Duration(node.StartedAt, node.CompletedAt),
                    Bytes = Math.Max(0, run.Engine == BackupEngine.PhysicalPitr ? physical?.RepositorySizeBytes ?? node.ProcessedBytes : node.ProcessedBytes),
                    OccurredAt = node.CompletedAt!.Value
                });
            }
        }
    }

    private async Task<bool> ObserveRestoresAsync(Guid clusterId, CancellationToken ct, Guid? backupRunId = null)
    {
        var query = db.RestoreRuns.AsNoTracking().Where(x => x.SourceClusterId == clusterId && x.CompletedAt != null);
        if (backupRunId.HasValue) query = query.Where(x => x.BackupRunId == backupRunId);
        var rows = await query.Where(x => !db.RecoveryMetricObservations.Any(o => o.Kind == RecoveryMetricObservationKind.RestoreRun && o.SourceId == x.Id))
            .OrderBy(x => x.CompletedAt).Take(BatchSize).ToListAsync(ct);
        foreach (var row in rows.Where(x => Terminal(x.Status)))
        {
            db.RecoveryMetricObservations.Add(new RecoveryMetricObservation
            {
                SourceKey = $"restore:{row.Id:N}",
                SourceId = row.Id,
                Kind = RecoveryMetricObservationKind.RestoreRun,
                ClusterId = clusterId,
                Engine = row.Engine,
                Operation = default,
                Status = row.Status.ToString(),
                DurationSeconds = Duration(row.StartedAt, row.CompletedAt),
                OccurredAt = row.CompletedAt!.Value
            });
        }
        return rows.Count == BatchSize;
    }

    private async Task ObserveWalAsync(Guid clusterId, CancellationToken ct)
    {
        var jobs = await (from job in db.BackupAgentJobs.AsNoTracking()
                          join node in db.BackupRunNodes.AsNoTracking() on job.BackupRunNodeId equals (long?)node.Id
                          where node.BackupRun!.ClusterId == clusterId && job.Operation == BackupAgentOperation.CaptureWalCoverageProbe &&
                                job.Status == NodeOperationStatus.Succeeded && job.ResultJson != null &&
                                !db.RecoveryMetricObservations.Any(o => o.Kind == RecoveryMetricObservationKind.WalCoverage && o.SourceId == job.Id)
                          orderby job.IssuedAt, job.Id
                          select new { job.Id, job.IssuedAt, job.ResultJson, NodeId = node.Id, node.CitusGroupId })
            .Take(BatchSize * 5).ToListAsync(ct);
        foreach (var item in jobs)
        {
            if (!TryWal(item.ResultJson!, out var resultNodeId, out var coveredAt) || resultNodeId != item.NodeId || coveredAt < item.IssuedAt) continue;
            db.RecoveryMetricObservations.Add(new RecoveryMetricObservation
            {
                SourceKey = $"wal:{item.Id:N}",
                SourceId = item.Id,
                SourceNodeId = item.NodeId,
                Kind = RecoveryMetricObservationKind.WalCoverage,
                ClusterId = clusterId,
                Engine = BackupEngine.PhysicalPitr,
                Operation = BackupOperationKind.ClusterRecoveryPoint,
                Status = "Covered",
                CitusGroupId = item.CitusGroupId,
                DurationSeconds = (coveredAt - item.IssuedAt).TotalSeconds,
                OccurredAt = coveredAt
            });
        }
    }

    private async Task<bool> ApplyPendingAsync(Guid clusterId, CancellationToken ct)
    {
        var facts = await db.RecoveryMetricObservations.Where(x => x.ClusterId == clusterId && !x.AppliedToAggregates)
            .OrderBy(x => x.Id).Take(BatchSize * 5).ToListAsync(ct);
        if (facts.Count == 0) return false;
        var plans = facts.SelectMany(Plans).ToList();
        var keys = plans.Select(x => x.SeriesKey).Distinct(StringComparer.Ordinal).ToList();
        var aggregates = (await db.RecoveryMetricAggregates.Where(x => x.ComponentClusterId == clusterId && keys.Contains(x.SeriesKey)).ToListAsync(ct))
            .ToDictionary(x => x.SeriesKey, StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            if (!aggregates.TryGetValue(plan.SeriesKey, out var row))
            {
                row = new RecoveryMetricAggregate
                {
                    SeriesKey = plan.SeriesKey,
                    ComponentClusterId = plan.ClusterId,
                    Name = plan.Name,
                    Type = plan.Type,
                    Suffix = plan.Suffix,
                    LabelsJson = plan.LabelsJson
                };
                aggregates[plan.SeriesKey] = row; db.RecoveryMetricAggregates.Add(row);
            }
            if (plan.Latest) { if (plan.At >= row.UpdatedAt) { row.Value = Math.Max(0, plan.Value); row.UpdatedAt = plan.At; } }
            else { row.Value += Math.Max(0, plan.Value); if (plan.At > row.UpdatedAt) row.UpdatedAt = plan.At; }
        }
        foreach (var fact in facts) fact.AppliedToAggregates = true;
        await db.SaveChangesAsync(ct);
        return facts.Count == BatchSize * 5;
    }

    private static IEnumerable<AggregatePlan> Plans(RecoveryMetricObservation fact)
    {
        if (fact.Kind == RecoveryMetricObservationKind.BackupRun)
        {
            yield return Plan(fact.ClusterId, "citus_manager_backup_runs_total", RecoveryMetricTypeCode.Counter, "", 1, fact.OccurredAt, false,
                ("engine", fact.Engine.ToString()), ("status", fact.Status));
            if (fact.DurationSeconds.HasValue) foreach (var plan in HistogramPlans(fact.ClusterId, "citus_manager_backup_run_duration_seconds", fact.DurationSeconds.Value,
                fact.OccurredAt, ("engine", fact.Engine.ToString()), ("operation", fact.Operation.ToString()))) yield return plan;
        }
        else if (fact.Kind == RecoveryMetricObservationKind.NodeBackup)
        {
            var labels = new[] { ("cluster", Id(fact.ClusterId)), ("group", Group(fact.CitusGroupId!.Value)), ("type", fact.BackupType!), ("status", fact.Status) };
            if (fact.DurationSeconds.HasValue) foreach (var plan in HistogramPlans(fact.ClusterId, "citus_manager_node_backup_duration_seconds", fact.DurationSeconds.Value, fact.OccurredAt, labels)) yield return plan;
            if (fact.Status == NodeOperationStatus.Succeeded.ToString())
            {
                yield return Plan(fact.ClusterId, "citus_manager_node_backup_bytes_total", RecoveryMetricTypeCode.Counter, "", fact.Bytes, fact.OccurredAt, false,
                    ("cluster", Id(fact.ClusterId)), ("group", Group(fact.CitusGroupId.Value)));
                if (fact.DurationSeconds > 0) yield return Plan(fact.ClusterId, "citus_manager_node_backup_throughput_bytes_per_second", RecoveryMetricTypeCode.Gauge, "",
                    fact.Bytes / fact.DurationSeconds.Value, fact.OccurredAt, true, ("cluster", Id(fact.ClusterId)), ("group", Group(fact.CitusGroupId.Value)));
            }
        }
        else if (fact.Kind == RecoveryMetricObservationKind.RestoreRun && fact.DurationSeconds.HasValue)
            foreach (var plan in HistogramPlans(fact.ClusterId, "citus_manager_restore_duration_seconds", fact.DurationSeconds.Value, fact.OccurredAt,
                ("engine", fact.Engine.ToString()), ("status", fact.Status))) yield return plan;
        else if (fact.Kind == RecoveryMetricObservationKind.WalCoverage && fact.DurationSeconds.HasValue)
            yield return Plan(fact.ClusterId, "citus_manager_wal_archive_lag_seconds", RecoveryMetricTypeCode.Gauge, "", fact.DurationSeconds.Value,
                fact.OccurredAt, true, ("cluster", Id(fact.ClusterId)), ("group", Group(fact.CitusGroupId!.Value)));
    }

    private static IEnumerable<AggregatePlan> HistogramPlans(Guid clusterId, string name, double value, DateTimeOffset at,
        params (string Key, string Value)[] labels)
    {
        foreach (var bucket in HistogramBuckets) yield return Plan(clusterId, name, RecoveryMetricTypeCode.Histogram, "_bucket", value <= bucket ? 1 : 0, at, false,
            labels.Append(("le", bucket.ToString("R", CultureInfo.InvariantCulture))).ToArray());
        yield return Plan(clusterId, name, RecoveryMetricTypeCode.Histogram, "_bucket", 1, at, false, labels.Append(("le", "+Inf")).ToArray());
        yield return Plan(clusterId, name, RecoveryMetricTypeCode.Histogram, "_sum", value, at, false, labels);
        yield return Plan(clusterId, name, RecoveryMetricTypeCode.Histogram, "_count", 1, at, false, labels);
    }

    private static AggregatePlan Plan(Guid clusterId, string name, RecoveryMetricTypeCode type, string suffix,
        double value, DateTimeOffset at, bool latest, params (string Key, string Value)[] labels)
    {
        var ordered = labels.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var json = JsonSerializer.Serialize(ordered.ToDictionary(x => x.Key, x => x.Value));
        var external = name + suffix + "|" + string.Join('|', ordered.Select(x => x.Key + "=" + x.Value));
        return new(clusterId, clusterId.ToString("N") + "|" + external, name, type, suffix, json, value, at, latest);
    }

    private sealed record AggregatePlan(Guid ClusterId, string SeriesKey, string Name, RecoveryMetricTypeCode Type,
        string Suffix, string LabelsJson, double Value, DateTimeOffset At, bool Latest);

    private static readonly double[] HistogramBuckets = [1, 5, 10, 30, 60, 300, 900, 3600, 21600, 86400];

    private static bool TryWal(string json, out long nodeId, out DateTimeOffset coveredAt)
    {
        nodeId = 0; coveredAt = default;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.TryGetProperty("coverageProven", out var proven) && proven.GetBoolean() &&
                   root.TryGetProperty("backupRunNodeId", out var node) && node.TryGetInt64(out nodeId) && nodeId > 0 &&
                   root.TryGetProperty("coveredAt", out var covered) && covered.TryGetDateTimeOffset(out coveredAt);
        }
        catch (JsonException) { return false; }
    }
    private static double? Duration(DateTimeOffset? start, DateTimeOffset? end) => start.HasValue && end.HasValue ? Math.Max(0, (end.Value - start.Value).TotalSeconds) : null;
    private static string Id(Guid value) => value.ToString("N");
    private static string Group(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool Terminal(BackupRunStatus value) => value is BackupRunStatus.Succeeded or BackupRunStatus.PartialSucceeded or BackupRunStatus.Failed or BackupRunStatus.Cancelled;
    private static bool Terminal(NodeOperationStatus value) => value is NodeOperationStatus.Succeeded or NodeOperationStatus.Failed or NodeOperationStatus.Cancelled or NodeOperationStatus.Orphaned;
    private static bool Terminal(RestoreRunStatus value) => value is RestoreRunStatus.Succeeded or RestoreRunStatus.Failed or RestoreRunStatus.RecoveryRequired or RestoreRunStatus.Cancelled or RestoreRunStatus.RecoveryResolved;
}

/// <summary>Control DB only. Counters/histograms read append-only facts; scrape never mutates or probes providers.</summary>
public sealed class RecoveryMetricsSnapshotCollector(ControlDbContext db, TimeProvider clock) : IRecoveryMetricsSnapshotCollector
{
    public async Task<IReadOnlyList<RecoveryMetric>> CollectAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var stored = await db.RecoveryMetricAggregates.AsNoTracking().OrderBy(x => x.Id).Take(50_001).ToListAsync(ct);
        if (stored.Count > 50_000) throw new InvalidOperationException("Recovery metric aggregate cardinality exceeds the safe scrape bound.");
        var points = await db.ClusterRecoveryPoints.AsNoTracking()
            .Where(x => x.Restorability == BackupRestorability.RecoverySetValidated || x.Restorability == BackupRestorability.RestoreDrillPassed)
            .GroupBy(x => x.ClusterId).Select(x => x.OrderByDescending(y => y.CreatedAt).Select(y => new
            { y.ClusterId, y.CreatedAt, y.CoveredGroupCount, y.MandatoryGroupCount }).First()).ToListAsync(ct);
        var agents = await db.BackupAgentRegistrations.AsNoTracking().Where(x => !x.IsRevoked)
            .Select(x => new { x.Id, x.LastHeartbeatAt }).ToListAsync(ct);
        var blocks = await db.SnapshotBlockOperations.AsNoTracking().GroupBy(x => x.ClusterId)
            .Select(x => x.OrderByDescending(y => y.StartedAt).Select(y => new
            { y.ClusterId, y.Phase, y.BlockStartTime, y.StartedAt, y.CompletedAt }).First()).ToListAsync(ct);
        var recentRestoreIds = await db.RestoreRuns.AsNoTracking().OrderByDescending(x => x.CreatedAt).Select(x => x.Id).Take(500).ToListAsync(ct);
        var restoreNodes = await db.RestoreRunNodes.AsNoTracking().Where(x => recentRestoreIds.Contains(x.RestoreRunId)).Select(x => new
        { x.RestoreRunId, x.RecoveryTargetReached }).ToListAsync(ct);
        var drills = await db.RestoreDrillRuns.AsNoTracking().Where(x => x.Status == RestoreDrillStatus.Succeeded)
            .GroupBy(x => x.SourceClusterId).Select(x => new { SourceClusterId = x.Key, CompletedAt = x.Max(y => y.CompletedAt) }).ToListAsync(ct);

        var result = stored.GroupBy(x => new { x.Name, x.Type, x.Suffix, x.LabelsJson }).Select(group =>
            new RecoveryMetric(group.Key.Name, group.Key.Type switch
            { RecoveryMetricTypeCode.Counter => RecoveryMetricType.Counter, RecoveryMetricTypeCode.Histogram => RecoveryMetricType.Histogram, _ => RecoveryMetricType.Gauge },
                group.Key.Type == RecoveryMetricTypeCode.Gauge ? group.OrderByDescending(x => x.UpdatedAt).First().Value : group.Sum(x => x.Value),
                JsonSerializer.Deserialize<Dictionary<string, string>>(group.Key.LabelsJson) ?? [], group.Key.Suffix)).ToList();

        foreach (var group in points.GroupBy(x => x.ClusterId))
        {
            var point = group.OrderByDescending(x => x.CreatedAt).FirstOrDefault();
            if (point is null) continue;
            Add(result, "citus_manager_recovery_point_age_seconds", RecoveryMetricType.Gauge, Age(now, point.CreatedAt), ("cluster", Id(group.Key)));
            Add(result, "citus_manager_recovery_point_covered_groups", RecoveryMetricType.Gauge, point.CoveredGroupCount, ("cluster", Id(group.Key)));
            Add(result, "citus_manager_recovery_point_required_groups", RecoveryMetricType.Gauge, point.MandatoryGroupCount, ("cluster", Id(group.Key)));
        }
        foreach (var agent in agents.Where(x => x.LastHeartbeatAt.HasValue))
            Add(result, "citus_manager_agent_heartbeat_age_seconds", RecoveryMetricType.Gauge,
                Age(now, agent.LastHeartbeatAt!.Value), ("agent", Id(agent.Id)));
        foreach (var group in blocks.GroupBy(x => x.ClusterId))
        {
            var current = group.OrderByDescending(x => x.StartedAt).First();
            var origin = current.BlockStartTime ?? current.StartedAt;
            var end = current.CompletedAt ?? now;
            Add(result, "citus_manager_snapshot_block_duration_seconds", RecoveryMetricType.Gauge, Seconds(origin, end), ("cluster", Id(group.Key)));
            foreach (var state in Enum.GetValues<SnapshotBlockPhase>())
                Add(result, "citus_manager_snapshot_block_state", RecoveryMetricType.Gauge, current.Phase == state ? 1 : 0,
                    ("cluster", Id(group.Key)), ("state", state.ToString()));
        }
        foreach (var group in restoreNodes.GroupBy(x => x.RestoreRunId))
            Add(result, "citus_manager_restore_nodes_at_target", RecoveryMetricType.Gauge, group.Count(x => x.RecoveryTargetReached), ("run", Id(group.Key)));
        foreach (var group in drills.GroupBy(x => x.SourceClusterId))
        {
            var completed = group.Where(x => x.CompletedAt.HasValue).Max(x => x.CompletedAt);
            if (completed.HasValue) Add(result, "citus_manager_restore_drill_age_seconds", RecoveryMetricType.Gauge,
                Age(now, completed.Value), ("cluster", Id(group.Key)));
        }
        return result;
    }

    private static void Add(List<RecoveryMetric> target, string name, RecoveryMetricType type, double value,
        params (string Key, string Value)[] labels) => target.Add(new(name, type, Math.Max(0, value), labels.ToDictionary(x => x.Key, x => x.Value)));
    private static double Seconds(DateTimeOffset start, DateTimeOffset end) => Math.Max(0, (end - start).TotalSeconds);
    private static double Age(DateTimeOffset now, DateTimeOffset value) => Math.Max(0, (now - value).TotalSeconds);
    private static string Id(Guid value) => value.ToString("N");
    private static string Group(int value) => value.ToString(CultureInfo.InvariantCulture);
}

public static class PrometheusTextFormatter
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";
    public static string Format(IEnumerable<RecoveryMetric> metrics)
    {
        var ordered = metrics.OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Suffix, StringComparer.Ordinal)
            .ThenBy(x => Labels(x.Labels), StringComparer.Ordinal);
        var builder = new StringBuilder(); string? prior = null; var series = new HashSet<string>(StringComparer.Ordinal);
        foreach (var metric in ordered)
        {
            if (metric.Name != prior)
            {
                builder.Append("# HELP ").Append(metric.Name).Append(" Citus Manager recovery metric ").Append(metric.Name).Append(".\n");
                builder.Append("# TYPE ").Append(metric.Name).Append(' ').Append(metric.Type switch { RecoveryMetricType.Counter => "counter", RecoveryMetricType.Histogram => "histogram", _ => "gauge" }).Append('\n'); prior = metric.Name;
            }
            var labels = Labels(metric.Labels); var key = metric.Name + metric.Suffix + "{" + labels + "}";
            if (!series.Add(key)) throw new InvalidOperationException("Duplicate Prometheus series.");
            builder.Append(metric.Name).Append(metric.Suffix); if (labels.Length > 0) builder.Append('{').Append(labels).Append('}');
            builder.Append(' ').Append(metric.Value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }
        return builder.ToString();
    }
    private static string Labels(IReadOnlyDictionary<string, string> labels) => string.Join(',', labels.OrderBy(x => x.Key, StringComparer.Ordinal)
        .Select(x => $"{x.Key}=\"{Escape(x.Value)}\""));
    internal static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

internal static class RecoveryClusterSweep
{
    public static async Task<IReadOnlyList<Guid>> NextAsync(ControlDbContext db, string key, bool enabledOnly, int limit,
        TimeProvider clock, CancellationToken ct)
    {
        var cursor = await db.RecoverySweepCursors.SingleOrDefaultAsync(x => x.Key == key, ct);
        if (cursor is null) { cursor = new RecoverySweepCursor { Key = key }; db.RecoverySweepCursors.Add(cursor); }
        var query = db.Clusters.AsNoTracking().Where(x => !enabledOnly || x.IsEnabled);
        var count = await query.CountAsync(ct); var offset = count == 0 ? 0 : cursor.Offset % count;
        var ids = await query.OrderBy(x => x.Id).Select(x => x.Id).Skip(offset).Take(limit).ToListAsync(ct);
        if (ids.Count < Math.Min(limit, count)) ids.AddRange(await query.OrderBy(x => x.Id).Select(x => x.Id)
            .Take(Math.Min(limit, count) - ids.Count).ToListAsync(ct));
        if (ids.Count > 0) { cursor.LastClusterId = ids[^1]; cursor.Offset = (offset + ids.Count) % count; }
        cursor.UpdatedAt = clock.GetUtcNow(); cursor.Version++;
        await db.SaveChangesAsync(ct); return ids;
    }
}

public sealed class RecoveryMetricsLedgerWorker(IServiceScopeFactory scopes, IControlPlaneLeaseProvider leases,
    IOptions<RecoveryObservabilityOptions> configured, TimeProvider clock, ILogger<RecoveryMetricsLedgerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configured.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(configured.Value.PollSeconds, 15, 3600)));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                var clusters = await RecoveryClusterSweep.NextAsync(db, "recovery-metrics", false,
                    Math.Clamp(configured.Value.MaximumClustersPerSweep, 1, 1000), clock, stoppingToken);
                foreach (var clusterId in clusters)
                {
                    await using var lease = await leases.TryAcquireClusterAsync(clusterId, stoppingToken);
                    if (lease is null) continue;
                    using var item = scopes.CreateScope();
                    await item.ServiceProvider.GetRequiredService<IRecoveryMetricsLedger>().ReconcileClusterAsync(clusterId, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError("Recovery metric ledger cycle failed ({ErrorType}).", exception.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed record AlertEvidence(string Fingerprint, string Title, string Detail, AlertSeverity Severity, bool? Active, string Code);

public interface IRecoveryAlertEvaluator { Task EvaluateClusterAsync(Guid clusterId, CancellationToken ct); }

public sealed class RecoveryAlertEvaluator(ControlDbContext db, IOptions<RecoveryObservabilityOptions> configured, TimeProvider clock) : IRecoveryAlertEvaluator
{
    public async Task EvaluateClusterAsync(Guid clusterId, CancellationToken ct)
    {
        var o = configured.Value; var now = clock.GetUtcNow(); var evidence = new List<AlertEvidence>();
        var current = (await db.Alerts.Where(x => x.ClusterId == clusterId && x.State != AlertState.Resolved).ToListAsync(ct))
            .ToDictionary(x => x.Fingerprint, StringComparer.Ordinal);
        var policies = await db.ClusterBackupPolicies.AsNoTracking().Where(x => x.ClusterId == clusterId && x.IsEnabled).ToListAsync(ct);
        var policy = policies.FirstOrDefault(x => x.SubjectKind == BackupSubjectKind.Coordinator) ?? policies.FirstOrDefault();
        var points = await db.ClusterRecoveryPoints.AsNoTracking().Where(x => x.ClusterId == clusterId).ToListAsync(ct);
        var runs = await db.BackupRuns.AsNoTracking().Where(x => x.ClusterId == clusterId).Select(x => new
        { x.Id, x.Engine, x.Status, x.Restorability, x.RecoverySetComplete, x.CreatedAt, x.CompletedAt }).ToListAsync(ct);
        var latestValid = points.Where(x => x.Restorability is BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed).OrderByDescending(x => x.CreatedAt).FirstOrDefault();
        DateTimeOffset? latestRecovery = policy?.Engine switch
        {
            BackupEngine.PhysicalPitr => latestValid?.CreatedAt,
            BackupEngine.CoordinatedSnapshot => runs.Where(x => x.Engine == BackupEngine.CoordinatedSnapshot && x.Status == BackupRunStatus.Succeeded && x.RecoverySetComplete &&
                x.Restorability is BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed).Max(x => (DateTimeOffset?)x.CompletedAt),
            BackupEngine.LogicalPortable => runs.Where(x => x.Engine == BackupEngine.LogicalPortable && x.Status == BackupRunStatus.Succeeded &&
                x.Restorability is BackupRestorability.ArtifactValidated or BackupRestorability.RecoverySetValidated or BackupRestorability.RestoreDrillPassed).Max(x => (DateTimeOffset?)x.CompletedAt),
            _ => null
        };
        evidence.Add(E("recovery-rpo", "No valid recovery point within RPO", "No validated recovery evidence is within policy.", AlertSeverity.Critical,
            policy is not null && (latestRecovery is null || now - latestRecovery > TimeSpan.FromMinutes(o.RpoMinutes)), "RpoExceeded"));
        var block = await db.SnapshotBlockOperations.AsNoTracking().Where(x => x.ClusterId == clusterId).OrderByDescending(x => x.StartedAt).FirstOrDefaultAsync(ct);
        evidence.Add(E("snapshot-block-overdue", "Snapshot block exceeded safety threshold", "A durable cluster-change block remains active beyond policy.", AlertSeverity.Critical,
            block is not null && block.Phase != SnapshotBlockPhase.Inactive && now - (block.BlockStartTime ?? block.StartedAt) > TimeSpan.FromSeconds(o.SnapshotBlockSeconds), "SnapshotBlockOverdue"));
        static bool PlannedRetention(ClusterRecoveryPoint x) => x.Restorability == BackupRestorability.Expired ||
            (x.ReconciliationReason ?? "").Contains("RetentionMutationInProgress", StringComparison.Ordinal) ||
            (x.ReconciliationReason ?? "").Contains("RetentionExpired", StringComparison.Ordinal);
        var previouslyComplete = points.Where(x => !PlannedRetention(x) && x.ValidatedAt.HasValue && x.MandatoryGroupCount > 0 &&
            x.CoveredGroupCount == x.MandatoryGroupCount && !string.IsNullOrWhiteSpace(x.ManifestHmac)).ToList();
        var manifestInvalid = previouslyComplete.Any(x => x.Restorability == BackupRestorability.Invalid && (x.ReconciliationReason ?? "").Contains("Manifest", StringComparison.OrdinalIgnoreCase));
        var reconciliationKnown = points.Any(x => x.LastReconciledAt.HasValue);
        var degraded = previouslyComplete.Any(x => x.Restorability == BackupRestorability.Invalid || x.ReconciliationDegraded);
        evidence.Add(E("recovery-evidence-lost", "Recovery evidence is no longer complete", "A previously recorded recovery point is invalid or degraded.", AlertSeverity.Critical, degraded, "RecoveryEvidenceLost"));
        if (!degraded && !reconciliationKnown) evidence[^1] = evidence[^1] with { Active = null };
        var wal = await db.NodeBackupSetReconciliationObservations.AsNoTracking().Where(x => x.NodeBackupSet!.ClusterId == clusterId && x.NodeBackupSet.IsCurrentlyAvailable)
            .Select(x => new { x.NodeBackupSetId, x.NodeBackupSet!.CitusGroupId, x.ObservedAt, x.WalGapDetected }).ToListAsync(ct);
        var latestWal = wal.GroupBy(x => x.CitusGroupId).Select(x => x.OrderByDescending(y => y.ObservedAt).First()).ToList();
        evidence.Add(new("wal-archive-gap", "WAL archive gap detected", "Provider reconciliation reports a WAL coverage gap.", AlertSeverity.Critical, latestWal.Count == 0 ? null : latestWal.Any(x => x.WalGapDetected), "WalArchiveGap"));
        var latestRunId = runs.Where(x => policy is not null && x.Engine == policy.Engine).OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefault();
        var latestCompletedRunId = runs.Where(x => policy is not null && x.Engine == policy.Engine && x.CompletedAt != null)
            .OrderByDescending(x => x.CompletedAt).Select(x => (Guid?)x.Id).FirstOrDefault();
        var mandatoryAgents = latestRunId is null ? [] : await db.BackupRunNodes.AsNoTracking().Where(x => x.BackupRunId == latestRunId && x.AgentId != null).Select(x => x.AgentId!.Value).Distinct().ToListAsync(ct);
        var agentTimes = await db.BackupAgentRegistrations.AsNoTracking().Where(x => mandatoryAgents.Contains(x.Id)).Select(x => new { x.Id, x.LastHeartbeatAt, x.IsRevoked }).ToListAsync(ct);
        foreach (var agent in agentTimes)
            evidence.Add(E("mandatory-agent-offline:" + agent.Id.ToString("N"), "Mandatory backup agent offline", "A mandatory agent has no fresh heartbeat.", AlertSeverity.Critical,
                agent.IsRevoked || agent.LastHeartbeatAt is null || now - agent.LastHeartbeatAt > TimeSpan.FromMinutes(o.AgentOfflineMinutes), "MandatoryAgentOffline"));
        var restoreEvidence = await db.RestoreRuns.AsNoTracking().Where(x => x.SourceClusterId == clusterId && x.CompletedAt != null)
            .OrderByDescending(x => x.CompletedAt).Take(1).Select(x => new { x.Status, FailedNode = x.Nodes.Any(n => n.Status == NodeOperationStatus.Failed || (n.Status == NodeOperationStatus.Succeeded && !n.RecoveryTargetReached)) }).ToListAsync(ct);
        evidence.Add(new("restore-target-failed", "Restore target not reached", "A restore has durable target failure evidence.", AlertSeverity.Critical,
            restoreEvidence.Count == 0 ? null : restoreEvidence.Any(x => x.Status == RestoreRunStatus.RecoveryRequired || x.FailedNode), "RestoreTargetFailed"));
        evidence.Add(new("manifest-integrity", "Manifest integrity validation failed", "A manifest checksum or signature validation failed.", AlertSeverity.Critical,
            previouslyComplete.Count == 0 ? null : manifestInvalid, "ManifestIntegrity"));
        var lastDrill = await db.RestoreDrillRuns.AsNoTracking().Where(x => x.SourceClusterId == clusterId && x.Status == RestoreDrillStatus.Succeeded).MaxAsync(x => (DateTimeOffset?)x.CompletedAt, ct);
        evidence.Add(E("restore-drill-overdue", "Restore drill overdue", "No successful restore drill is within policy.", AlertSeverity.Warning,
            policy?.ScheduledRestoreDrillEnabled == true && (lastDrill is null || now - lastDrill > TimeSpan.FromDays(policy.RestoreDrillMaxAgeDays)), "RestoreDrillOverdue"));
        var availableSets = await db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == clusterId && x.IsCurrentlyAvailable && x.Type == PhysicalBackupType.Full)
            .Select(x => new { x.CitusGroupId, x.CompletedAt }).ToListAsync(ct);
        var mandatoryGroups = latestCompletedRunId is null ? [] : await db.BackupRunNodes.AsNoTracking().Where(x => x.BackupRunId == latestCompletedRunId)
            .Select(x => x.CitusGroupId).Distinct().ToListAsync(ct);
        var latestSetByGroup = availableSets.GroupBy(x => x.CitusGroupId).ToDictionary(x => x.Key, x => x.Max(y => y.CompletedAt));
        evidence.Add(E("base-backup-stale", "Base backup is stale", "No currently available base backup is within policy.", AlertSeverity.Warning,
            policy?.Engine == BackupEngine.PhysicalPitr && (mandatoryGroups.Count == 0 || mandatoryGroups.Any(group =>
                !latestSetByGroup.TryGetValue(group, out var completed) || now - completed > TimeSpan.FromHours(o.BaseBackupMaxAgeHours))), "BaseBackupStale"));
        var copies = latestRunId is null ? [] : await db.BackupDestinationCopies.AsNoTracking().Where(x => x.BackupRunId == latestRunId).Select(x => x.Status).ToListAsync(ct);
        evidence.Add(new("secondary-copy-failed", "Secondary backup copy failed", "A required destination copy has failed.", AlertSeverity.Warning,
            policy is null || copies.Count == 0 ? null : copies.Any(x => x == BackupCopyStatus.Failed), "SecondaryCopyFailed"));
        var external = await db.NodeBackupSets.AsNoTracking().Where(x => x.ClusterId == clusterId && x.Origin == NodeBackupSetOrigin.ExternalInventory)
            .Select(x => new { x.IsCurrentlyAvailable, x.LastReconciledAt }).ToListAsync(ct);
        evidence.Add(new("external-retention-drift", "External retention drift detected", "External provider inventory no longer contains recorded backup evidence.", AlertSeverity.Warning,
            policy?.Engine != BackupEngine.PhysicalPitr || external.Count == 0 || external.All(x => x.LastReconciledAt == default) ? null : external.Any(x => !x.IsCurrentlyAvailable), "ExternalRetentionDrift"));

        var emitted = evidence.Select(x => x.Fingerprint).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in current.Values.Where(x => x.EvidenceCode == "MandatoryAgentOffline" && !emitted.Contains(x.Fingerprint)))
            evidence.Add(new(stale.Fingerprint, stale.Title, stale.Detail, stale.Severity, false, stale.EvidenceCode));
        foreach (var item in evidence) Apply(clusterId, item, now, o, current);
        await db.SaveChangesAsync(ct);
    }

    private void Apply(Guid clusterId, AlertEvidence e, DateTimeOffset now, RecoveryObservabilityOptions o,
        IDictionary<string, AlertRecord> current)
    {
        if (e.Active is null) return;
        current.TryGetValue(e.Fingerprint, out var row);
        if (e.Active.Value)
        {
            if (row is null)
            {
                row = new AlertRecord { ClusterId = clusterId, Fingerprint = e.Fingerprint, Title = e.Title, Detail = e.Detail, Severity = e.Severity, EvidenceCode = e.Code, FirstSeenAt = now, LastSeenAt = now, ActiveObservationCount = 1, State = AlertState.Pending };
                db.Alerts.Add(row);
                current[e.Fingerprint] = row;
            }
            else { row.ActiveObservationCount++; row.RecoveryObservationCount = 0; row.LastSeenAt = now; row.Detail = e.Detail; row.EvidenceCode = e.Code; }
            if (row.ActiveObservationCount >= Math.Max(1, o.FireAfterObservations) && row.State == AlertState.Pending) row.State = AlertState.Open;
        }
        else if (row is not null)
        {
            row.RecoveryObservationCount++; row.ActiveObservationCount = 0; row.LastSeenAt = now;
            if (row.RecoveryObservationCount >= Math.Max(1, o.ResolveAfterObservations)) { row.State = AlertState.Resolved; row.ResolvedAt = now; }
        }
    }
    private static AlertEvidence E(string fingerprint, string title, string detail, AlertSeverity severity, bool active, string code) => new(fingerprint, title, detail, severity, active, code);
}

public sealed class RecoveryAlertWorker(IServiceScopeFactory scopes, IControlPlaneLeaseProvider leases,
    IOptions<RecoveryObservabilityOptions> configured, TimeProvider clock, ILogger<RecoveryAlertWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configured.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(configured.Value.PollSeconds, 15, 3600)));
        do
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                var ids = await RecoveryClusterSweep.NextAsync(db, "recovery-alerts", true,
                    Math.Clamp(configured.Value.MaximumClustersPerSweep, 1, 1000), clock, stoppingToken);
                foreach (var id in ids)
                {
                    await using var lease = await leases.TryAcquireClusterAsync(id, stoppingToken); if (lease is null) continue;
                    using var itemScope = scopes.CreateScope(); await itemScope.ServiceProvider.GetRequiredService<IRecoveryAlertEvaluator>().EvaluateClusterAsync(id, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError("Recovery alert evaluation failed ({ErrorType}).", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
