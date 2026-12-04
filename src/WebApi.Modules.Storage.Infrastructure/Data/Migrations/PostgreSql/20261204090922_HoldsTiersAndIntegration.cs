using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class HoldsTiersAndIntegration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Moves",
                schema: "storage",
                table: "blobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TargetTier",
                schema: "storage",
                table: "blobs",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Tier",
                schema: "storage",
                table: "blobs",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Hot");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TierChangedAt",
                schema: "storage",
                table: "blobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "holds",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileVersion = table.Column<int>(type: "integer", nullable: true),
                    Owner = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Reference = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Legal = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_holds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "integration_inbox",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_inbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "integration_outbox",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Envelope = table.Column<string>(type: "text", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_integration_outbox", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_blobs_TargetTier",
                schema: "storage",
                table: "blobs",
                column: "TargetTier");

            migrationBuilder.CreateIndex(
                name: "IX_holds_ItemId",
                schema: "storage",
                table: "holds",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_holds_Owner_Reference",
                schema: "storage",
                table: "holds",
                columns: new[] { "Owner", "Reference" });

            migrationBuilder.CreateIndex(
                name: "IX_holds_TenantId",
                schema: "storage",
                table: "holds",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_integration_inbox_ProcessedAt",
                schema: "storage",
                table: "integration_inbox",
                column: "ProcessedAt");

            migrationBuilder.CreateIndex(
                name: "IX_integration_outbox_SentAt_OccurredAt",
                schema: "storage",
                table: "integration_outbox",
                columns: new[] { "SentAt", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "holds",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "integration_inbox",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "integration_outbox",
                schema: "storage");

            migrationBuilder.DropIndex(
                name: "IX_blobs_TargetTier",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "Moves",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "TargetTier",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "Tier",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "TierChangedAt",
                schema: "storage",
                table: "blobs");
        }
    }
}
