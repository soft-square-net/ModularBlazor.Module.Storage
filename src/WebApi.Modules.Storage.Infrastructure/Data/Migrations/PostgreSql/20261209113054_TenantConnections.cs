using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class TenantConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArchiveBucket",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchiveConnection",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchivePrefix",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolBucket",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolConnection",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolPrefix",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "connection_settings",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ServiceUrl = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    Region = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    ForcePathStyle = table.Column<bool>(type: "boolean", nullable: false),
                    PublicUrl = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    StorageClass = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    AccessKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SecretRef = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RoleArn = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    ExternalId = table.Column<string>(type: "character varying(1224)", maxLength: 1224, nullable: true),
                    KeyVersion = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RotatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_connection_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_connection_settings_TenantId",
                schema: "storage",
                table: "connection_settings",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_connection_settings_TenantId_Name",
                schema: "storage",
                table: "connection_settings",
                columns: new[] { "TenantId", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "connection_settings",
                schema: "storage");

            migrationBuilder.DropColumn(
                name: "ArchiveBucket",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "ArchiveConnection",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "ArchivePrefix",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "CoolBucket",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "CoolConnection",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "CoolPrefix",
                schema: "storage",
                table: "placement_settings");
        }
    }
}
