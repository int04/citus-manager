using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPhysicalRestoreOrchestratorBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RestoreAuthorizationKeyId",
                table: "BackupAgentRegistrations",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RestoreAuthorizationKeyVersion",
                table: "BackupAgentRegistrations",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RestoreAuthorizationKeyId",
                table: "BackupAgentRegistrations");

            migrationBuilder.DropColumn(
                name: "RestoreAuthorizationKeyVersion",
                table: "BackupAgentRegistrations");
        }
    }
}
