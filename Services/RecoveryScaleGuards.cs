namespace CitusManager.Services;

/// <summary>Shared, deterministic scale limits used by recovery orchestration and its acceptance harness.</summary>
internal static class RecoveryScaleGuards
{
    internal const int MaximumMandatoryGroups = 1_000;
    internal const int MaximumApiNodes = 1_000;
    internal const int MaximumManifestBytes = 8 * 1024 * 1024;
    internal static readonly TimeSpan MinimumProgressWriteInterval = TimeSpan.FromSeconds(2);

    internal static bool ShouldPersistProgress(DateTimeOffset? lastWrite, DateTimeOffset now,
        long previousBytes, long nextBytes, string? previousPhase = null, string? nextPhase = null) =>
        !string.Equals(previousPhase, nextPhase, StringComparison.Ordinal) ||
        lastWrite is null || now - lastWrite.Value >= MinimumProgressWriteInterval;

    internal static void RequireMonotonicProgress(long previousBytes, long nextBytes, long? nextTotalBytes)
    {
        if (nextBytes < previousBytes || nextBytes < 0 || nextTotalBytes < nextBytes)
            throw new InvalidOperationException("Agent progress must be non-negative and monotonic.");
    }

    internal static void RequireBoundedNodeCount(int count)
    {
        if (count is < 1 or > MaximumMandatoryGroups)
            throw new InvalidOperationException("Recovery topology exceeds the mandatory-group safety bound.");
    }

    internal static async Task<RecoveryTopologyInspectionResult> InspectTopologyAsync<TNode>(
        IReadOnlyList<TNode> nodes, bool includePairwiseDeepCheck,
        Func<TNode, CancellationToken, Task> inspectNode,
        Func<TNode, TNode, CancellationToken, Task> inspectPair,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(inspectNode);
        ArgumentNullException.ThrowIfNull(inspectPair);
        RequireBoundedNodeCount(nodes.Count);
        var nodeChecks = 0;
        foreach (var node in nodes)
        {
            await inspectNode(node, cancellationToken);
            nodeChecks++;
        }
        var pairChecks = 0;
        if (includePairwiseDeepCheck)
            for (var left = 0; left < nodes.Count; left++)
                for (var right = 0; right < nodes.Count; right++)
                {
                    if (left == right) continue;
                    await inspectPair(nodes[left], nodes[right], cancellationToken);
                    pairChecks++;
                }
        return new(nodeChecks, pairChecks, includePairwiseDeepCheck);
    }
}

internal sealed record RecoveryTopologyInspectionResult(int NodeChecks, int PairChecks, bool DeepCheckExecuted);
