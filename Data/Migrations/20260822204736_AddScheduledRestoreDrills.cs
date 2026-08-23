using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduledRestoreDrills : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LastRestoreDrillReportSha256",
                table: "ClusterRecoveryPoints",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastRestoreDrillRunId",
                table: "ClusterRecoveryPoints",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastRestoreDrillAt",
                table: "BackupRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastRestoreDrillReportSha256",
                table: "BackupRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastRestoreDrillRunId",
                table: "BackupRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RestoreDrillEnvironmentProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProfileVersion = table.Column<int>(type: "integer", nullable: false),
                    SourceClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Engine = table.Column<int>(type: "integer", nullable: false),
                    BackupRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecoveryPointId = table.Column<Guid>(type: "uuid", nullable: true),
                    ManifestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TopologyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EnginePlanJson = table.Column<string>(type: "text", nullable: false),
                    NetworkIsolated = table.Column<bool>(type: "boolean", nullable: false),
                    CleanupAdapter = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    CleanupConfigurationProfileId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    AcknowledgedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ScheduleUnit = table.Column<int>(type: "integer", nullable: false),
                    ScheduleInterval = table.Column<int>(type: "integer", nullable: false),
                    MinuteOfHour = table.Column<int>(type: "integer", nullable: false),
                    RunAtLocalTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    RunOnDayOfWeek = table.Column<int>(type: "integer", nullable: false),
                    RunOnDayOfMonth = table.Column<int>(type: "integer", nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NextRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastScheduledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MaxEvidenceAgeDays = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestoreDrillEnvironmentProfiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RestoreDrillEnvironmentProfiles_Clusters_SourceClusterId",
                        column: x => x.SourceClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RestoreDrillEnvironmentProfiles_Clusters_TargetClusterId",
                        column: x => x.TargetClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RestoreDrillRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileVersion = table.Column<int>(type: "integer", nullable: false),
                    SourceClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Engine = table.Column<int>(type: "integer", nullable: false),
                    BackupRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecoveryPointId = table.Column<Guid>(type: "uuid", nullable: true),
                    ManifestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TopologyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EnginePlanJson = table.Column<string>(type: "text", nullable: false),
                    EnginePlanSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CleanupAdapter = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    CleanupConfigurationProfileId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RestoreRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CleanupStatus = table.Column<int>(type: "integer", nullable: false),
                    CurrentPhase = table.Column<string>(type: "text", nullable: false),
                    ScheduledFor = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MutationStarted = table.Column<bool>(type: "boolean", nullable: false),
                    ValidationPassed = table.Column<bool>(type: "boolean", nullable: false),
                    EngineResultJson = table.Column<string>(type: "text", nullable: true),
                    EngineResultSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PendingFailureCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    PendingCancellation = table.Column<bool>(type: "boolean", nullable: false),
                    CleanupRequestJson = table.Column<string>(type: "text", nullable: true),
                    CleanupRequestSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CleanupEvidenceJson = table.Column<string>(type: "text", nullable: true),
                    CleanupEvidenceSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReportJson = table.Column<string>(type: "text", nullable: true),
                    ReportSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SafeErrorCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    LeaseOwner = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestoreDrillRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RestoreDrillRuns_RestoreDrillEnvironmentProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "RestoreDrillEnvironmentProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RestoreDrillRuns_RestoreRuns_RestoreRunId",
                        column: x => x.RestoreRunId,
                        principalTable: "RestoreRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RestoreDrillResources",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RestoreDrillRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceType = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ProviderResourceId = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    OwnershipToken = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    IdempotencyToken = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DeleteConfirmed = table.Column<bool>(type: "boolean", nullable: false),
                    SafeErrorCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestoreDrillResources", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RestoreDrillResources_RestoreDrillRuns_RestoreDrillRunId",
                        column: x => x.RestoreDrillRunId,
                        principalTable: "RestoreDrillRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillEnvironmentProfiles_IsEnabled_NextRunAt",
                table: "RestoreDrillEnvironmentProfiles",
                columns: new[] { "IsEnabled", "NextRunAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillEnvironmentProfiles_SourceClusterId_TargetClust~",
                table: "RestoreDrillEnvironmentProfiles",
                columns: new[] { "SourceClusterId", "TargetClusterId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillEnvironmentProfiles_TargetClusterId",
                table: "RestoreDrillEnvironmentProfiles",
                column: "TargetClusterId");

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillResources_IdempotencyToken",
                table: "RestoreDrillResources",
                column: "IdempotencyToken",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillResources_RestoreDrillRunId_ResourceType_Provid~",
                table: "RestoreDrillResources",
                columns: new[] { "RestoreDrillRunId", "ResourceType", "ProviderResourceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillRuns_ProfileId_ScheduledFor",
                table: "RestoreDrillRuns",
                columns: new[] { "ProfileId", "ScheduledFor" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillRuns_RestoreRunId",
                table: "RestoreDrillRuns",
                column: "RestoreRunId");

            migrationBuilder.CreateIndex(
                name: "IX_RestoreDrillRuns_Status_LeaseExpiresAt",
                table: "RestoreDrillRuns",
                columns: new[] { "Status", "LeaseExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RestoreDrillResources");

            migrationBuilder.DropTable(
                name: "RestoreDrillRuns");

            migrationBuilder.DropTable(
                name: "RestoreDrillEnvironmentProfiles");

            migrationBuilder.DropColumn(
                name: "LastRestoreDrillReportSha256",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "LastRestoreDrillRunId",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "LastRestoreDrillAt",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "LastRestoreDrillReportSha256",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "LastRestoreDrillRunId",
                table: "BackupRuns");
        }
    }
}
