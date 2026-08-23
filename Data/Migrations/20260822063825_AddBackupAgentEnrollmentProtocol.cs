using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBackupAgentEnrollmentProtocol : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BackupAgentEnrollmentTokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentEnrollmentTokens", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BackupAgentRequestNonces",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    NonceHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentRequestNonces", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupAgentRequestNonces_BackupAgentRegistrations_AgentId",
                        column: x => x.AgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentEnrollmentTokens_ExpiresAt_UsedAt_RevokedAt",
                table: "BackupAgentEnrollmentTokens",
                columns: new[] { "ExpiresAt", "UsedAt", "RevokedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentEnrollmentTokens_TokenHash",
                table: "BackupAgentEnrollmentTokens",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentRequestNonces_AgentId_NonceHash",
                table: "BackupAgentRequestNonces",
                columns: new[] { "AgentId", "NonceHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentRequestNonces_ExpiresAt",
                table: "BackupAgentRequestNonces",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BackupAgentEnrollmentTokens");

            migrationBuilder.DropTable(
                name: "BackupAgentRequestNonces");
        }
    }
}
