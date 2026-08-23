using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CitusManager.Tests;

public sealed class LegacyBackupBackfillMigrationTests
{
    [Fact]
    public void BackfillMigration_FollowsRecoverySchemaAndUsesStableEnumValues()
    {
        using var context = CreateContext();
        var migrations = context.Database.GetMigrations().ToArray();
        var schemaIndex = Array.FindIndex(migrations,
            migration => migration.EndsWith("_AddClusterBackupRecoverySchema", StringComparison.Ordinal));
        var backfillIndex = Array.FindIndex(migrations,
            migration => migration.EndsWith("_BackfillLegacyBackupRuns", StringComparison.Ordinal));

        Assert.True(schemaIndex >= 0);
        Assert.Equal(schemaIndex + 1, backfillIndex);
        Assert.Equal(0, (int)BackupEngine.LogicalPortable);
        Assert.Equal(0, (int)BackupOperationKind.LogicalExport);
        Assert.Equal(0, (int)BackupConsistencyClass.BestEffortLogical);
        Assert.Equal(0, (int)BackupRestorability.Unknown);
        Assert.Equal(2, (int)BackupRestorability.ArtifactValidated);
        Assert.Equal(3, (int)BackupRestorability.RecoverySetValidated);
    }

    [Fact]
    public void BackfillSql_PromotesOnlyCommittedAndValidatedSuccessfulLegacyArtifacts()
    {
        var sql = GenerateBackfillSql();

        Assert.Contains("UPDATE \"BackupRuns\" AS b", sql, StringComparison.Ordinal);
        Assert.Contains("\"Engine\" = 0", sql, StringComparison.Ordinal);
        Assert.Contains("\"OperationKind\" = 0", sql, StringComparison.Ordinal);
        Assert.Contains("\"ConsistencyClass\" = 0", sql, StringComparison.Ordinal);
        Assert.Contains("b.\"Status\" IN (3, 4)", sql, StringComparison.Ordinal);
        Assert.Contains("NULLIF(BTRIM(b.\"ManifestJson\"), '') IS NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("NULLIF(BTRIM(b.\"ManifestHmac\"), '') IS NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("NULLIF(BTRIM(b.\"ArchiveSha256\"), '') IS NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("b.\"ArchiveBytes\" > 0", sql, StringComparison.Ordinal);
        Assert.Contains("b.\"ObjectCount\" > 0", sql, StringComparison.Ordinal);
        Assert.Contains("FROM \"BackupDestinationCopies\" AS c", sql, StringComparison.Ordinal);
        Assert.Contains("c.\"Status\" = 2", sql, StringComparison.Ordinal);
        Assert.Contains("c.\"ManifestCommitted\" = TRUE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FROM \"BackupRunSteps\" AS s", sql, StringComparison.Ordinal);
        Assert.Contains("s.\"Sequence\" = 5", sql, StringComparison.Ordinal);
        Assert.Contains("s.\"Name\" = 'Validating'", sql, StringComparison.Ordinal);
        Assert.Contains("s.\"Status\" = 'Succeeded'", sql, StringComparison.Ordinal);
        Assert.Contains("THEN 2", sql, StringComparison.Ordinal);
        Assert.Contains("ELSE 0", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BackfillSql_FailsClosedForConsistencyAndNeverClaimsRecoverySetValidation()
    {
        var sql = GenerateBackfillSql();

        Assert.DoesNotContain("ApplicationConsistent", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("THEN 3", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Restorability\" = 3", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"RecoverySetComplete\" = TRUE", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static string GenerateBackfillSql()
    {
        using var context = CreateContext();
        var migrations = context.Database.GetMigrations().ToArray();
        var migration = Assert.Single(migrations,
            id => id.EndsWith("_BackfillLegacyBackupRuns", StringComparison.Ordinal));
        var index = Array.IndexOf(migrations, migration);
        Assert.True(index > 0);

        return context.GetService<IMigrator>().GenerateScript(
            migrations[index - 1], migration, MigrationsSqlGenerationOptions.Idempotent);
    }

    private static ControlDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseNpgsql("Host=localhost;Database=br0103_model;Username=model;Password=model")
            .Options;
        return new ControlDbContext(options);
    }
}
