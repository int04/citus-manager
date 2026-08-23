using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services;

public sealed class PhysicalBackupReconciliationOptions
{
    public const string SectionName = "Backup:PhysicalReconciliation";
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 30;
    public int InitialDelaySeconds { get; set; } = 30;
    public int JobTimeoutMinutes { get; set; } = 10;
    public int MaxConcurrentStanzas { get; set; } = 2;
    public int MaxStanzasPerSweep { get; set; } = 50;
    public int MaxInventoryItemsPerStanza { get; set; } = 10_000;
}

public sealed record PhysicalReconciliationTarget(
    Guid ClusterId, int CitusGroupId, Guid AgentId, long AgentInstanceRowId, string InstanceId,
    string Host, string SystemIdentifier, int TimelineId, int PostgresMajor,
    string RepositoryId, string Stanza, string? MinimumProviderVersion, bool RequiredEncryption,
    RepositoryManagementMode ManagementMode, long ScopeStateId = 0,
    DateTimeOffset? OldestReconciledAt = null, DateTimeOffset? NextAttemptAt = null,
    string? DiscoveryFailure = null);

public sealed record PhysicalReconciliationOutcome(bool Executed, bool Busy, int Existing,
    int Missing, int ImportedExternal, int Drifted, int WalGaps,
    bool CurrentInventoryEstablished = false);

public interface IPhysicalBackupReconciliationService
{
    Task<IReadOnlyList<PhysicalReconciliationOutcome>> ReconcileDueAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<PhysicalReconciliationOutcome>> ReconcileClusterAsync(Guid clusterId,
        CancellationToken cancellationToken);
}

