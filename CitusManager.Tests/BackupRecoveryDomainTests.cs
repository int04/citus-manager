using CitusManager.Domain;
using Xunit;

namespace CitusManager.Tests;

public sealed class BackupRecoveryDomainTests
{
    [Fact]
    public void LegacyPolicyDefaults_ToLogicalDisabledAndConservativeSettings()
    {
        var policy = new ClusterBackupPolicy();

        Assert.False(policy.IsEnabled);
        Assert.Equal(BackupEngine.LogicalPortable, policy.Engine);
        Assert.Equal(LogicalArtifactMode.CustomStream, policy.LogicalArtifactMode);
        Assert.Equal(LogicalConsistencyMode.OnlineBestEffort, policy.LogicalConsistencyMode);
        Assert.Equal(BackupSourcePreference.PrimaryOnly, policy.SourcePreference);
        Assert.Null(policy.PhysicalRepositoryProfileId);
        Assert.Null(policy.SnapshotProviderProfileId);
        Assert.False(policy.ScheduledRestoreDrillEnabled);
    }

    [Fact]
    public void ProviderProfiles_DefaultToUnconfiguredDisabledAndExternallyManaged()
    {
        var physical = new PhysicalRepositoryProfile();
        var snapshot = new SnapshotProviderProfile();

        Assert.False(physical.IsEnabled);
        Assert.Empty(physical.Provider);
        Assert.Empty(physical.RepositoryId);
        Assert.Equal(RepositoryManagementMode.ExternalRetention, physical.ManagementMode);
        Assert.True(physical.RequiredEncryption);
        Assert.Null(physical.MinimumProviderVersion);

        Assert.False(snapshot.IsEnabled);
        Assert.Empty(snapshot.Provider);
        Assert.Null(snapshot.ConfigurationProfileId);
    }

    [Fact]
    public void NewBackupRun_DoesNotInferRestorabilityFromExecutionStatus()
    {
        var run = new BackupRun { PolicySnapshotJson = "{}", Status = BackupRunStatus.Succeeded };

        Assert.Equal(BackupEngine.LogicalPortable, run.Engine);
        Assert.Equal(BackupOperationKind.LogicalExport, run.OperationKind);
        Assert.Equal(BackupConsistencyClass.BestEffortLogical, run.ConsistencyClass);
        Assert.Equal(BackupRestorability.Unknown, run.Restorability);
        Assert.False(run.RecoverySetComplete);
        Assert.Equal(0, run.MandatoryNodeGroupCount);
        Assert.Equal(0, run.CompletedMandatoryNodeGroupCount);
    }

    [Fact]
    public void NewRecoveryEvidence_DefaultsToUnknownAndUncovered()
    {
        var point = new ClusterRecoveryPoint();

        Assert.Equal(BackupRestorability.Unknown, point.Restorability);
        Assert.Equal(BackupEngine.LogicalPortable, point.Engine);
        Assert.Equal(BackupConsistencyClass.BestEffortLogical, point.ConsistencyClass);
        Assert.Equal(0, point.MandatoryGroupCount);
        Assert.Equal(0, point.CoveredGroupCount);
        Assert.Empty(point.ManifestJson);
    }

    [Fact]
    public void NodeAndArtifactDefaults_DoNotClaimSuccessOrRestoreRequirement()
    {
        var node = new BackupRunNode();
        var artifact = new BackupArtifact();

        Assert.Equal(NodeOperationStatus.Pending, node.Status);
        Assert.Equal(BackupArtifactKind.LogicalArchive, artifact.Kind);
        Assert.False(artifact.RequiredForRestore);
    }

    [Fact]
    public void NewRestoreRun_DefaultsToLegacyLogicalWithoutSafetyAcknowledgements()
    {
        var restore = new RestoreRun();

        Assert.Equal(BackupEngine.LogicalPortable, restore.Engine);
        Assert.Null(restore.RecoveryPointId);
        Assert.Null(restore.RestorePlanJson);
        Assert.Null(restore.RestorePlanHash);
        Assert.False(restore.NetworkIsolationAcknowledged);
        Assert.False(restore.DestructiveActionAcknowledged);
        Assert.False(restore.AllNodesReachedTarget);
        Assert.False(restore.TrafficReleased);
    }

    [Fact]
    public void EnumZeroValues_AreBackwardSafeDefaults()
    {
        Assert.Equal(BackupEngine.LogicalPortable, default);
        Assert.Equal(BackupOperationKind.LogicalExport, default);
        Assert.Equal(BackupConsistencyClass.BestEffortLogical, default);
        Assert.Equal(BackupRestorability.Unknown, default);
        Assert.Equal(NodeOperationStatus.Pending, default);
        Assert.Equal(PhysicalBackupType.Full, default);
        Assert.Equal(BackupSourcePreference.PrimaryOnly, default);
    }

    [Fact]
    public void RecoveryEnums_ExposeDistinctExecutionAndEvidenceStates()
    {
        Assert.Equal(
            ["LogicalPortable", "PhysicalPitr", "CoordinatedSnapshot"],
            Enum.GetNames<BackupEngine>());
        Assert.Equal(
            ["Unknown", "Incomplete", "ArtifactValidated", "RecoverySetValidated", "RestoreDrillPassed", "Invalid", "Expired"],
            Enum.GetNames<BackupRestorability>());
        Assert.Equal(
            ["Pending", "Leased", "Running", "WaitingForWal", "Succeeded", "Failed", "Cancelled", "Orphaned"],
            Enum.GetNames<NodeOperationStatus>());

        Assert.Equal(typeof(BackupRunStatus), typeof(BackupRun).GetProperty(nameof(BackupRun.Status))!.PropertyType);
        Assert.Equal(typeof(BackupRestorability), typeof(BackupRun).GetProperty(nameof(BackupRun.Restorability))!.PropertyType);
    }

    [Fact]
    public void AgentJobContract_IsTypedAndHasNoArbitraryCommandProperty()
    {
        var properties = typeof(BackupAgentJob).GetProperties().Select(property => property.Name).ToArray();

        Assert.Contains(nameof(BackupAgentJob.Operation), properties);
        Assert.Contains(nameof(BackupAgentJob.PayloadSchemaVersion), properties);
        Assert.DoesNotContain("Command", properties);
        Assert.DoesNotContain("CommandText", properties);
    }

    [Fact]
    public void Br0102TableList_HasDomainEntityFoundation()
    {
        Type[] entityTypes =
        [
            typeof(BackupRunNode),
            typeof(BackupArtifact),
            typeof(NodeBackupSet),
            typeof(ClusterRecoveryPoint),
            typeof(ClusterRecoveryPointNode),
            typeof(RestoreRunNode),
            typeof(BackupAgentRegistration),
            typeof(BackupAgentInstance),
            typeof(BackupAgentJob),
            typeof(BackupAgentJobAttempt),
            typeof(PhysicalRepositoryProfile),
            typeof(SnapshotProviderProfile)
        ];

        Assert.Equal(12, entityTypes.Distinct().Count());
    }
}
