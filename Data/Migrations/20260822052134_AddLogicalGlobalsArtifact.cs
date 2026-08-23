using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLogicalGlobalsArtifact : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GlobalsConflictPolicy",
                table: "RestoreRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "RestoreGlobals",
                table: "RestoreRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IncludeGlobals",
                table: "ClusterBackupPolicies",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IncludeRolePasswords",
                table: "ClusterBackupPolicies",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GlobalsConflictPolicy",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "RestoreGlobals",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "IncludeGlobals",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "IncludeRolePasswords",
                table: "ClusterBackupPolicies");
        }
    }
}
