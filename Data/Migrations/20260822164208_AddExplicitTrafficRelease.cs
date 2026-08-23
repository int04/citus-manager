using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExplicitTrafficRelease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TrafficReleaseBindingHash",
                table: "RestoreRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TrafficReleaseChallengeActorId",
                table: "RestoreRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TrafficReleaseChallengeExpiresAt",
                table: "RestoreRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TrafficReleaseChallengeHash",
                table: "RestoreRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TrafficReleaseChallengeUsedAt",
                table: "RestoreRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TrafficReleaseId",
                table: "RestoreRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TrafficReleaseIntentJson",
                table: "RestoreRuns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TrafficReleaseRecoveryRequired",
                table: "RestoreRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TrafficReleaseVersion",
                table: "RestoreRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TrafficReleasedAt",
                table: "RestoreRuns",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TrafficReleaseBindingHash",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseChallengeActorId",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseChallengeExpiresAt",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseChallengeHash",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseChallengeUsedAt",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseId",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseIntentJson",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseRecoveryRequired",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleaseVersion",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleasedAt",
                table: "RestoreRuns");
        }
    }
}
