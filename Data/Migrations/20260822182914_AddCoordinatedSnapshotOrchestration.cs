using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCoordinatedSnapshotOrchestration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SnapshotOrchestrationRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BackupRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TopologyFingerprint = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    PlanJson = table.Column<string>(type: "text", nullable: false),
                    PlanInputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    ManifestPath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ManifestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SafeError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SnapshotOrchestrationRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SnapshotOrchestrationRuns_BackupRuns_BackupRunId",
                        column: x => x.BackupRunId,
                        principalTable: "BackupRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SnapshotOrchestrationRuns_Clusters_ClusterId",
                        column: x => x.ClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SnapshotCreateAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SnapshotOrchestrationRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: false),
                    CitusNodeId = table.Column<long>(type: "bigint", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsistencyGroupId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestToken = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PreparedJson = table.Column<string>(type: "text", nullable: false),
                    AcknowledgementJson = table.Column<string>(type: "text", nullable: true),
                    ObservationJson = table.Column<string>(type: "text", nullable: true),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    PreparedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreateAttemptFencedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SafeError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SnapshotCreateAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SnapshotCreateAttempts_SnapshotOrchestrationRuns_SnapshotOr~",
                        column: x => x.SnapshotOrchestrationRunId,
                        principalTable: "SnapshotOrchestrationRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotCreateAttempts_RequestToken",
                table: "SnapshotCreateAttempts",
                column: "RequestToken",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotCreateAttempts_SnapshotOrchestrationRunId_CitusGrou~",
                table: "SnapshotCreateAttempts",
                columns: new[] { "SnapshotOrchestrationRunId", "CitusGroupId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotOrchestrationRuns_BackupRunId",
                table: "SnapshotOrchestrationRuns",
                column: "BackupRunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotOrchestrationRuns_ClusterId_Phase",
                table: "SnapshotOrchestrationRuns",
                columns: new[] { "ClusterId", "Phase" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SnapshotCreateAttempts");

            migrationBuilder.DropTable(
                name: "SnapshotOrchestrationRuns");
        }
    }
}
