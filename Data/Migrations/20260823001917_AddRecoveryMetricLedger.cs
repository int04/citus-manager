using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRecoveryMetricLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "BackupRunNodeId",
                table: "BackupAgentJobs",
                type: "bigint",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "BackupAgentJobs"
                SET "BackupRunNodeId" = (("PayloadJson"::jsonb)->>'backupRunNodeId')::bigint
                WHERE "Operation" = 4
                  AND ("PayloadJson"::jsonb)->>'backupRunNodeId' ~ '^[1-9][0-9]*$';
                """);

            migrationBuilder.CreateTable(
                name: "RecoveryMetricAggregates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SeriesKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ComponentClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    Suffix = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LabelsJson = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Value = table.Column<double>(type: "double precision", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryMetricAggregates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RecoveryMetricObservations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SourceKey = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceNodeId = table.Column<long>(type: "bigint", nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Engine = table.Column<int>(type: "integer", nullable: false),
                    Operation = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: true),
                    BackupType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    DurationSeconds = table.Column<double>(type: "double precision", nullable: true),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AppliedToAggregates = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryMetricObservations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RecoverySweepCursors",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    LastClusterId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoverySweepCursors", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobs_Operation_BackupRunNodeId_IssuedAt",
                table: "BackupAgentJobs",
                columns: new[] { "Operation", "BackupRunNodeId", "IssuedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryMetricAggregates_ComponentClusterId_SeriesKey",
                table: "RecoveryMetricAggregates",
                columns: new[] { "ComponentClusterId", "SeriesKey" });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryMetricAggregates_SeriesKey",
                table: "RecoveryMetricAggregates",
                column: "SeriesKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryMetricObservations_ClusterId_AppliedToAggregates_Id",
                table: "RecoveryMetricObservations",
                columns: new[] { "ClusterId", "AppliedToAggregates", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryMetricObservations_Kind_ClusterId_CitusGroupId",
                table: "RecoveryMetricObservations",
                columns: new[] { "Kind", "ClusterId", "CitusGroupId" });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryMetricObservations_Kind_SourceId_SourceNodeId",
                table: "RecoveryMetricObservations",
                columns: new[] { "Kind", "SourceId", "SourceNodeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryMetricObservations_SourceKey",
                table: "RecoveryMetricObservations",
                column: "SourceKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecoveryMetricAggregates");

            migrationBuilder.DropTable(
                name: "RecoveryMetricObservations");

            migrationBuilder.DropTable(
                name: "RecoverySweepCursors");

            migrationBuilder.DropIndex(
                name: "IX_BackupAgentJobs_Operation_BackupRunNodeId_IssuedAt",
                table: "BackupAgentJobs");

            migrationBuilder.DropColumn(
                name: "BackupRunNodeId",
                table: "BackupAgentJobs");
        }
    }
}
