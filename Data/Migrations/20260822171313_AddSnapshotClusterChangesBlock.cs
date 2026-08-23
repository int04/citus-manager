using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSnapshotClusterChangesBlock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SnapshotBlockEmergencyChallenges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    StatusHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConfirmationHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SnapshotBlockEmergencyChallenges", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SnapshotBlockOperations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerInstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    RequestorPid = table.Column<int>(type: "integer", nullable: true),
                    WorkerPid = table.Column<int>(type: "integer", nullable: true),
                    BlockStartTime = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    TimeoutMilliseconds = table.Column<int>(type: "integer", nullable: false),
                    NodeCount = table.Column<int>(type: "integer", nullable: true),
                    HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeadlineAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    SafeError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SnapshotBlockOperations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SnapshotBlockOperations_Clusters_ClusterId",
                        column: x => x.ClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotBlockEmergencyChallenges_ClusterId_ExpiresAt",
                table: "SnapshotBlockEmergencyChallenges",
                columns: new[] { "ClusterId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotBlockOperations_ClusterId_Phase",
                table: "SnapshotBlockOperations",
                columns: new[] { "ClusterId", "Phase" });

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotBlockOperations_ClusterId_RunId",
                table: "SnapshotBlockOperations",
                columns: new[] { "ClusterId", "RunId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SnapshotBlockEmergencyChallenges");

            migrationBuilder.DropTable(
                name: "SnapshotBlockOperations");
        }
    }
}
