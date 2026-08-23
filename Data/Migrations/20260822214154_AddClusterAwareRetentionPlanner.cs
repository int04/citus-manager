using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddClusterAwareRetentionPlanner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RecoveryPointProtections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RecoveryPointId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReleasedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReleaseReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryPointProtections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecoveryPointProtections_ClusterRecoveryPoints_RecoveryPoin~",
                        column: x => x.RecoveryPointId,
                        principalTable: "ClusterRecoveryPoints",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RecoveryRetentionPolicies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Stanza = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    ManagementMode = table.Column<int>(type: "integer", nullable: false),
                    MinimumPoints = table.Column<int>(type: "integer", nullable: false),
                    MaximumAgeDays = table.Column<int>(type: "integer", nullable: false),
                    ManagerExpirationEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PolicyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryRetentionPolicies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecoveryRetentionPolicies_Clusters_ClusterId",
                        column: x => x.ClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RecoveryRetentionPolicies_PhysicalRepositoryProfiles_Reposi~",
                        column: x => x.RepositoryProfileId,
                        principalTable: "PhysicalRepositoryProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RecoveryRetentionPlans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PolicyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Stanza = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    PlanJson = table.Column<string>(type: "text", nullable: false),
                    PlanHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    InventoryFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    FirstApprovedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    SecondApprovedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthorizationHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MutationFencedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SafeErrorCode = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryRetentionPlans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecoveryRetentionPlans_RecoveryRetentionPolicies_PolicyId",
                        column: x => x.PolicyId,
                        principalTable: "RecoveryRetentionPolicies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryPointProtections_RecoveryPointId_Kind_ReleasedAt",
                table: "RecoveryPointProtections",
                columns: new[] { "RecoveryPointId", "Kind", "ReleasedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryRetentionPlans_PlanHash",
                table: "RecoveryRetentionPlans",
                column: "PlanHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryRetentionPlans_PolicyId",
                table: "RecoveryRetentionPlans",
                column: "PolicyId");

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryRetentionPlans_RepositoryId_Stanza_Status",
                table: "RecoveryRetentionPlans",
                columns: new[] { "RepositoryId", "Stanza", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryRetentionPolicies_ClusterId_RepositoryProfileId_Rep~",
                table: "RecoveryRetentionPolicies",
                columns: new[] { "ClusterId", "RepositoryProfileId", "RepositoryId", "Stanza", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryRetentionPolicies_RepositoryProfileId",
                table: "RecoveryRetentionPolicies",
                column: "RepositoryProfileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecoveryPointProtections");

            migrationBuilder.DropTable(
                name: "RecoveryRetentionPlans");

            migrationBuilder.DropTable(
                name: "RecoveryRetentionPolicies");
        }
    }
}
