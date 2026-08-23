using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalBackupReconciliationTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 8, 22, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Existing_set_is_available_without_mutating_original_provider_metadata()
    {
        var set = Set();
        var original = set.ProviderMetadataJson;

        var decision = PhysicalBackupReconciliationRules.Evaluate(set, null, Item(),
            set.SystemIdentifier, set.TimelineId, set.PostgresMajor, ObservedAt);

        Assert.True(decision.Available);
        Assert.False(decision.IdentityDrifted);
        Assert.False(decision.WalGapDetected);
        Assert.Equal(original, set.ProviderMetadataJson);
    }

    [Fact]
    public void Missing_provider_set_is_not_available()
    {
        var set = Set();
        var decision = PhysicalBackupReconciliationRules.Evaluate(set, null, null,
            set.SystemIdentifier, set.TimelineId, set.PostgresMajor, ObservedAt);

        Assert.False(decision.Available);
        Assert.Equal(ObservedAt, decision.ObservedAt);
    }

    [Theory]
    [InlineData("999999999999999999", 1, 17, true, false, false)]
    [InlineData("777777777777777777", 2, 17, false, true, false)]
    [InlineData("777777777777777777", 1, 16, false, false, true)]
    public void Current_agent_identity_drift_fails_closed(string systemId, int timeline, int major,
        bool systemDrift, bool timelineDrift, bool majorDrift)
    {
        var decision = PhysicalBackupReconciliationRules.Evaluate(Set(), null, Item(),
            systemId, timeline, major, ObservedAt);

        Assert.False(decision.Available);
        Assert.Equal(systemDrift, decision.SystemIdentifierDrifted);
        Assert.Equal(timelineDrift, decision.TimelineDrifted);
        Assert.Equal(majorDrift, decision.PostgresMajorDrifted);
    }

    [Fact]
    public void Wal_archive_range_change_is_recorded_and_regression_is_a_gap()
    {
        var previous = new NodeBackupSetReconciliationObservation
        {
            ArchiveStart = "000000010000000000000001", ArchiveStop = "000000010000000000000009",
            LsnStart = "0/10", LsnStop = "0/90"
        };
        var item = Item(archiveStart: "000000010000000000000002",
            archiveStop: "000000010000000000000008", lsnStop: "0/80");

        var decision = PhysicalBackupReconciliationRules.Evaluate(Set(), previous, item,
            "777777777777777777", 1, 17, ObservedAt);

        Assert.True(decision.ArchiveRangeChanged);
        Assert.True(decision.WalRangeChanged);
        Assert.True(decision.WalGapDetected);
        Assert.False(decision.Available);
    }

    [Fact]
    public void Growing_archive_range_changes_evidence_without_creating_a_gap()
    {
        var previous = new NodeBackupSetReconciliationObservation
        {
            ArchiveStart = "000000010000000000000001", ArchiveStop = "000000010000000000000008",
            LsnStart = "0/10", LsnStop = "0/80"
        };
        var decision = PhysicalBackupReconciliationRules.Evaluate(Set(), previous,
            Item(archiveStop: "000000010000000000000009", lsnStop: "0/90"),
            "777777777777777777", 1, 17, ObservedAt);

        Assert.True(decision.ArchiveRangeChanged);
        Assert.False(decision.WalGapDetected);
        Assert.True(decision.Available);
    }

    [Fact]
    public void Lsn_regression_alone_is_a_wal_gap()
    {
        var set = Set();
        set.ProviderMetadataJson = "{}";
        var previous = new NodeBackupSetReconciliationObservation
        {
            LsnStart = "0/10", LsnStop = "0/90"
        };
        var item = Item(archiveStart: null!, archiveStop: null!, lsnStop: "0/80");

        var decision = PhysicalBackupReconciliationRules.Evaluate(set, previous, item,
            "777777777777777777", 1, 17, ObservedAt);

        Assert.True(decision.WalGapDetected);
        Assert.False(decision.Available);
    }

    [Theory]
    [InlineData("not-an-lsn", "0/90", "000000010000000000000001", "000000010000000000000009")]
    [InlineData("0/10", "also-bad", "000000010000000000000001", "000000010000000000000009")]
    [InlineData("0/10", "0/90", "bad-segment", "000000010000000000000009")]
    [InlineData("0/10", "0/90", "000000010000000000000001", "bad-segment")]
    public void Malformed_preexisting_wal_or_archive_evidence_fails_closed(string lsnStart,
        string lsnStop, string archiveStart, string archiveStop)
    {
        var set = Set();
        set.BackupStartLsn = lsnStart;
        set.BackupStopLsn = lsnStop;
        set.ProviderMetadataJson = $$"""{"archiveStart":"{{archiveStart}}","archiveStop":"{{archiveStop}}"}""";

        var decision = PhysicalBackupReconciliationRules.Evaluate(set, null, Item(),
            set.SystemIdentifier, set.TimelineId, set.PostgresMajor, ObservedAt);

        Assert.True(decision.WalGapDetected);
        Assert.False(decision.Available);
    }

    [Fact]
    public void Partial_prior_observation_range_fails_closed_instead_of_falling_back_to_original()
    {
        var previous = new NodeBackupSetReconciliationObservation
        {
            ArchiveStart = null, ArchiveStop = "000000010000000000000009",
            LsnStart = "0/10", LsnStop = null
        };

        var decision = PhysicalBackupReconciliationRules.Evaluate(Set(), previous, Item(),
            "777777777777777777", 1, 17, ObservedAt);

        Assert.True(decision.WalGapDetected);
        Assert.False(decision.Available);
    }

    [Fact]
    public void Alert_transition_deduplicates_repeated_failures_and_resolves_on_recovery()
    {
        Assert.Equal(ReconciliationAlertAction.Open,
            PhysicalBackupReconciliationRules.AlertAction(available: false, hasOpenAlert: false));
        Assert.Equal(ReconciliationAlertAction.Touch,
            PhysicalBackupReconciliationRules.AlertAction(available: false, hasOpenAlert: true));
        Assert.Equal(ReconciliationAlertAction.Resolve,
            PhysicalBackupReconciliationRules.AlertAction(available: true, hasOpenAlert: true));
        Assert.Equal(ReconciliationAlertAction.None,
            PhysicalBackupReconciliationRules.AlertAction(available: true, hasOpenAlert: false));
    }

    [Fact]
    public void Unknown_provider_set_is_inventory_only_and_has_no_run_evidence()
    {
        var target = Target();
        var result = Result([Item(label: "20260822-020304F")]);

        var set = PhysicalBackupReconciliationService.CreateExternalInventorySet(target, result,
            result.Inventory.Single());

        Assert.Equal(NodeBackupSetOrigin.ExternalInventory, set.Origin);
        Assert.True(set.IsCurrentlyAvailable);
        Assert.Empty(set.RecoveryPointNodes);
        Assert.Equal("20260822-020304F", set.ProviderBackupSetId);
    }

    [Fact]
    public async Task Busy_cluster_or_stanza_is_skipped_without_queueing_agent_work()
    {
        var clusterBusy = Service(new FakeLeaseService(availableLeases: 0));
        var stanzaBusy = Service(new FakeLeaseService(availableLeases: 2));

        var first = await clusterBusy.ReconcileTargetAsync(Target(), CancellationToken.None);
        var second = await stanzaBusy.ReconcileTargetAsync(Target(), CancellationToken.None);

        Assert.True(first.Busy);
        Assert.True(second.Busy);
        Assert.False(first.Executed);
        Assert.False(second.Executed);
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(50, 50)]
    [InlineData(70, 50)]
    public void Sweep_is_bounded_for_twenty_and_fifty_node_clusters(int count, int expected)
    {
        var targets = Enumerable.Range(0, count).Select(i => Target(i)).ToArray();
        var selected = PhysicalBackupReconciliationService.SelectSweepTargets(targets, 50);

        Assert.Equal(expected, selected.Length);
        Assert.Equal(selected.Length, selected.Select(x => (x.ClusterId, x.CitusGroupId,
            x.RepositoryId, x.Stanza)).Distinct().Count());
    }

    [Fact]
    public void Successive_sweeps_cover_all_scopes_and_persisted_due_state_survives_restart()
    {
        var now = ObservedAt;
        var targets = Enumerable.Range(0, 100).Select(i => Target(i) with
        {
            ScopeStateId = i + 1,
            OldestReconciledAt = now.AddMinutes(i),
            NextAttemptAt = DateTimeOffset.UnixEpoch
        }).ToArray();

        var first = PhysicalBackupReconciliationService.SelectSweepTargets(targets, 50, now);
        var next = PhysicalBackupReconciliationRules.NextSchedule(now, TimeSpan.FromMinutes(30),
            0, succeeded: true, busy: false);
        var persistedAfterRestart = targets.Select(target => first.Contains(target)
            ? target with { NextAttemptAt = next.NextAttemptAt }
            : target).ToArray();
        var second = PhysicalBackupReconciliationService.SelectSweepTargets(persistedAfterRestart, 50, now);
        var allDeferred = persistedAfterRestart.Select(target => second.Contains(target)
            ? target with { NextAttemptAt = next.NextAttemptAt }
            : target).ToArray();

        Assert.Equal(100, first.Concat(second).Select(x => x.ScopeStateId).Distinct().Count());
        Assert.Empty(PhysicalBackupReconciliationService.SelectSweepTargets(allDeferred, 50, now));
    }

    [Theory]
    [InlineData(false, false, true, true, false, true, true, "profile")]
    [InlineData(true, false, true, true, false, true, true, "profile")]
    [InlineData(true, true, false, true, false, true, true, "bound")]
    [InlineData(true, true, true, false, false, true, true, "missing")]
    [InlineData(true, true, true, true, true, true, true, "revoked")]
    [InlineData(true, true, true, true, false, false, true, "capability")]
    [InlineData(true, true, true, true, false, true, false, "capability")]
    public void Unserviceable_discovery_scope_has_explicit_fail_closed_reason(bool profileExists,
        bool profileEnabled, bool bindingExists, bool instanceExists, bool revoked,
        bool registrationCanRead, bool instanceCanRead, string expected)
    {
        var failure = PhysicalBackupReconciliationRules.DiscoveryFailure(profileExists, profileEnabled,
            bindingExists, instanceExists, revoked, registrationCanRead, instanceCanRead);

        Assert.NotNull(failure);
        Assert.Contains(expected, failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Failed_and_busy_scopes_back_off_without_hot_loop()
    {
        var interval = TimeSpan.FromMinutes(30);
        var failed = PhysicalBackupReconciliationRules.NextSchedule(ObservedAt, interval, 2,
            succeeded: false, busy: false);
        var busy = PhysicalBackupReconciliationRules.NextSchedule(ObservedAt, interval, 2,
            succeeded: false, busy: true);

        Assert.Equal(3, failed.ConsecutiveFailures);
        Assert.True(failed.NextAttemptAt >= ObservedAt.AddMinutes(30));
        Assert.Equal(ObservedAt.AddMinutes(5), busy.NextAttemptAt);
    }

    [Fact]
    public void Observation_is_append_only_and_idempotent_across_restart()
    {
        using var db = ModelContext();
        var entity = db.Model.FindEntityType(typeof(NodeBackupSetReconciliationObservation))!;
        var unique = entity.GetIndexes().Single(x => x.Properties.Select(p => p.Name)
            .SequenceEqual([nameof(NodeBackupSetReconciliationObservation.NodeBackupSetId),
                nameof(NodeBackupSetReconciliationObservation.ObservedAt)]));

        Assert.True(unique.IsUnique);
        Assert.Equal(DeleteBehavior.Restrict, entity.GetForeignKeys().Single().DeleteBehavior);
        Assert.NotNull(db.Model.FindEntityType(typeof(NodeBackupSet))!
            .FindProperty(nameof(NodeBackupSet.Origin))!.GetDefaultValue());
        var scope = db.Model.FindEntityType(typeof(PhysicalReconciliationScopeState))!;
        Assert.Contains(scope.GetIndexes(), x => x.IsUnique && x.Properties.Count == 5);
    }

    private static PhysicalBackupReconciliationService Service(IPhysicalBackupLeaseService leases) => new(
        null!, null!, null!, leases, Options.Create(new PhysicalBackupReconciliationOptions()),
        TimeProvider.System, NullLogger<PhysicalBackupReconciliationService>.Instance);

    private static NodeBackupSet Set() => new()
    {
        ClusterId = Guid.NewGuid(), CitusGroupId = 1, Provider = "PgBackRest",
        ProviderRepositoryId = "repo", ProviderStanza = "stanza", ProviderBackupSetId = "20260822-010203F",
        Type = Domain.PhysicalBackupType.Full, SystemIdentifier = "777777777777777777", TimelineId = 1,
        PostgresMajor = 17, BackupStartLsn = "0/10", BackupStopLsn = "0/90",
        ProviderMetadataJson = """{"archiveStart":"000000010000000000000001","archiveStop":"000000010000000000000009"}"""
    };

    private static PgBackRestInventoryItemResultV1 Item(string label = "20260822-010203F",
        string archiveStart = "000000010000000000000001",
        string archiveStop = "000000010000000000000009", string lsnStop = "0/90") =>
        new(label, "full", 1787360523, 1787360583, archiveStart, archiveStop, "0/10", lsnStop, false);

    private static PhysicalReconciliationTarget Target(int group = 1)
    {
        var cluster = Guid.Parse("11111111-1111-1111-1111-111111111111");
        return new(cluster, group, Guid.NewGuid(), group + 1L, $"instance-{group}", $"host-{group}",
            "777777777777777777", 1, 17, "repo", $"stanza-{group}", "2.50", true,
            RepositoryManagementMode.ExternalRetention);
    }

    private static PgBackRestJobResultV1 Result(IReadOnlyList<PgBackRestInventoryItemResultV1> inventory) =>
        new(1, "instance-1", "repo", "stanza-1", "2.56", true, "PgBackRestInfo", true, false,
            null, null, null, inventory, [], inventory.Select(x => x.Label).ToArray(), ObservedAt);

    private static ControlDbContext ModelContext()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseNpgsql("Host=localhost;Database=model_only").Options;
        return new(options);
    }

    private sealed class FakeLeaseService(int availableLeases) : IPhysicalBackupLeaseService
    {
        private int _remaining = availableLeases;

        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId,
            string ownerInstanceId, CancellationToken cancellationToken) =>
            Task.FromResult<IPhysicalBackupLeaseHandle?>(Interlocked.Decrement(ref _remaining) >= 0
                ? new FakeLeaseHandle() : null);
    }

    private sealed class FakeLeaseHandle : IPhysicalBackupLeaseHandle
    {
        public CancellationToken LeaseLost => CancellationToken.None;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
