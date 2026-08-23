using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPhysicalBackupSchedulerLease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PhysicalBackupLeases",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ResourceKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    OwnerRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerInstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AcquiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PhysicalBackupLeases", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalBackupLeases_OwnerRunId_ExpiresAt",
                table: "PhysicalBackupLeases",
                columns: new[] { "OwnerRunId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalBackupLeases_ResourceKey",
                table: "PhysicalBackupLeases",
                column: "ResourceKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PhysicalBackupLeases");
        }
    }
}
