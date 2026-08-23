using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CitusManager.Tests;

public sealed class BackupRecoverySchemaTests
{
    private static readonly Type[] RequiredEntityTypes =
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

    [Fact]
    public void FreshDatabaseModel_ContainsRequiredRecoveryTablesAndDeliberateAgentEvidenceTables()
    {
        using var context = CreateContext();
        var model = context.Model;

        foreach (var entityType in RequiredEntityTypes)
        {
            var entity = model.FindEntityType(entityType);
            Assert.NotNull(entity);
            Assert.Equal(entityType.Name + "s", entity!.GetTableName());
        }

        Assert.NotNull(model.FindEntityType(typeof(BackupAgentCertificate)));
        Assert.NotNull(model.FindEntityType(typeof(BackupAgentHeartbeat)));

        var createSql = context.Database.GenerateCreateScript();
        foreach (var entityType in RequiredEntityTypes)
        {
            Assert.Contains($"CREATE TABLE \"{entityType.Name}s\"", createSql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Model_EnforcesIdentityUniquenessLeaseIndexesAndConcurrencyTokens()
    {
        using var context = CreateContext();

        AssertUniqueIndex(context, typeof(BackupRunNode), nameof(BackupRunNode.BackupRunId), nameof(BackupRunNode.CitusGroupId));
        AssertUniqueIndex(context, typeof(NodeBackupSet), nameof(NodeBackupSet.Provider), nameof(NodeBackupSet.ProviderRepositoryId), nameof(NodeBackupSet.ProviderStanza), nameof(NodeBackupSet.ProviderBackupSetId));
        AssertUniqueIndex(context, typeof(ClusterRecoveryPoint), nameof(ClusterRecoveryPoint.ClusterId), nameof(ClusterRecoveryPoint.Name));
        AssertUniqueIndex(context, typeof(RestoreRunNode), nameof(RestoreRunNode.RestoreRunId), nameof(RestoreRunNode.CitusGroupId));

        AssertIndex(context, typeof(BackupAgentJob), nameof(BackupAgentJob.Status), nameof(BackupAgentJob.LeaseExpiresAt));
        AssertIndex(context, typeof(BackupAgentJob), nameof(BackupAgentJob.AgentId), nameof(BackupAgentJob.Status), nameof(BackupAgentJob.LeaseExpiresAt));
        AssertIndex(context, typeof(BackupRunNode), nameof(BackupRunNode.BackupRunId), nameof(BackupRunNode.Status));
        AssertIndex(context, typeof(RestoreRunNode), nameof(RestoreRunNode.RestoreRunId), nameof(RestoreRunNode.Status));

        foreach (var (entityType, propertyName) in new[]
        {
            (typeof(BackupRunNode), nameof(BackupRunNode.Version)),
            (typeof(RestoreRunNode), nameof(RestoreRunNode.Version)),
            (typeof(BackupAgentJob), nameof(BackupAgentJob.Version)),
            (typeof(PhysicalRepositoryProfile), nameof(PhysicalRepositoryProfile.Version)),
            (typeof(SnapshotProviderProfile), nameof(SnapshotProviderProfile.Version))
        })
        {
            Assert.True(context.Model.FindEntityType(entityType)!.FindProperty(propertyName)!.IsConcurrencyToken);
        }
    }

    [Fact]
    public void Model_RestrictsDeletionOfRecoveryAndAgentEvidence()
    {
        using var context = CreateContext();

        AssertForeignKeyDeleteBehavior<ClusterRecoveryPoint, BackupRun>(context, DeleteBehavior.Restrict);
        AssertForeignKeyDeleteBehavior<ClusterRecoveryPointNode, NodeBackupSet>(context, DeleteBehavior.Restrict);
        AssertForeignKeyDeleteBehavior<RestoreRunNode, NodeBackupSet>(context, DeleteBehavior.Restrict);
        AssertForeignKeyDeleteBehavior<BackupAgentCertificate, BackupAgentRegistration>(context, DeleteBehavior.Restrict);
        AssertForeignKeyDeleteBehavior<BackupAgentHeartbeat, BackupAgentRegistration>(context, DeleteBehavior.Restrict);
        AssertForeignKeyDeleteBehavior<BackupAgentJobAttempt, BackupAgentJob>(context, DeleteBehavior.Restrict);
    }

    [Fact]
    public void UpgradeMigration_IsAdditiveAndKeepsLegacyRowsFailClosed()
    {
        using var context = CreateContext();
        var migrations = context.Database.GetMigrations().ToArray();
        var migration = Assert.Single(migrations, id => id.EndsWith("_AddClusterBackupRecoverySchema", StringComparison.Ordinal));
        var migrationIndex = Array.IndexOf(migrations, migration);
        Assert.True(migrationIndex > 0);
        var previous = migrations[migrationIndex - 1];
        var migrator = context.GetService<IMigrator>();
        var sql = migrator.GenerateScript(previous, migration, MigrationsSqlGenerationOptions.Idempotent);

        Assert.Contains("CREATE TABLE \"BackupRunNodes\"", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"ClusterRecoveryPoints\"", sql, StringComparison.Ordinal);
        Assert.Contains("ADD \"Restorability\" integer NOT NULL DEFAULT 0", sql, StringComparison.Ordinal);
        Assert.Contains("ADD \"RecoverySetComplete\" boolean NOT NULL DEFAULT FALSE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ADD \"TrafficReleased\" boolean NOT NULL DEFAULT FALSE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE \"BackupRuns\"", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RecoverySetValidated", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static ControlDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseNpgsql("Host=localhost;Database=br0102_model;Username=model;Password=model")
            .Options;
        return new ControlDbContext(options);
    }

    private static void AssertUniqueIndex(ControlDbContext context, Type entityType, params string[] properties)
    {
        var index = Assert.Single(context.Model.FindEntityType(entityType)!.GetIndexes(),
            candidate => candidate.Properties.Select(property => property.Name).SequenceEqual(properties));
        Assert.True(index.IsUnique);
    }

    private static void AssertIndex(ControlDbContext context, Type entityType, params string[] properties)
    {
        Assert.Contains(context.Model.FindEntityType(entityType)!.GetIndexes(),
            candidate => candidate.Properties.Select(property => property.Name).SequenceEqual(properties));
    }

    private static void AssertForeignKeyDeleteBehavior<TDependent, TPrincipal>(ControlDbContext context, DeleteBehavior expected)
    {
        var foreignKey = Assert.Single(context.Model.FindEntityType(typeof(TDependent))!.GetForeignKeys(),
            candidate => candidate.PrincipalEntityType.ClrType == typeof(TPrincipal));
        Assert.Equal(expected, foreignKey.DeleteBehavior);
    }
}
