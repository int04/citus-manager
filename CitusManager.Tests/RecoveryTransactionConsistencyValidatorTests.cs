using System.Runtime.CompilerServices;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryTransactionConsistencyValidatorTests
{
    private static readonly Guid RecoveryPointId = Guid.Parse("80400000-0000-0000-0000-000000000099");
    private static readonly DateTimeOffset Boundary = DateTimeOffset.Parse("2026-08-23T12:00:00Z");

    [Fact]
    public async Task Replays_only_transactions_committed_at_boundary_across_workload_classes()
    {
        var transactions = new[]
        {
            Tx("single", RecoveryTransactionWorkload.SingleShard, RecoveryTransactionOutcome.Committed, Boundary.AddSeconds(-8),
                Debit("d", "tenant-1:cash", 10), Credit("c", "tenant-1:receivable", 10)),
            Tx("multi", RecoveryTransactionWorkload.MultiShard, RecoveryTransactionOutcome.Committed, Boundary,
                Debit("d", "tenant-1:cash", 20), Credit("c", "tenant-2:cash", 20)),
            Tx("ref-dist", RecoveryTransactionWorkload.ReferenceAndDistributed, RecoveryTransactionOutcome.Committed, Boundary.AddSeconds(-2),
                Debit("d", "tenant-3:cash", 30), Credit("c", "tenant-3:receivable", 30),
                Mutation("r", RecoveryTransactionEffectKind.ReferenceMutation, "currencies:USD"),
                Mutation("m", RecoveryTransactionEffectKind.DistributedMutation, "tenant-3:orders")),
            Tx("ddl-attempt", RecoveryTransactionWorkload.DdlOrTopology, RecoveryTransactionOutcome.InFlight, null,
                Mutation("ddl", RecoveryTransactionEffectKind.DdlMutation, "public.orders"),
                Mutation("topology", RecoveryTransactionEffectKind.TopologyMutation, "worker-7")),
            Tx("single-rollback", RecoveryTransactionWorkload.SingleShard, RecoveryTransactionOutcome.RolledBack, Boundary.AddSeconds(-1),
                Debit("d", "tenant-5:cash", 50), Credit("c", "tenant-5:receivable", 50)),
            Tx("multi-prepared", RecoveryTransactionWorkload.MultiShard, RecoveryTransactionOutcome.Prepared, null,
                Debit("d", "tenant-6:cash", 60), Credit("c", "tenant-7:cash", 60)),
            Tx("ref-dist-failed", RecoveryTransactionWorkload.ReferenceAndDistributed, RecoveryTransactionOutcome.Failed, Boundary.AddSeconds(-1),
                Mutation("r", RecoveryTransactionEffectKind.ReferenceMutation, "currencies:EUR"),
                Mutation("m", RecoveryTransactionEffectKind.DistributedMutation, "tenant-8:orders")),
            Tx("long", RecoveryTransactionWorkload.LongRunning, RecoveryTransactionOutcome.Committed, Boundary.AddSeconds(1),
                Debit("d", "tenant-4:cash", 40), Credit("c", "tenant-4:receivable", 40))
        };
        var restored = transactions.Take(3).SelectMany(ToRecovered).ToArray();

        var report = await Validate(transactions, restored);

        Assert.True(report.IsConsistent);
        Assert.Equal(3, report.CommittedTransactionCount);
        Assert.Equal(8, report.ExpectedEffectCount);
        Assert.Equal(60, report.ExpectedDebit);
        Assert.Equal(report.ExpectedDebit, report.ExpectedCredit);
        Assert.Equal(report.ExpectedDebit, report.RecoveredDebit);
        Assert.Equal(report.RecoveredDebit, report.RecoveredCredit);
    }

    [Fact]
    public async Task Rejects_uncommitted_ddl_topology_and_post_boundary_long_transaction_effects()
    {
        var ddl = Tx("ddl", RecoveryTransactionWorkload.DdlOrTopology, RecoveryTransactionOutcome.Prepared, null,
            Mutation("topology", RecoveryTransactionEffectKind.TopologyMutation, "worker-9"));
        var longTx = Tx("long", RecoveryTransactionWorkload.LongRunning, RecoveryTransactionOutcome.Committed, Boundary.AddMinutes(1),
            Debit("d", "a", 9), Credit("c", "b", 9));

        var report = await Validate([ddl, longTx], [.. ToRecovered(ddl), .. ToRecovered(longTx)]);

        Assert.False(report.IsConsistent);
        Assert.Equal(0, report.CommittedTransactionCount);
        Assert.Equal(3, report.Issues.Count(x => x.Code == "uncommitted-or-post-boundary-effect"));
    }

    [Fact]
    public async Task Rejects_torn_committed_transaction_even_when_remaining_aggregate_looks_plausible()
    {
        var first = Tx("tx-1", RecoveryTransactionWorkload.MultiShard, RecoveryTransactionOutcome.Committed, Boundary.AddSeconds(-1),
            Debit("d", "a", 50), Credit("c", "b", 50));
        var second = Tx("tx-2", RecoveryTransactionWorkload.MultiShard, RecoveryTransactionOutcome.Committed, Boundary.AddSeconds(-1),
            Debit("d", "c", 50), Credit("c", "d", 50));
        var restored = new[] { ToRecovered(first)[0], ToRecovered(second)[1] }; // totals both 50, but both tx are torn

        var report = await Validate([first, second], restored);

        Assert.False(report.IsConsistent);
        Assert.Equal(report.RecoveredDebit, report.RecoveredCredit);
        Assert.Equal(2, report.Issues.Count(x => x.Code == "missing-committed-effect"));
    }

    [Fact]
    public async Task Rejects_mutated_and_duplicate_recovered_effects()
    {
        var tx = Tx("tx", RecoveryTransactionWorkload.SingleShard, RecoveryTransactionOutcome.Committed, Boundary,
            Debit("d", "a", 7), Credit("c", "b", 7));
        var restored = ToRecovered(tx);
        var mutated = restored[0] with { AmountMinorUnits = 8 };

        var report = await Validate([tx], [mutated, restored[1], restored[1]]);

        Assert.False(report.IsConsistent);
        Assert.Contains(report.Issues, x => x.Code == "recovered-effect-mismatch");
        Assert.Contains(report.Issues, x => x.Code == "invalid-or-duplicate-recovered-effect");
        Assert.Contains(report.Issues, x => x.Code == "recovered-ledger-unbalanced");
    }

    [Fact]
    public async Task Rejects_unbalanced_committed_source_instead_of_mirroring_it()
    {
        var tx = Tx("bad-source", RecoveryTransactionWorkload.MultiShard, RecoveryTransactionOutcome.Committed, Boundary,
            Debit("d", "a", 11), Credit("c", "b", 10));

        var report = await Validate([tx], ToRecovered(tx));

        Assert.False(report.IsConsistent);
        Assert.Contains(report.Issues, x => x.Code == "committed-source-ledger-unbalanced");
        Assert.Contains(report.Issues, x => x.Code == "recovered-ledger-unbalanced");
    }

    [Fact]
    public async Task Rejects_unknown_transaction_effect()
    {
        var effect = new RecoveredTransactionEffect("not-in-source", "e", RecoveryTransactionEffectKind.Debit, "a", 1);

        var report = await Validate([], [effect]);

        Assert.False(report.IsConsistent);
        Assert.Contains(report.Issues, x => x.Code == "unknown-transaction-effect");
    }

    private static Task<RecoveryTransactionConsistencyReport> Validate(
        IReadOnlyList<RecoveryBoundaryTransaction> transactions,
        IReadOnlyList<RecoveredTransactionEffect> restored) =>
        new RecoveryTransactionConsistencyValidator(new FakeEvidenceSource(transactions, restored))
            .ValidateAsync(RecoveryPointId, Boundary, CancellationToken.None);

    private static RecoveryBoundaryTransaction Tx(string id, RecoveryTransactionWorkload workload,
        RecoveryTransactionOutcome outcome, DateTimeOffset? completedAt, params RecoveryTransactionEffect[] effects) =>
        new(id, workload, Boundary.AddMinutes(-5), completedAt, outcome, effects);

    private static RecoveryTransactionEffect Debit(string id, string target, long amount) =>
        new(id, RecoveryTransactionEffectKind.Debit, target, amount);

    private static RecoveryTransactionEffect Credit(string id, string target, long amount) =>
        new(id, RecoveryTransactionEffectKind.Credit, target, amount);

    private static RecoveryTransactionEffect Mutation(string id, RecoveryTransactionEffectKind kind, string target) =>
        new(id, kind, target, 0);

    private static RecoveredTransactionEffect[] ToRecovered(RecoveryBoundaryTransaction transaction) =>
        transaction.Effects.Select(x => new RecoveredTransactionEffect(
            transaction.TransactionId, x.EffectId, x.Kind, x.Target, x.AmountMinorUnits)).ToArray();

    private sealed class FakeEvidenceSource(
        IReadOnlyList<RecoveryBoundaryTransaction> transactions,
        IReadOnlyList<RecoveredTransactionEffect> restored) : IRecoveryTransactionEvidenceSource
    {
        public async IAsyncEnumerable<RecoveryBoundaryTransaction> ReadSourceTransactionsAsync(
            Guid recoveryPointId, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var transaction in transactions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return transaction;
                await Task.Yield();
            }
        }

        public async IAsyncEnumerable<RecoveredTransactionEffect> ReadRecoveredEffectsAsync(
            Guid recoveryPointId, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var effect in restored)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return effect;
                await Task.Yield();
            }
        }
    }
}