public sealed class PhysicalBackupReconciliationService(
    IServiceScopeFactory scopes,
    IBackupAgentProtocolService protocol,
    BackupAgentJobCompletionWaiter completionWaiter,
    IPhysicalBackupLeaseService leases,
    IOptions<PhysicalBackupReconciliationOptions> configured,
    TimeProvider timeProvider,
    ILogger<PhysicalBackupReconciliationService> logger) : IPhysicalBackupReconciliationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly PhysicalBackupReconciliationOptions _options = configured.Value;

    public Task<IReadOnlyList<PhysicalReconciliationOutcome>> ReconcileDueAsync(CancellationToken ct) =>
        ReconcileAsync(null, ct);

    public Task<IReadOnlyList<PhysicalReconciliationOutcome>> ReconcileClusterAsync(Guid clusterId,
        CancellationToken ct)
    {
        if (clusterId == Guid.Empty) throw new ArgumentException("Cluster identity is required.", nameof(clusterId));
        return ReconcileAsync(clusterId, ct);
    }

    private async Task<IReadOnlyList<PhysicalReconciliationOutcome>> ReconcileAsync(Guid? clusterId,
        CancellationToken ct)
    {
        var targets = await DiscoverTargetsAsync(clusterId, ct);
        var limit = Math.Clamp(_options.MaxStanzasPerSweep, 1, 50);
        var due = SelectSweepTargets(targets, limit, timeProvider.GetUtcNow());
        var concurrency = Math.Clamp(_options.MaxConcurrentStanzas, 1, 8);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        return await Task.WhenAll(due.Select(async target =>
        {
            await gate.WaitAsync(ct);
            PhysicalReconciliationOutcome outcome;
            try { outcome = await ReconcileTargetAsync(target, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Physical provider reconciliation failed safely for cluster {ClusterId}, group {GroupId}.",
                    target.ClusterId, target.CitusGroupId);
                try { await MarkScopeUnavailableAsync(target,
                    "Provider reconciliation could not establish current inventory.", CancellationToken.None); }
                catch (Exception markException) { logger.LogWarning(markException,
                    "Physical provider reconciliation could not persist fail-closed availability for cluster {ClusterId}, group {GroupId}.",
                    target.ClusterId, target.CitusGroupId); }
                outcome = new(false, false, 0, 0, 0, 0, 0);
            }
            finally { gate.Release(); }
            await RecordScheduleOutcomeAsync(target, outcome, CancellationToken.None);
            return outcome;
        }));
    }

    private async Task<IReadOnlyList<PhysicalReconciliationTarget>> DiscoverTargetsAsync(Guid? clusterId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var setsQuery = db.NodeBackupSets.AsNoTracking().Where(x => x.Provider == "PgBackRest");
        if (clusterId.HasValue) setsQuery = setsQuery.Where(x => x.ClusterId == clusterId.Value);
        var scopesToRead = await setsQuery.GroupBy(x => new
            { x.ClusterId, x.CitusGroupId, x.ProviderRepositoryId, x.ProviderStanza })
            .Select(group => new { group.Key.ClusterId, group.Key.CitusGroupId,
                group.Key.ProviderRepositoryId, group.Key.ProviderStanza,
                OldestReconciledAt = group.Min(x => x.LastReconciledAt) })
            .ToArrayAsync(ct);
        var clusterIds = scopesToRead.Select(x => x.ClusterId).Distinct().ToArray();
        var states = await db.PhysicalReconciliationScopeStates.Where(x => clusterIds.Contains(x.ClusterId) &&
            x.Provider == "PgBackRest").ToArrayAsync(ct);
        var targets = new List<PhysicalReconciliationTarget>(scopesToRead.Length);
        foreach (var item in scopesToRead)
        {
            var state = states.SingleOrDefault(x => x.ClusterId == item.ClusterId &&
                x.CitusGroupId == item.CitusGroupId && x.ProviderRepositoryId == item.ProviderRepositoryId &&
                x.ProviderStanza == item.ProviderStanza);
            if (state is null)
            {
                state = new PhysicalReconciliationScopeState
                {
                    ClusterId = item.ClusterId, CitusGroupId = item.CitusGroupId, Provider = "PgBackRest",
                    ProviderRepositoryId = item.ProviderRepositoryId, ProviderStanza = item.ProviderStanza,
                    NextAttemptAt = DateTimeOffset.UnixEpoch
                };
                db.PhysicalReconciliationScopeStates.Add(state);
                states = [.. states, state];
            }
            var profile = await db.PhysicalRepositoryProfiles.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Provider == "PgBackRest" && x.RepositoryId == item.ProviderRepositoryId, ct);
            var managementMode = profile?.ManagementMode ?? RepositoryManagementMode.ExternalRetention;
            if (PhysicalBackupReconciliationRules.DiscoveryFailure(profile is not null,
                    profile?.IsEnabled == true, bindingExists: true, instanceExists: true,
                    agentRevoked: false, registrationCanRead: true, instanceCanRead: true) is { } profileFailure)
            {
                targets.Add(FailedTarget(item.ClusterId, item.CitusGroupId, item.ProviderRepositoryId,
                    item.ProviderStanza, managementMode, state, item.OldestReconciledAt,
                    profileFailure));
                continue;
            }
            var binding = await db.BackupRunNodes.AsNoTracking()
                .Where(x => x.BackupRun!.ClusterId == item.ClusterId && x.CitusGroupId == item.CitusGroupId &&
                    x.ProviderStanza == item.ProviderStanza && x.AgentId != null && x.InstanceId != "")
                .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id)
                .Select(x => new { AgentId = x.AgentId!.Value, x.InstanceId }).FirstOrDefaultAsync(ct);
            if (binding is null)
            {
                targets.Add(FailedTarget(item.ClusterId, item.CitusGroupId, item.ProviderRepositoryId,
                    item.ProviderStanza, managementMode, state, item.OldestReconciledAt,
                    "A bound backup agent instance is unavailable."));
                continue;
            }
            var instance = await db.BackupAgentInstances.AsNoTracking().Include(x => x.Agent)
                .SingleOrDefaultAsync(x => x.AgentId == binding.AgentId && x.InstanceId == binding.InstanceId, ct);
            var failure = PhysicalBackupReconciliationRules.DiscoveryFailure(profileExists: true,
                profileEnabled: true, bindingExists: true, instanceExists: instance?.Agent is not null,
                agentRevoked: instance?.Agent?.IsRevoked == true,
                registrationCanRead: instance?.Agent is not null && BackupAgentProtocolRules.CanExecute(
                    instance.Agent.CapabilitiesJson, BackupAgentOperation.PgBackRestInfo),
                instanceCanRead: instance is not null && BackupAgentProtocolRules.CanExecute(
                    instance.CapabilitiesJson, BackupAgentOperation.PgBackRestInfo));
            if (failure is not null)
            {
                targets.Add(FailedTarget(item.ClusterId, item.CitusGroupId, item.ProviderRepositoryId,
                    item.ProviderStanza, managementMode, state, item.OldestReconciledAt, failure));
                continue;
            }
            var selectedInstance = instance!;
            var selectedAgent = selectedInstance.Agent!;
            var selectedProfile = profile!;
            targets.Add(new(item.ClusterId, item.CitusGroupId, selectedInstance.AgentId, selectedInstance.Id,
                selectedInstance.InstanceId, selectedAgent.HostId.Trim().ToLowerInvariant(), selectedInstance.SystemIdentifier,
                selectedInstance.TimelineId, selectedInstance.PostgresMajor, item.ProviderRepositoryId, item.ProviderStanza,
                selectedProfile.MinimumProviderVersion, selectedProfile.RequiredEncryption, selectedProfile.ManagementMode,
                state.Id, item.OldestReconciledAt, state.NextAttemptAt));
        }
        await db.SaveChangesAsync(ct);
        foreach (var target in targets.Where(x => x.ScopeStateId == 0))
        {
            var state = states.Single(x => x.ClusterId == target.ClusterId &&
                x.CitusGroupId == target.CitusGroupId && x.ProviderRepositoryId == target.RepositoryId &&
                x.ProviderStanza == target.Stanza);
            var index = targets.IndexOf(target);
            targets[index] = target with { ScopeStateId = state.Id, NextAttemptAt = state.NextAttemptAt };
        }
        return targets;
    }

    private static PhysicalReconciliationTarget FailedTarget(Guid clusterId, int groupId,
        string repositoryId, string stanza, RepositoryManagementMode mode,
        PhysicalReconciliationScopeState state, DateTimeOffset oldest, string failure) =>
        new(clusterId, groupId, Guid.Empty, 0, string.Empty, string.Empty, string.Empty, 0, 0,
            repositoryId, stanza, null, false, mode, state.Id, oldest, state.NextAttemptAt, failure);

    internal async Task<PhysicalReconciliationOutcome> ReconcileTargetAsync(PhysicalReconciliationTarget target,
        CancellationToken ct)
    {
        if (target.DiscoveryFailure is not null)
        {
            await MarkScopeUnavailableAsync(target, target.DiscoveryFailure, ct);
            return new(false, false, 0, 0, 0, 0, 0);
        }
        var operationId = Guid.NewGuid();
        var owner = $"reconcile-{Guid.NewGuid():N}";
        await using var clusterLease = await leases.TryAcquireAsync($"cluster:{target.ClusterId:N}",
            operationId, owner, ct);
        if (clusterLease is null) return new(false, true, 0, 0, 0, 0, 0);
        await using var hostLease = await leases.TryAcquireAsync($"host:{Hash(target.Host)}:0",
            operationId, owner, ct);
        if (hostLease is null) return new(false, true, 0, 0, 0, 0, 0);
        await using var stanzaLease = await leases.TryAcquireAsync(
            $"stanza:{Hash(target.RepositoryId + "\n" + target.Stanza)}", operationId, owner, ct);
        if (stanzaLease is null) return new(false, true, 0, 0, 0, 0, 0);
        using var leaseBound = CancellationTokenSource.CreateLinkedTokenSource(
            ct, clusterLease.LeaseLost, hostLease.LeaseLost, stanzaLease.LeaseLost);
        var token = leaseBound.Token;
        var payload = JsonSerializer.SerializeToElement(new PgBackRestJobPayloadV1(
            target.InstanceId, target.RepositoryId, target.Stanza, target.MinimumProviderVersion,
            target.RequiredEncryption), JsonOptions);
        var interval = TimeSpan.FromMinutes(Math.Clamp(_options.IntervalMinutes, 5, 1440));
        var bucket = timeProvider.GetUtcNow().UtcTicks / interval.Ticks;
        var key = $"reconcile:{Hash($"{target.ClusterId:N}\n{target.CitusGroupId}\n{target.RepositoryId}\n{target.Stanza}")}:{bucket}";
        var jobId = await protocol.QueueAsync(new(target.AgentId, target.AgentInstanceRowId,
            BackupAgentOperation.PgBackRestInfo, 1, payload, key,
            Math.Clamp(_options.JobTimeoutMinutes, 1, 60)), token);
        var job = await completionWaiter.WaitAsync(jobId, readCt => ReadJobAsync(jobId, readCt),
            TimeSpan.FromMinutes(Math.Clamp(_options.JobTimeoutMinutes, 1, 60)), token);
        if (job.Status != NodeOperationStatus.Succeeded || job.ResultJson is null)
        {
            await MarkScopeUnavailableAsync(target,
                "Provider reconciliation job did not return current inventory.", CancellationToken.None);
            return new(true, false, 0, 0, 0, 0, 0);
        }
        PgBackRestJobResultV1 result;
        try { result = JsonSerializer.Deserialize<PgBackRestJobResultV1>(job.ResultJson, JsonOptions)!; }
        catch (JsonException)
        {
            await MarkScopeUnavailableAsync(target,
                "Provider reconciliation result was invalid.", CancellationToken.None);
            return new(true, false, 0, 0, 0, 0, 0);
        }
        if (result is null || result.Operation != nameof(BackupAgentOperation.PgBackRestInfo) ||
            result.InstanceId != target.InstanceId || result.RepositoryId != target.RepositoryId ||
            result.Stanza != target.Stanza || result.Inventory.Count >
            Math.Clamp(_options.MaxInventoryItemsPerStanza, 1, 100_000))
        {
            await MarkScopeUnavailableAsync(target,
                "Provider reconciliation result was invalid or exceeded its resource bound.", CancellationToken.None);
            return new(true, false, 0, 0, 0, 0, 0);
        }
        return await ApplyResultAsync(target, result, token);
    }

    private async Task MarkScopeUnavailableAsync(PhysicalReconciliationTarget target, string reason,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var sets = await db.NodeBackupSets.Where(x => x.ClusterId == target.ClusterId &&
            x.CitusGroupId == target.CitusGroupId && x.Provider == "PgBackRest" &&
            x.ProviderRepositoryId == target.RepositoryId && x.ProviderStanza == target.Stanza)
            .Take(Math.Clamp(_options.MaxInventoryItemsPerStanza, 1, 100_000) + 1).ToArrayAsync(ct);
        var now = timeProvider.GetUtcNow();
        foreach (var set in sets)
        {
            set.IsCurrentlyAvailable = false;
            var fingerprint = $"physical-set-unavailable-{set.Id:N}";
            var alert = await db.Alerts.SingleOrDefaultAsync(x => x.ClusterId == set.ClusterId &&
                x.Fingerprint == fingerprint && x.State != AlertState.Resolved, ct);
            if (alert is null)
            {
                db.Alerts.Add(new AlertRecord
                {
                    ClusterId = set.ClusterId, Fingerprint = fingerprint,
                    Title = "Physical backup inventory could not be reconciled",
                    Detail = $"Backup set {set.ProviderBackupSetId} is not advertised as available. {reason}",
                    Severity = AlertSeverity.Critical, FirstSeenAt = now, LastSeenAt = now
                });
                db.AuditEvents.Add(ClusterService.Audit(null,
                    "backup.physical-reconciliation.unavailable", "node-backup-set", set.Id,
                    new { Reason = "Provider inventory unavailable" }));
            }
            else alert.LastSeenAt = now;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task RecordScheduleOutcomeAsync(PhysicalReconciliationTarget target,
        PhysicalReconciliationOutcome outcome, CancellationToken ct)
    {
        if (target.ScopeStateId == 0) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var state = await db.PhysicalReconciliationScopeStates.SingleOrDefaultAsync(
            x => x.Id == target.ScopeStateId, ct);
        if (state is null) return;
        var now = timeProvider.GetUtcNow();
        state.LastAttemptedAt = now;
        var interval = TimeSpan.FromMinutes(Math.Clamp(_options.IntervalMinutes, 5, 1440));
        var schedule = PhysicalBackupReconciliationRules.NextSchedule(now, interval,
            state.ConsecutiveFailures, outcome.CurrentInventoryEstablished, outcome.Busy);
        state.ConsecutiveFailures = schedule.ConsecutiveFailures;
        state.NextAttemptAt = schedule.NextAttemptAt;
        if (outcome.CurrentInventoryEstablished)
        {
            state.LastSucceededAt = now;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<BackupAgentJob> ReadJobAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ControlDbContext>().BackupAgentJobs.AsNoTracking()
            .SingleAsync(x => x.Id == id, ct);
    }

    private async Task<PhysicalReconciliationOutcome> ApplyResultAsync(PhysicalReconciliationTarget target,
        PgBackRestJobResultV1 result, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var maximum = Math.Clamp(_options.MaxInventoryItemsPerStanza, 1, 100_000);
        var sets = await db.NodeBackupSets.Where(x =>
            x.ClusterId == target.ClusterId && x.CitusGroupId == target.CitusGroupId &&
            x.Provider == "PgBackRest" && x.ProviderRepositoryId == target.RepositoryId &&
            x.ProviderStanza == target.Stanza).OrderBy(x => x.ProviderBackupSetId)
            .Take(maximum + 1).ToArrayAsync(ct);
        if (sets.Length > maximum)
            throw new InvalidOperationException("Persisted provider inventory exceeds the configured reconciliation bound.");
        var setIds = sets.Select(x => x.Id).ToArray();
        var latest = setIds.Length == 0
            ? new Dictionary<Guid, NodeBackupSetReconciliationObservation>()
            : (await db.NodeBackupSetReconciliationObservations.AsNoTracking()
                .Where(x => setIds.Contains(x.NodeBackupSetId))
                .GroupBy(x => x.NodeBackupSetId)
                .Select(group => group.OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.Id).First())
                .ToArrayAsync(ct)).ToDictionary(x => x.NodeBackupSetId);
        var alreadyObserved = setIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.NodeBackupSetReconciliationObservations.AsNoTracking()
                .Where(x => setIds.Contains(x.NodeBackupSetId) && x.ObservedAt == result.ObservedAt)
                .Select(x => x.NodeBackupSetId).ToArrayAsync(ct)).ToHashSet();
        var inventory = result.Inventory.ToDictionary(x => x.Label, StringComparer.Ordinal);
        var existing = 0;
        var missing = 0;
        var imported = 0;
        var drifted = 0;
        var gaps = 0;
        foreach (var set in sets)
        {
            inventory.Remove(set.ProviderBackupSetId, out var item);
            latest.TryGetValue(set.Id, out var previous);
            var decision = PhysicalBackupReconciliationRules.Evaluate(set, previous, item,
                target.SystemIdentifier, target.TimelineId, target.PostgresMajor, result.ObservedAt);
            if (alreadyObserved.Contains(set.Id))
                continue;
            set.IsCurrentlyAvailable = decision.Available;
            set.LastReconciledAt = result.ObservedAt;
            db.NodeBackupSetReconciliationObservations.Add(
                CreateObservation(set.Id, result, item, target, decision));
            if (item is null) missing++; else existing++;
            if (decision.IdentityDrifted) drifted++;
            if (decision.WalGapDetected) gaps++;
            await SetAlertAsync(db, set, target.ManagementMode, decision, ct);
        }
        foreach (var item in inventory.Values.OrderBy(x => x.Label, StringComparer.Ordinal))
        {
            var set = CreateExternalInventorySet(target, result, item);
            var decision = PhysicalBackupReconciliationRules.Evaluate(set, null, item,
                target.SystemIdentifier, target.TimelineId, target.PostgresMajor, result.ObservedAt);
            set.ReconciliationObservations.Add(CreateObservation(set.Id, result, item, target, decision));
            db.NodeBackupSets.Add(set);
            db.AuditEvents.Add(ClusterService.Audit(null, "backup.physical-reconciliation.external-inventory",
                "node-backup-set", set.Id, new { target.ClusterId, target.CitusGroupId,
                    target.RepositoryId, target.Stanza, BackupSetId = item.Label, InventoryOnly = true }));
            imported++;
        }
        await db.SaveChangesAsync(ct);
        return new(true, false, existing, missing, imported, drifted, gaps, true);
    }

    private static NodeBackupSetReconciliationObservation CreateObservation(Guid setId,
        PgBackRestJobResultV1 result, PgBackRestInventoryItemResultV1? item,
        PhysicalReconciliationTarget target, PhysicalBackupReconciliationDecision decision) => new()
    {
        NodeBackupSetId = setId, ExistsAtProvider = item is not null,
        SystemIdentifierDrifted = decision.SystemIdentifierDrifted,
        TimelineDrifted = decision.TimelineDrifted, PostgresMajorDrifted = decision.PostgresMajorDrifted,
        ArchiveRangeChanged = decision.ArchiveRangeChanged, WalRangeChanged = decision.WalRangeChanged,
        WalGapDetected = decision.WalGapDetected, ObservedSystemIdentifier = target.SystemIdentifier,
        ObservedTimelineId = target.TimelineId, ObservedPostgresMajor = target.PostgresMajor,
        ArchiveStart = item?.ArchiveStart, ArchiveStop = item?.ArchiveStop,
        LsnStart = item?.LsnStart, LsnStop = item?.LsnStop,
        ProviderObservationJson = JsonSerializer.Serialize(new { result.ProviderVersion,
            result.EncryptionEnabled, Inventory = item }, JsonOptions), ObservedAt = result.ObservedAt
    };

    private static async Task SetAlertAsync(ControlDbContext db, NodeBackupSet set,
        RepositoryManagementMode mode, PhysicalBackupReconciliationDecision decision, CancellationToken ct)
    {
        var fingerprint = $"physical-set-unavailable-{set.Id:N}";
        var alert = await db.Alerts.SingleOrDefaultAsync(x => x.ClusterId == set.ClusterId &&
            x.Fingerprint == fingerprint && x.State != AlertState.Resolved, ct);
        var action = PhysicalBackupReconciliationRules.AlertAction(decision.Available, alert is not null);
        if (action is ReconciliationAlertAction.Open or ReconciliationAlertAction.Touch)
        {
            var reason = decision.IdentityDrifted ? "PostgreSQL identity drift" :
                decision.WalGapDetected ? "provider WAL/archive evidence regressed" : "provider set is missing";
            if (action == ReconciliationAlertAction.Open)
            {
                db.Alerts.Add(new AlertRecord
                {
                    ClusterId = set.ClusterId, Fingerprint = fingerprint,
                    Title = mode == RepositoryManagementMode.ExternalRetention
                        ? "Physical backup set unavailable after external reconciliation"
                        : "Physical backup set unavailable",
                    Detail = $"Backup set {set.ProviderBackupSetId} is unavailable: {reason}.",
                    Severity = AlertSeverity.Critical
                });
                db.AuditEvents.Add(ClusterService.Audit(null, "backup.physical-reconciliation.unavailable",
                    "node-backup-set", set.Id, new { Reason = reason, ManagementMode = mode.ToString() }));
            }
            else alert!.LastSeenAt = decision.ObservedAt;
        }
        else if (action == ReconciliationAlertAction.Resolve)
        {
            alert!.State = AlertState.Resolved;
            alert.ResolvedAt = decision.ObservedAt;
            alert.LastSeenAt = decision.ObservedAt;
            db.AuditEvents.Add(ClusterService.Audit(null, "backup.physical-reconciliation.available",
                "node-backup-set", set.Id, new { }));
        }
    }

    private static Domain.PhysicalBackupType ParseType(string type) => type switch
    {
        "full" => Domain.PhysicalBackupType.Full,
        "diff" => Domain.PhysicalBackupType.Differential,
        "incr" => Domain.PhysicalBackupType.Incremental,
        _ => throw new InvalidDataException("Provider backup type is invalid.")
    };

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static PhysicalReconciliationTarget[] SelectSweepTargets(
        IReadOnlyList<PhysicalReconciliationTarget> targets, int maximum,
        DateTimeOffset? now = null) => targets
        .Where(x => x.NextAttemptAt is null || x.NextAttemptAt <= (now ?? DateTimeOffset.UtcNow))
        .OrderBy(x => x.NextAttemptAt ?? DateTimeOffset.MinValue)
        .ThenBy(x => x.OldestReconciledAt ?? DateTimeOffset.MinValue)
        .ThenBy(x => x.ClusterId).ThenBy(x => x.CitusGroupId)
        .ThenBy(x => x.RepositoryId, StringComparer.Ordinal)
        .ThenBy(x => x.Stanza, StringComparer.Ordinal)
        .Take(Math.Clamp(maximum, 1, 50)).ToArray();

    internal static NodeBackupSet CreateExternalInventorySet(PhysicalReconciliationTarget target,
        PgBackRestJobResultV1 result, PgBackRestInventoryItemResultV1 item) => new()
    {
        ClusterId = target.ClusterId, CitusGroupId = target.CitusGroupId,
        Provider = "PgBackRest", ProviderRepositoryId = target.RepositoryId,
        ProviderStanza = target.Stanza, ProviderBackupSetId = item.Label,
        Type = ParseType(item.Type), SystemIdentifier = target.SystemIdentifier,
        TimelineId = target.TimelineId, PostgresMajor = target.PostgresMajor,
        BackupStartLsn = item.LsnStart ?? string.Empty, BackupStopLsn = item.LsnStop ?? string.Empty,
        StartedAt = DateTimeOffset.FromUnixTimeSeconds(item.StartedAtUnixSeconds),
        CompletedAt = DateTimeOffset.FromUnixTimeSeconds(item.StoppedAtUnixSeconds),
        ProviderMetadataJson = JsonSerializer.Serialize(item, JsonOptions),
        Origin = NodeBackupSetOrigin.ExternalInventory, IsCurrentlyAvailable = true,
        LastReconciledAt = result.ObservedAt
    };
}

