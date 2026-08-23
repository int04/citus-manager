namespace CitusManager.Services;

internal enum RecoveryTransactionWorkload
{
    SingleShard,
    MultiShard,
    ReferenceAndDistributed,
    DdlOrTopology,
    LongRunning
}

internal enum RecoveryTransactionOutcome
{
    InFlight,
    Prepared,
    Committed,
    RolledBack,
    Failed
}

internal enum RecoveryTransactionEffectKind
{
    Debit,
    Credit,
    DistributedMutation,
    ReferenceMutation,
    DdlMutation,
    TopologyMutation
}

internal sealed record RecoveryTransactionEffect(
    string EffectId,
    RecoveryTransactionEffectKind Kind,
    string Target,
    long AmountMinorUnits);

internal sealed record RecoveryBoundaryTransaction(
    string TransactionId,
    RecoveryTransactionWorkload Workload,
    DateTimeOffset BeganAt,
    DateTimeOffset? CompletedAt,
    RecoveryTransactionOutcome Outcome,
    IReadOnlyList<RecoveryTransactionEffect> Effects);

internal sealed record RecoveredTransactionEffect(
    string TransactionId,
    string EffectId,
    RecoveryTransactionEffectKind Kind,
    string Target,
    long AmountMinorUnits);

/// <summary>
/// Production seam for independently captured source transaction history and restored effects.
/// Implementations should stream ordered, immutable evidence from separate stores.
/// </summary>
internal interface IRecoveryTransactionEvidenceSource
{
    IAsyncEnumerable<RecoveryBoundaryTransaction> ReadSourceTransactionsAsync(
        Guid recoveryPointId, CancellationToken cancellationToken);

    IAsyncEnumerable<RecoveredTransactionEffect> ReadRecoveredEffectsAsync(
        Guid recoveryPointId, CancellationToken cancellationToken);
}

internal sealed record RecoveryTransactionConsistencyIssue(string Code, string TransactionId, string? EffectId);

internal sealed record RecoveryTransactionConsistencyReport(
    bool IsConsistent,
    int CommittedTransactionCount,
    int ExpectedEffectCount,
    int RecoveredEffectCount,
    long ExpectedDebit,
    long ExpectedCredit,
    long RecoveredDebit,
    long RecoveredCredit,
    IReadOnlyList<RecoveryTransactionConsistencyIssue> Issues);

/// <summary>
/// Replays only transactions durably committed at the recovery boundary, then compares that
/// independent projection with restored evidence. Exact effect identity prevents aggregate-only
/// checks from accepting torn, duplicated, mutated, or uncommitted writes.
/// </summary>
internal sealed class RecoveryTransactionConsistencyValidator(IRecoveryTransactionEvidenceSource source)
{
    internal const int MaximumTransactions = 100_000;
    internal const int MaximumEffects = 1_000_000;

    internal async Task<RecoveryTransactionConsistencyReport> ValidateAsync(
        Guid recoveryPointId, DateTimeOffset recoveryBoundary, CancellationToken cancellationToken)
    {
        if (recoveryPointId == Guid.Empty) throw new ArgumentException("Recovery point id is required.", nameof(recoveryPointId));

        var issues = new List<RecoveryTransactionConsistencyIssue>();
        var transactions = new Dictionary<string, RecoveryBoundaryTransaction>(StringComparer.Ordinal);
        var expected = new Dictionary<EffectKey, RecoveryTransactionEffect>();
        var committedCount = 0;
        var transactionCount = 0;
        var effectCount = 0;
        var recoveredEffectCount = 0;
        long expectedDebit = 0;
        long expectedCredit = 0;

        await foreach (var transaction in source.ReadSourceTransactionsAsync(recoveryPointId, cancellationToken)
                           .WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++transactionCount > MaximumTransactions)
                throw new InvalidOperationException("Transaction evidence exceeds the validation safety bound.");

            if (string.IsNullOrWhiteSpace(transaction.TransactionId) ||
                !transactions.TryAdd(transaction.TransactionId, transaction))
            {
                issues.Add(new("duplicate-or-empty-source-transaction", transaction.TransactionId ?? string.Empty, null));
                continue;
            }

            if (!CommittedAtBoundary(transaction, recoveryBoundary)) continue;
            committedCount++;

            if (transaction.CompletedAt < transaction.BeganAt)
                issues.Add(new("invalid-source-transaction-time", transaction.TransactionId, null));

            foreach (var effect in transaction.Effects)
            {
                if (++effectCount > MaximumEffects)
                    throw new InvalidOperationException("Transaction effects exceed the validation safety bound.");

                var key = new EffectKey(transaction.TransactionId, effect.EffectId);
                if (!Valid(effect) || !expected.TryAdd(key, effect))
                {
                    issues.Add(new("invalid-or-duplicate-source-effect", transaction.TransactionId, effect.EffectId));
                    continue;
                }

                if (effect.Kind == RecoveryTransactionEffectKind.Debit) expectedDebit = checked(expectedDebit + effect.AmountMinorUnits);
                if (effect.Kind == RecoveryTransactionEffectKind.Credit) expectedCredit = checked(expectedCredit + effect.AmountMinorUnits);
            }
        }

