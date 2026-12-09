using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.Oracle
{
    /// <inheritdoc />
    public partial class TenantConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArchiveBucket",
                table: "storage_placement_settings",
                type: "NVARCHAR2(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchiveConnection",
                table: "storage_placement_settings",
                type: "NVARCHAR2(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchivePrefix",
                table: "storage_placement_settings",
                type: "NVARCHAR2(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolBucket",
                table: "storage_placement_settings",
                type: "NVARCHAR2(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolConnection",
                table: "storage_placement_settings",
                type: "NVARCHAR2(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolPrefix",
                table: "storage_placement_settings",
                type: "NVARCHAR2(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "storage_connection_settings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "NVARCHAR2(40)", maxLength: 40, nullable: false),
                    Provider = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    ServiceUrl = table.Column<string>(type: "NVARCHAR2(300)", maxLength: 300, nullable: true),
                    Region = table.Column<string>(type: "NVARCHAR2(40)", maxLength: 40, nullable: true),
                    ForcePathStyle = table.Column<bool>(type: "BOOLEAN", nullable: false),
                    PublicUrl = table.Column<string>(type: "NVARCHAR2(300)", maxLength: 300, nullable: true),
                    StorageClass = table.Column<string>(type: "NVARCHAR2(30)", maxLength: 30, nullable: true),
                    Mode = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    AccessKey = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: true),
                    SecretRef = table.Column<string>(type: "NVARCHAR2(2000)", maxLength: 2000, nullable: true),
                    RoleArn = table.Column<string>(type: "NCLOB", maxLength: 2048, nullable: true),
                    ExternalId = table.Column<string>(type: "NVARCHAR2(1224)", maxLength: 1224, nullable: true),
                    KeyVersion = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    CreatedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    UpdatedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    RotatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_connection_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_storage_connection_settings_TenantId",
                table: "storage_connection_settings",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_connection_settings_TenantId_Name",
                table: "storage_connection_settings",
                columns: new[] { "TenantId", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_connection_settings");

            migrationBuilder.DropColumn(
                name: "ArchiveBucket",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "ArchiveConnection",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "ArchivePrefix",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "CoolBucket",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "CoolConnection",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "CoolPrefix",
                table: "storage_placement_settings");
        }
    }
}