public sealed record PhysicalBackupReconciliationDecision(bool Available, bool SystemIdentifierDrifted,
    bool TimelineDrifted, bool PostgresMajorDrifted, bool ArchiveRangeChanged, bool WalRangeChanged,
    bool WalGapDetected, DateTimeOffset ObservedAt)
{
    public bool IdentityDrifted => SystemIdentifierDrifted || TimelineDrifted || PostgresMajorDrifted;
}

internal enum ReconciliationAlertAction { None, Open, Touch, Resolve }

internal static class PhysicalBackupReconciliationRules
{
    internal static string? DiscoveryFailure(bool profileExists, bool profileEnabled,
        bool bindingExists, bool instanceExists, bool agentRevoked,
        bool registrationCanRead, bool instanceCanRead)
    {
        if (!profileExists || !profileEnabled)
            return "An enabled physical repository profile is unavailable.";
        if (!bindingExists) return "A bound backup agent instance is unavailable.";
        if (!instanceExists) return "The bound backup agent instance is missing.";
        if (agentRevoked) return "The bound backup agent is revoked.";
        if (!registrationCanRead || !instanceCanRead)
            return "The bound backup agent lacks the typed pgBackRest read capability.";
        return null;
    }

    internal static (DateTimeOffset NextAttemptAt, int ConsecutiveFailures) NextSchedule(
        DateTimeOffset now, TimeSpan interval, int consecutiveFailures, bool succeeded, bool busy)
    {
        if (succeeded) return (now.Add(interval), 0);
        if (busy) return (now.AddMinutes(5), Math.Max(0, consecutiveFailures));
        var failures = Math.Clamp(consecutiveFailures + 1, 1, 8);
        var multiplier = 1 << Math.Min(failures - 1, 3);
        return (now.Add(TimeSpan.FromTicks(interval.Ticks * multiplier)), failures);
    }

