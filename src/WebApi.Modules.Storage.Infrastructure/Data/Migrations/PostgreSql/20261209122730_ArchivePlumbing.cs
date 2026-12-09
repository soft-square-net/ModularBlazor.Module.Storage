using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class ArchivePlumbing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PlacementId",
                schema: "storage",
                table: "uploads",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FixityCheckedAt",
                schema: "storage",
                table: "blobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FixityError",
                schema: "storage",
                table: "blobs",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HashedAt",
                schema: "storage",
                table: "blobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PlacementId",
                schema: "storage",
                table: "blobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Sha256",
                schema: "storage",
                table: "blobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "folder_placements",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FolderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Connection = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Bucket = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true),
                    Prefix = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CoolConnection = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CoolBucket = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true),
                    CoolPrefix = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ArchiveConnection = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ArchiveBucket = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true),
                    ArchivePrefix = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_folder_placements", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "import_jobs",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TicketId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SourceTenant = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    SourceItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceVersion = table.Column<int>(type: "integer", nullable: false),
                    FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Ticket = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    FolderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Conflict = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    UnitId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_jobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_uploads_PlacementId",
                schema: "storage",
                table: "uploads",
                column: "PlacementId");

            migrationBuilder.CreateIndex(
                name: "IX_blobs_FixityCheckedAt",
                schema: "storage",
                table: "blobs",
                column: "FixityCheckedAt");

            migrationBuilder.CreateIndex(
                name: "IX_blobs_PlacementId",
                schema: "storage",
                table: "blobs",
                column: "PlacementId");

            migrationBuilder.CreateIndex(
                name: "IX_blobs_Sha256",
                schema: "storage",
                table: "blobs",
                column: "Sha256");

            migrationBuilder.CreateIndex(
                name: "IX_folder_placements_TenantId",
                schema: "storage",
                table: "folder_placements",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_folder_placements_TenantId_FolderId",
                schema: "storage",
                table: "folder_placements",
                columns: new[] { "TenantId", "FolderId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_TenantId",
                schema: "storage",
                table: "import_jobs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_TenantId_Status",
                schema: "storage",
                table: "import_jobs",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_TenantId_TicketId",
                schema: "storage",
                table: "import_jobs",
                columns: new[] { "TenantId", "TicketId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "folder_placements",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "import_jobs",
                schema: "storage");

            migrationBuilder.DropIndex(
                name: "IX_uploads_PlacementId",
                schema: "storage",
                table: "uploads");

            migrationBuilder.DropIndex(
                name: "IX_blobs_FixityCheckedAt",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropIndex(
                name: "IX_blobs_PlacementId",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropIndex(
                name: "IX_blobs_Sha256",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "PlacementId",
                schema: "storage",
                table: "uploads");

            migrationBuilder.DropColumn(
                name: "FixityCheckedAt",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "FixityError",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "HashedAt",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "PlacementId",
                schema: "storage",
                table: "blobs");

            migrationBuilder.DropColumn(
                name: "Sha256",
                schema: "storage",
                table: "blobs");
        }
    }
}
