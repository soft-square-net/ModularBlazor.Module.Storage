using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.Oracle
{
    /// <inheritdoc />
    public partial class ArchivePlumbing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PlacementId",
                table: "storage_uploads",
                type: "RAW(16)",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FixityCheckedAt",
                table: "storage_blobs",
                type: "TIMESTAMP(7) WITH TIME ZONE",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FixityError",
                table: "storage_blobs",
                type: "NVARCHAR2(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HashedAt",
                table: "storage_blobs",
                type: "TIMESTAMP(7) WITH TIME ZONE",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PlacementId",
                table: "storage_blobs",
                type: "RAW(16)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sha256",
                table: "storage_blobs",
                type: "NVARCHAR2(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "storage_folder_placements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    FolderId = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    Connection = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Bucket = table.Column<string>(type: "NVARCHAR2(63)", maxLength: 63, nullable: true),
                    Prefix = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: true),
                    CoolConnection = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: true),
                    CoolBucket = table.Column<string>(type: "NVARCHAR2(63)", maxLength: 63, nullable: true),
                    CoolPrefix = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: true),
                    ArchiveConnection = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: true),
                    ArchiveBucket = table.Column<string>(type: "NVARCHAR2(63)", maxLength: 63, nullable: true),
                    ArchivePrefix = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    UpdatedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    Version = table.Column<int>(type: "NUMBER(10)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_folder_placements", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "storage_import_jobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    TicketId = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    Status = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    SourceTenant = table.Column<string>(type: "NVARCHAR2(100)", maxLength: 100, nullable: false),
                    SourceItemId = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    SourceVersion = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    FileName = table.Column<string>(type: "NVARCHAR2(255)", maxLength: 255, nullable: false),
                    ContentType = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: false),
                    Size = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    Sha256 = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Ticket = table.Column<string>(type: "NCLOB", maxLength: 8000, nullable: true),
                    FolderId = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    Conflict = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    UnitId = table.Column<Guid>(type: "RAW(16)", nullable: true),
                    RequestedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    Mode = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: true),
                    ItemId = table.Column<Guid>(type: "RAW(16)", nullable: true),
                    Attempts = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    LastError = table.Column<string>(type: "NVARCHAR2(300)", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: true),
                    Version = table.Column<int>(type: "NUMBER(10)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_import_jobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_storage_uploads_PlacementId",
                table: "storage_uploads",
                column: "PlacementId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_blobs_FixityCheckedAt",
                table: "storage_blobs",
                column: "FixityCheckedAt");

            migrationBuilder.CreateIndex(
                name: "IX_storage_blobs_PlacementId",
                table: "storage_blobs",
                column: "PlacementId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_blobs_Sha256",
                table: "storage_blobs",
                column: "Sha256");

            migrationBuilder.CreateIndex(
                name: "IX_storage_folder_placements_TenantId",
                table: "storage_folder_placements",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_folder_placements_TenantId_FolderId",
                table: "storage_folder_placements",
                columns: new[] { "TenantId", "FolderId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_storage_import_jobs_TenantId",
                table: "storage_import_jobs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_import_jobs_TenantId_Status",
                table: "storage_import_jobs",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_storage_import_jobs_TenantId_TicketId",
                table: "storage_import_jobs",
                columns: new[] { "TenantId", "TicketId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_folder_placements");

            migrationBuilder.DropTable(
                name: "storage_import_jobs");

            migrationBuilder.DropIndex(
                name: "IX_storage_uploads_PlacementId",
                table: "storage_uploads");

            migrationBuilder.DropIndex(
                name: "IX_storage_blobs_FixityCheckedAt",
                table: "storage_blobs");

            migrationBuilder.DropIndex(
                name: "IX_storage_blobs_PlacementId",
                table: "storage_blobs");

            migrationBuilder.DropIndex(
                name: "IX_storage_blobs_Sha256",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "PlacementId",
                table: "storage_uploads");

            migrationBuilder.DropColumn(
                name: "FixityCheckedAt",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "FixityError",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "HashedAt",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "PlacementId",
                table: "storage_blobs");

            migrationBuilder.DropColumn(
                name: "Sha256",
                table: "storage_blobs");
        }
    }
}