    internal static PhysicalBackupReconciliationDecision Evaluate(NodeBackupSet set,
        NodeBackupSetReconciliationObservation? previous, PgBackRestInventoryItemResultV1? item,
        string observedSystemIdentifier, int observedTimeline, int observedPostgresMajor,
        DateTimeOffset observedAt)
    {
        var systemDrift = !string.Equals(set.SystemIdentifier, observedSystemIdentifier, StringComparison.Ordinal);
        var timelineDrift = set.TimelineId != observedTimeline;
        var majorDrift = set.PostgresMajor != observedPostgresMajor;
        var priorArchiveStart = previous is null ? OriginalArchive(set, true) : previous.ArchiveStart;
        var priorArchiveStop = previous is null ? OriginalArchive(set, false) : previous.ArchiveStop;
        var priorLsnStart = previous is null ? NullIfEmpty(set.BackupStartLsn) : previous.LsnStart;
        var priorLsnStop = previous is null ? NullIfEmpty(set.BackupStopLsn) : previous.LsnStop;
        var archiveChanged = item is not null &&
            (!string.Equals(priorArchiveStart, item.ArchiveStart, StringComparison.Ordinal) ||
             !string.Equals(priorArchiveStop, item.ArchiveStop, StringComparison.Ordinal));
        var walChanged = item is not null &&
            (!string.Equals(priorLsnStart, item.LsnStart, StringComparison.Ordinal) ||
             !string.Equals(priorLsnStop, item.LsnStop, StringComparison.Ordinal));
        var gap = item is not null && (RangeRegressed(priorArchiveStart, priorArchiveStop,
            item.ArchiveStart, item.ArchiveStop) || LsnRangeRegressed(
            priorLsnStart, priorLsnStop, item.LsnStart, item.LsnStop));
        var available = item is not null && !systemDrift && !timelineDrift && !majorDrift && !gap;
        return new(available, systemDrift, timelineDrift, majorDrift, archiveChanged, walChanged, gap,
            observedAt);
    }

