using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddImmutablePhysicalRestorePlan : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfirmationChallengeExpiresAt",
                table: "RestoreRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConfirmationChallengeHash",
                table: "RestoreRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfirmationChallengeUsedAt",
                table: "RestoreRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PlanRequestId",
                table: "RestoreRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlanScopeKey",
                table: "RestoreRuns",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRuns_PlanRequestId",
                table: "RestoreRuns",
                column: "PlanRequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRuns_PlanScopeKey",
                table: "RestoreRuns",
                column: "PlanScopeKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RestoreRuns_PlanRequestId",
                table: "RestoreRuns");

            migrationBuilder.DropIndex(
                name: "IX_RestoreRuns_PlanScopeKey",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "ConfirmationChallengeExpiresAt",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "ConfirmationChallengeHash",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "ConfirmationChallengeUsedAt",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "PlanRequestId",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "PlanScopeKey",
                table: "RestoreRuns");
        }
    }
}
