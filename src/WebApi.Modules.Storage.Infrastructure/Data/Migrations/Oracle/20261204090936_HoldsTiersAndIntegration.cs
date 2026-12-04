using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.Oracle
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
                type: "NUMBER(10)",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TargetTier",
                table: "storage_blobs",
                type: "NVARCHAR2(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Tier",
                table: "storage_blobs",
                type: "NVARCHAR2(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Hot");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TierChangedAt",
                table: "storage_blobs",
                type: "TIMESTAMP(7) WITH TIME ZONE",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "storage_holds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    FileVersion = table.Column<int>(type: "NUMBER(10)", nullable: true),
                    Owner = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Reference = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "NVARCHAR2(500)", maxLength: 500, nullable: true),
                    Legal = table.Column<bool>(type: "BOOLEAN", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    CreatedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_holds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "storage_integration_inbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    Type = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: false),
                    Source = table.Column<string>(type: "NVARCHAR2(100)", maxLength: 100, nullable: false),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_integration_inbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "storage_integration_outbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    Type = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Envelope = table.Column<string>(type: "NVARCHAR2(2000)", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: true),
                    Attempts = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    LastError = table.Column<string>(type: "NVARCHAR2(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_integration_outbox", x => x.Id);
                });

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
