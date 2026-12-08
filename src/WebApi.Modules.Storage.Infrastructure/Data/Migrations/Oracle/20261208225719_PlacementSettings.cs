using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.Oracle
{
    /// <inheritdoc />
    public partial class PlacementSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "storage_placement_settings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Connection = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: true),
                    Bucket = table.Column<string>(type: "NVARCHAR2(63)", maxLength: 63, nullable: true),
                    Prefix = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: true),
                    Quota = table.Column<long>(type: "NUMBER(19)", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    UpdatedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_placement_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_storage_placement_settings_TenantId",
                table: "storage_placement_settings",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_placement_settings");
        }
    }
}
