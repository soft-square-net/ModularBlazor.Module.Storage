using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.MySql
{
    /// <inheritdoc />
    public partial class HoldsTiersAndIntegration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Moves",
                table: "storage_blobs",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TargetTier",
                table: "storage_blobs",
                type: "varchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Tier",
                table: "storage_blobs",
                type: "varchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Hot");

            migrationBuilder.AddColumn<DateTime>(
                name: "TierChangedAt",
                table: "storage_blobs",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "storage_holds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "char(36)", nullable: false),
                    FileVersion = table.Column<int>(type: "int", nullable: true),
                    Owner = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    Reference = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    Legal = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreatedBy = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_holds", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "storage_integration_inbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    Type = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Source = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false),
                    ProcessedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_integration_inbox", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "storage_integration_outbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    Type = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    TenantId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    Envelope = table.Column<string>(type: "longtext", nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    SentAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    LastError = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_integration_outbox", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_storage_blobs_TargetTier",
                table: "storage_blobs",
                column: "TargetTier");

            migrationBuilder.CreateIndex(
                name: "IX_storage_holds_ItemId",
                table: "storage_holds",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_holds_Owner_Reference",
                table: "storage_holds",
                columns: new[] { "Owner", "Reference" });

            migrationBuilder.CreateIndex(
                name: "IX_storage_holds_TenantId",
                table: "storage_holds",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_integration_inbox_ProcessedAt",
                table: "storage_integration_inbox",
                column: "ProcessedAt");

            migrationBuilder.CreateIndex(
                name: "IX_storage_integration_outbox_SentAt_OccurredAt",
                table: "storage_integration_outbox",
                columns: new[] { "SentAt", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_holds");

            migrationBuilder.DropTable(
                name: "storage_integration_inbox");

            migrationBuilder.DropTable(
                name: "storage_integration_outbox");

            migrationBuilder.DropIndex(
                name: "IX_storage_blobs_TargetTier",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "Moves",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "TargetTier",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "Tier",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "TierChangedAt",
                table: "storage_blobs");
        }
    }
}
