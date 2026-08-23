using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRecoveryObservability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ActiveObservationCount",
                table: "Alerts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("""
                WITH ranked AS (
                    SELECT "Id", ROW_NUMBER() OVER (PARTITION BY "ClusterId", "Fingerprint" ORDER BY "LastSeenAt" DESC, "Id" DESC) AS rn
                    FROM "Alerts" WHERE "State" <> 2
                )
                UPDATE "Alerts" AS a SET "State" = 2, "ResolvedAt" = COALESCE(a."ResolvedAt", a."LastSeenAt")
                FROM ranked AS r WHERE a."Id" = r."Id" AND r.rn > 1;
                """);

            migrationBuilder.AddColumn<string>(
                name: "EvidenceCode",
                table: "Alerts",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "RecoveryObservationCount",
                table: "Alerts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_ClusterId_Fingerprint",
                table: "Alerts",
                columns: new[] { "ClusterId", "Fingerprint" },
                unique: true,
                filter: "\"State\" <> 2");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Alerts_ClusterId_Fingerprint",
                table: "Alerts");

            migrationBuilder.DropColumn(
                name: "ActiveObservationCount",
                table: "Alerts");

            migrationBuilder.DropColumn(
                name: "EvidenceCode",
                table: "Alerts");

            migrationBuilder.DropColumn(
                name: "RecoveryObservationCount",
                table: "Alerts");
        }
    }
}