        if (expectedDebit != expectedCredit)
            issues.Add(new("committed-source-ledger-unbalanced", string.Empty, null));

        var recovered = new Dictionary<EffectKey, RecoveredTransactionEffect>();
        long recoveredDebit = 0;
        long recoveredCredit = 0;
        await foreach (var effect in source.ReadRecoveredEffectsAsync(recoveryPointId, cancellationToken)
                           .WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++recoveredEffectCount > MaximumEffects)
                throw new InvalidOperationException("Recovered effects exceed the validation safety bound.");

            var key = new EffectKey(effect.TransactionId, effect.EffectId);
            if (!Valid(effect) || !recovered.TryAdd(key, effect))
            {
                issues.Add(new("invalid-or-duplicate-recovered-effect", effect.TransactionId, effect.EffectId));
                continue;
            }

            if (effect.Kind == RecoveryTransactionEffectKind.Debit) recoveredDebit = checked(recoveredDebit + effect.AmountMinorUnits);
            if (effect.Kind == RecoveryTransactionEffectKind.Credit) recoveredCredit = checked(recoveredCredit + effect.AmountMinorUnits);

            if (!expected.TryGetValue(key, out var expectedEffect))
            {
                var code = transactions.ContainsKey(effect.TransactionId)
                    ? "uncommitted-or-post-boundary-effect"
                    : "unknown-transaction-effect";
                issues.Add(new(code, effect.TransactionId, effect.EffectId));
            }
            else if (expectedEffect.Kind != effect.Kind ||
                     !string.Equals(expectedEffect.Target, effect.Target, StringComparison.Ordinal) ||
                     expectedEffect.AmountMinorUnits != effect.AmountMinorUnits)
            {
                issues.Add(new("recovered-effect-mismatch", effect.TransactionId, effect.EffectId));
            }
        }

        foreach (var key in expected.Keys)
            if (!recovered.ContainsKey(key)) issues.Add(new("missing-committed-effect", key.TransactionId, key.EffectId));

        if (recoveredDebit != recoveredCredit)
            issues.Add(new("recovered-ledger-unbalanced", string.Empty, null));

        return new(issues.Count == 0, committedCount, expected.Count, recovered.Count,
            expectedDebit, expectedCredit, recoveredDebit, recoveredCredit, issues);
    }

    private static bool CommittedAtBoundary(RecoveryBoundaryTransaction transaction, DateTimeOffset boundary) =>
        transaction.Outcome == RecoveryTransactionOutcome.Committed &&
        transaction.CompletedAt is { } completedAt && completedAt <= boundary;

    private static bool Valid(RecoveryTransactionEffect effect) =>
        !string.IsNullOrWhiteSpace(effect.EffectId) && !string.IsNullOrWhiteSpace(effect.Target) &&
        (effect.Kind is RecoveryTransactionEffectKind.Debit or RecoveryTransactionEffectKind.Credit
            ? effect.AmountMinorUnits > 0
            : effect.AmountMinorUnits == 0);

    private static bool Valid(RecoveredTransactionEffect effect) =>
        !string.IsNullOrWhiteSpace(effect.TransactionId) && !string.IsNullOrWhiteSpace(effect.EffectId) &&
        !string.IsNullOrWhiteSpace(effect.Target) &&
        (effect.Kind is RecoveryTransactionEffectKind.Debit or RecoveryTransactionEffectKind.Credit
            ? effect.AmountMinorUnits > 0
            : effect.AmountMinorUnits == 0);

    private readonly record struct EffectKey(string TransactionId, string EffectId);
}