    internal static bool RangeRegressed(string? oldStart, string? oldStop, string? newStart, string? newStop)
    {
        if (!ValidArchivePair(oldStart, oldStop) || !ValidArchivePair(newStart, newStop)) return true;
        if (oldStart is null && oldStop is null) return false;
        if (newStart is null || newStop is null) return true;
        return string.CompareOrdinal(newStart, oldStart) > 0 || string.CompareOrdinal(newStop, oldStop) < 0;
    }

    private static bool ValidArchivePair(string? start, string? stop) =>
        start is null && stop is null || start is not null && stop is not null &&
        ValidWalSegment(start) && ValidWalSegment(stop);

    private static bool ValidWalSegment(string value) => value.Length == 24 && value.All(Uri.IsHexDigit);

    internal static ReconciliationAlertAction AlertAction(bool available, bool hasOpenAlert) =>
        (available, hasOpenAlert) switch
        {
            (false, false) => ReconciliationAlertAction.Open,
            (false, true) => ReconciliationAlertAction.Touch,
            (true, true) => ReconciliationAlertAction.Resolve,
            _ => ReconciliationAlertAction.None
        };

    private static bool LsnRangeRegressed(string? oldStart, string? oldStop,
        string? newStart, string? newStop)
    {
        if (!TryLsnPair(oldStart, oldStop, out var oldStartValue, out var oldStopValue) ||
            !TryLsnPair(newStart, newStop, out var newStartValue, out var newStopValue)) return true;
        if (oldStart is null && oldStop is null) return false;
        if (newStart is null || newStop is null) return true;
        return newStartValue > oldStartValue || newStopValue < oldStopValue;
    }

