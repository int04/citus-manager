using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRecoveryPointReconciliationStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastReconciledAt",
                table: "ClusterRecoveryPoints",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextReconcileAt",
                table: "ClusterRecoveryPoints",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReconciliationDegraded",
                table: "ClusterRecoveryPoints",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ReconciliationEvidenceJson",
                table: "ClusterRecoveryPoints",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReconciliationFailureCount",
                table: "ClusterRecoveryPoints",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ReconciliationReason",
                table: "ClusterRecoveryPoints",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "ClusterRecoveryPoints",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastReconciledAt",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "NextReconcileAt",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "ReconciliationDegraded",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "ReconciliationEvidenceJson",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "ReconciliationFailureCount",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "ReconciliationReason",
                table: "ClusterRecoveryPoints");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "ClusterRecoveryPoints");
        }
    }
}
