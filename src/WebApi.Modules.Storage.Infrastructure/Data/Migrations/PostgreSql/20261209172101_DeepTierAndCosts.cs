using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class DeepTierAndCosts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeepBucket",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepConnection",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepPrefix",
                schema: "storage",
                table: "placement_settings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepBucket",
                schema: "storage",
                table: "folder_placements",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepConnection",
                schema: "storage",
                table: "folder_placements",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepPrefix",
                schema: "storage",
                table: "folder_placements",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestoreRequired",
                schema: "storage",
                table: "blobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "price_entries",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Tier = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    StoragePerGbMonth = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreBulkPerGb = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreStandardPerGb = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreExpeditedPerGb = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreRequestsPer1000 = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    Note = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_price_entries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "restore_requests",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    BlobKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Speed = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Days = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    UnitId = table.Column<Guid>(type: "uuid", nullable: true),
                    CollectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReadyAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AvailableUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NotifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Detail = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_restore_requests", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "usage_snapshots",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Day = table.Column<int>(type: "integer", nullable: false),
                    ScopeKind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ScopeId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Tier = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    Objects = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_usage_snapshots", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_price_entries_TenantId",
                schema: "storage",
                table: "price_entries",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_price_entries_TenantId_Provider_Tier",
                schema: "storage",
                table: "price_entries",
                columns: new[] { "TenantId", "Provider", "Tier" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_restore_requests_BlobKey",
                schema: "storage",
                table: "restore_requests",
                column: "BlobKey");

            migrationBuilder.CreateIndex(
                name: "IX_restore_requests_ItemId",
                schema: "storage",
                table: "restore_requests",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_restore_requests_TenantId",
                schema: "storage",
                table: "restore_requests",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_restore_requests_TenantId_Status",
                schema: "storage",
                table: "restore_requests",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_usage_snapshots_TenantId",
                schema: "storage",
                table: "usage_snapshots",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_usage_snapshots_TenantId_Day",
                schema: "storage",
                table: "usage_snapshots",
                columns: new[] { "TenantId", "Day" });

            migrationBuilder.CreateIndex(
                name: "IX_usage_snapshots_TenantId_Day_ScopeKind_ScopeId_Tier_Provider",
                schema: "storage",
                table: "usage_snapshots",
                columns: new[] { "TenantId", "Day", "ScopeKind", "ScopeId", "Tier", "Provider" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "price_entries",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "restore_requests",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "usage_snapshots",
                schema: "storage");

            migrationBuilder.DropColumn(
                name: "DeepBucket",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "DeepConnection",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "DeepPrefix",
                schema: "storage",
                table: "placement_settings");

            migrationBuilder.DropColumn(
                name: "DeepBucket",
                schema: "storage",
                table: "folder_placements");

            migrationBuilder.DropColumn(
                name: "DeepConnection",
                schema: "storage",
                table: "folder_placements");

            migrationBuilder.DropColumn(
                name: "DeepPrefix",
                schema: "storage",
                table: "folder_placements");

            migrationBuilder.DropColumn(
                name: "RestoreRequired",
                schema: "storage",
                table: "blobs");
        }
    }
}
