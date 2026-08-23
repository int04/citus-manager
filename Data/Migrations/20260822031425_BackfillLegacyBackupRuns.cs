using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class BackfillLegacyBackupRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Legacy BackupExecution only produced coordinator logical exports. It had no
            // write-quiesce integration, so ApplicationConsistent cannot prove quiesced
            // cluster semantics and every legacy row remains BestEffortLogical.
            //
            // A legacy artifact is promoted only when all durable evidence agrees:
            // the run reached a successful terminal state, its signed manifest/archive
            // identity is present, at least one destination still has a committed
            // successful copy, and the old pg_restore-list validation phase succeeded.
            migrationBuilder.Sql(
                """
                UPDATE "BackupRuns" AS b
                SET "Engine" = 0,
                    "OperationKind" = 0,
                    "ConsistencyClass" = 0,
                    "Restorability" = CASE
                        WHEN b."Status" IN (3, 4)
                         AND NULLIF(BTRIM(b."ManifestJson"), '') IS NOT NULL
                         AND NULLIF(BTRIM(b."ManifestHmac"), '') IS NOT NULL
                         AND NULLIF(BTRIM(b."ArchiveSha256"), '') IS NOT NULL
                         AND b."ArchiveBytes" > 0
                         AND b."ObjectCount" > 0
                         AND EXISTS (
                             SELECT 1
                             FROM "BackupDestinationCopies" AS c
                             WHERE c."BackupRunId" = b."Id"
                               AND c."Status" = 2
                               AND c."ManifestCommitted" = TRUE)
                         AND EXISTS (
                             SELECT 1
                             FROM "BackupRunSteps" AS s
                             WHERE s."BackupRunId" = b."Id"
                               AND s."Sequence" = 5
                               AND s."Name" = 'Validating'
                               AND s."Status" = 'Succeeded')
                        THEN 2
                        ELSE 0
                    END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Data-only evidence classification is intentionally not reversed. Once newer
            // runs exist, no durable marker can distinguish rows changed by this migration;
            // resetting them would destroy valid restorability evidence during downgrade.
        }
    }
}
