using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPhysicalProviderReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Origin",
                table: "NodeBackupSets",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "NodeBackupSetReconciliationObservations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    NodeBackupSetId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExistsAtProvider = table.Column<bool>(type: "boolean", nullable: false),
                    SystemIdentifierDrifted = table.Column<bool>(type: "boolean", nullable: false),
                    TimelineDrifted = table.Column<bool>(type: "boolean", nullable: false),
                    PostgresMajorDrifted = table.Column<bool>(type: "boolean", nullable: false),
                    ArchiveRangeChanged = table.Column<bool>(type: "boolean", nullable: false),
                    WalRangeChanged = table.Column<bool>(type: "boolean", nullable: false),
                    WalGapDetected = table.Column<bool>(type: "boolean", nullable: false),
                    ObservedSystemIdentifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ObservedTimelineId = table.Column<int>(type: "integer", nullable: false),
                    ObservedPostgresMajor = table.Column<int>(type: "integer", nullable: false),
                    ArchiveStart = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ArchiveStop = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LsnStart = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    LsnStop = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ProviderObservationJson = table.Column<string>(type: "text", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NodeBackupSetReconciliationObservations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NodeBackupSetReconciliationObservations_NodeBackupSets_Node~",
                        column: x => x.NodeBackupSetId,
                        principalTable: "NodeBackupSets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PhysicalReconciliationScopeStates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderRepositoryId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ProviderStanza = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    LastAttemptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSucceededAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PhysicalReconciliationScopeStates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NodeBackupSetReconciliationObservations_ExistsAtProvider_Ob~",
                table: "NodeBackupSetReconciliationObservations",
                columns: new[] { "ExistsAtProvider", "ObservedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NodeBackupSetReconciliationObservations_NodeBackupSetId_Obs~",
                table: "NodeBackupSetReconciliationObservations",
                columns: new[] { "NodeBackupSetId", "ObservedAt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalReconciliationScopeStates_ClusterId_CitusGroupId_Pr~",
                table: "PhysicalReconciliationScopeStates",
                columns: new[] { "ClusterId", "CitusGroupId", "Provider", "ProviderRepositoryId", "ProviderStanza" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalReconciliationScopeStates_NextAttemptAt_LastAttempt~",
                table: "PhysicalReconciliationScopeStates",
                columns: new[] { "NextAttemptAt", "LastAttemptedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NodeBackupSetReconciliationObservations");

            migrationBuilder.DropTable(
                name: "PhysicalReconciliationScopeStates");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "NodeBackupSets");
        }
    }
}
