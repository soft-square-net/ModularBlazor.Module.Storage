using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class Renditions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "FocalX",
                schema: "storage",
                table: "items",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FocalY",
                schema: "storage",
                table: "items",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Height",
                schema: "storage",
                table: "blobs",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Width",
                schema: "storage",
                table: "blobs",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "renditions",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Location = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_renditions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_renditions_CheckedAt",
                schema: "storage",
                table: "renditions",
                column: "CheckedAt");

            migrationBuilder.CreateIndex(
                name: "IX_renditions_TenantId",
                schema: "storage",
                table: "renditions",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "renditions",
                schema: "storage");

            migrationBuilder.DropColumn(
                name: "FocalX",
                schema: "storage",
                table: "items");

            migrationBuilder.DropColumn(
                name: "FocalY",
                schema: "storage",
                table: "items");

            migrationBuilder.DropColumn(
                name: "Height",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "Width",
                schema: "storage",
                table: "blobs");
        }
    }
}
