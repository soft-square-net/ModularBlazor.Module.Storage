using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.MySql
{
    /// <inheritdoc />
    public partial class Renditions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "FocalX",
                table: "storage_items",
                type: "double",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FocalY",
                table: "storage_items",
                type: "double",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Height",
                table: "storage_blobs",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Width",
                table: "storage_blobs",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "storage_renditions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "varchar(250)", maxLength: 250, nullable: false),
                    TenantId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Version = table.Column<string>(type: "varchar(12)", maxLength: 12, nullable: false),
                    Location = table.Column<string>(type: "varchar(300)", maxLength: 300, nullable: true),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_renditions", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_storage_renditions_CheckedAt",
                table: "storage_renditions",
                column: "CheckedAt");

            migrationBuilder.CreateIndex(
                name: "IX_storage_renditions_TenantId",
                table: "storage_renditions",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_renditions");

            migrationBuilder.DropColumn(
                name: "FocalX",
                table: "storage_items");

            migrationBuilder.DropColumn(
                name: "FocalY",
                table: "storage_items");

            migrationBuilder.DropColumn(
                name: "Height",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "Width",
                table: "storage_blobs");
        }
    }
}