    private static bool TryLsnPair(string? start, string? stop, out ulong startValue, out ulong stopValue)
    {
        startValue = 0;
        stopValue = 0;
        if (start is null && stop is null) return true;
        return start is not null && stop is not null && TryLsn(start, out startValue) &&
            TryLsn(stop, out stopValue) && startValue <= stopValue;
    }

    private static bool TryLsn(string value, out ulong result)
    {
        result = 0;
        var parts = value.Split('/', StringSplitOptions.None);
        if (parts.Length != 2 || !uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var high) ||
            !uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var low)) return false;
        result = ((ulong)high << 32) | low;
        return true;
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? OriginalArchive(NodeBackupSet set, bool start)
    {
        try
        {
            using var doc = JsonDocument.Parse(set.ProviderMetadataJson);
            var root = doc.RootElement;
            if (root.TryGetProperty(start ? "archiveStart" : "archiveStop", out var direct))
                return direct.ValueKind == JsonValueKind.String ? direct.GetString() : null;
            if (root.TryGetProperty("inventory", out var inventory) && inventory.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in inventory.EnumerateArray())
                    if (item.TryGetProperty("label", out var label) && label.GetString() == set.ProviderBackupSetId &&
                        item.TryGetProperty(start ? "archiveStart" : "archiveStop", out var value))
                        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            }
        }
        catch (JsonException) { }
        return null;
    }
}

public sealed class PhysicalBackupReconciliationWorker(
    IServiceScopeFactory scopes,
    IOptions<PhysicalBackupReconciliationOptions> configured,
    TimeProvider timeProvider,
    ILogger<PhysicalBackupReconciliationWorker> logger) : BackgroundService
{
    private readonly PhysicalBackupReconciliationOptions _options = configured.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_options.InitialDelaySeconds, 5, 3600)),
                timeProvider, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IPhysicalBackupReconciliationService>()
                        .ReconcileDueAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    // A failed sweep is retried only after the normal bounded interval; never hot-poll.
                    logger.LogWarning(exception, "Physical provider reconciliation sweep failed safely.");
                }
                await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(_options.IntervalMinutes, 5, 1440)),
                    timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
