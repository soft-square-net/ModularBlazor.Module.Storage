using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.MySql
{
    /// <inheritdoc />
    public partial class DeepTierAndCosts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeepBucket",
                table: "storage_placement_settings",
                type: "varchar(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepConnection",
                table: "storage_placement_settings",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepPrefix",
                table: "storage_placement_settings",
                type: "varchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepBucket",
                table: "storage_folder_placements",
                type: "varchar(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepConnection",
                table: "storage_folder_placements",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeepPrefix",
                table: "storage_folder_placements",
                type: "varchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestoreRequired",
                table: "storage_blobs",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "storage_price_entries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    Provider = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Tier = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Currency = table.Column<string>(type: "varchar(3)", maxLength: 3, nullable: false),
                    StoragePerGbMonth = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreBulkPerGb = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreStandardPerGb = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreExpeditedPerGb = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    RestoreRequestsPer1000 = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    Note = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedBy = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_price_entries", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "storage_restore_requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    ItemId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    BlobKey = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Speed = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Days = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Provider = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    UnitId = table.Column<Guid>(type: "char(36)", nullable: true),
                    CollectionId = table.Column<Guid>(type: "char(36)", nullable: true),
                    RequestedBy = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Reason = table.Column<string>(type: "varchar(300)", maxLength: 300, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    ReadyAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    AvailableUntil = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    LastCheckedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    NotifiedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    Detail = table.Column<string>(type: "varchar(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_restore_requests", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "storage_usage_snapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    Day = table.Column<int>(type: "int", nullable: false),
                    ScopeKind = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    ScopeId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    Tier = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Provider = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    Objects = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_usage_snapshots", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_storage_price_entries_TenantId",
                table: "storage_price_entries",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_price_entries_TenantId_Provider_Tier",
                table: "storage_price_entries",
                columns: new[] { "TenantId", "Provider", "Tier" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_storage_restore_requests_BlobKey",
                table: "storage_restore_requests",
                column: "BlobKey");

            migrationBuilder.CreateIndex(
                name: "IX_storage_restore_requests_ItemId",
                table: "storage_restore_requests",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_restore_requests_TenantId",
                table: "storage_restore_requests",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_restore_requests_TenantId_Status",
                table: "storage_restore_requests",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_storage_usage_snapshots_TenantId",
                table: "storage_usage_snapshots",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_usage_snapshots_TenantId_Day",
                table: "storage_usage_snapshots",
                columns: new[] { "TenantId", "Day" });

            migrationBuilder.CreateIndex(
                name: "IX_storage_usage_snapshots_TenantId_Day_ScopeKind_ScopeId_Tier_~",
                table: "storage_usage_snapshots",
                columns: new[] { "TenantId", "Day", "ScopeKind", "ScopeId", "Tier", "Provider" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_price_entries");

            migrationBuilder.DropTable(
                name: "storage_restore_requests");

            migrationBuilder.DropTable(
                name: "storage_usage_snapshots");

            migrationBuilder.DropColumn(
                name: "DeepBucket",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "DeepConnection",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "DeepPrefix",
                table: "storage_placement_settings");

            migrationBuilder.DropColumn(
                name: "DeepBucket",
                table: "storage_folder_placements");

            migrationBuilder.DropColumn(
                name: "DeepConnection",
                table: "storage_folder_placements");

            migrationBuilder.DropColumn(
                name: "DeepPrefix",
                table: "storage_folder_placements");

            migrationBuilder.DropColumn(
                name: "RestoreRequired",
                table: "storage_blobs");
        }
    }
}
