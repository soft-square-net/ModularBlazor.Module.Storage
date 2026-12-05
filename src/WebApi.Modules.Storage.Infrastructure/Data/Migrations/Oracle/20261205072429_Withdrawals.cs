using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Migrations.Oracle
{
    /// <inheritdoc />
    public partial class Withdrawals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "file_withdrawals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    FileVersion = table.Column<int>(type: "NUMBER(10)", nullable: true),
                    Reason = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    Note = table.Column<string>(type: "NVARCHAR2(1000)", maxLength: 1000, nullable: true),
                    ThroughVersion = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    By = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    ReinstatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: true),
                    ReinstatedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: true),
                    ItemId = table.Column<Guid>(type: "RAW(16)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_withdrawals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_file_withdrawals_storage_items_ItemId",
                        column: x => x.ItemId,
                        principalTable: "storage_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_file_withdrawals_ItemId",
                table: "file_withdrawals",
                column: "ItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "file_withdrawals");
        }
    }
}
