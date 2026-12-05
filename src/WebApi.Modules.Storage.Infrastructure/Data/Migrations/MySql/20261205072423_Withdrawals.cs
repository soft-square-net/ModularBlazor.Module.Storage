using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Migrations.MySql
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
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    FileVersion = table.Column<int>(type: "int", nullable: true),
                    Reason = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Note = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: true),
                    ThroughVersion = table.Column<int>(type: "int", nullable: false),
                    By = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false),
                    At = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ReinstatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    ReinstatedBy = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: true),
                    ItemId = table.Column<Guid>(type: "char(36)", nullable: false)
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
                })
                .Annotation("MySQL:Charset", "utf8mb4");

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
