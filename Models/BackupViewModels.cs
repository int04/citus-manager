using CitusManager.Contracts;
using CitusManager.Services;

namespace CitusManager.Models;

public sealed record BackupClusterViewModel(BackupClusterPageResponse Page,
    IReadOnlyList<RecoveryFeatureState> FeatureStates);
