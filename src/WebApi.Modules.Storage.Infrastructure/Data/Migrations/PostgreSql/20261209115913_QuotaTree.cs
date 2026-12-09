using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class QuotaTree : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "UnitId",
                schema: "storage",
                table: "uploads",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UnitId",
                schema: "storage",
                table: "items",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "quota_nodes",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    UnitPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ParentScope = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Limit = table.Column<long>(type: "bigint", nullable: true),
                    Mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    MayBorrow = table.Column<bool>(type: "boolean", nullable: false),
                    DefaultUserLimit = table.Column<long>(type: "bigint", nullable: true),
                    WarnAt = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    OverAllocated = table.Column<bool>(type: "boolean", nullable: false),
                    Enforce = table.Column<bool>(type: "boolean", nullable: true),
                    SetAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SetBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_quota_nodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "quota_runs",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    By = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Fixed = table.Column<bool>(type: "boolean", nullable: false),
                    VersionsCounted = table.Column<long>(type: "bigint", nullable: false),
                    BytesCounted = table.Column<long>(type: "bigint", nullable: false),
                    Drifted = table.Column<int>(type: "integer", nullable: false),
                    Detail = table.Column<string>(type: "character varying(1800)", maxLength: 1800, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_quota_runs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "usage_counters",
                schema: "storage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Used = table.Column<long>(type: "bigint", nullable: false),
                    Pending = table.Column<long>(type: "bigint", nullable: false),
                    Files = table.Column<long>(type: "bigint", nullable: false),
                    Announced = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_usage_counters", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_items_TenantId_UnitId",
                schema: "storage",
                table: "items",
                columns: new[] { "TenantId", "UnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_quota_nodes_TenantId",
                schema: "storage",
                table: "quota_nodes",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_quota_nodes_TenantId_Scope",
                schema: "storage",
                table: "quota_nodes",
                columns: new[] { "TenantId", "Scope" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_quota_runs_TenantId",
                schema: "storage",
                table: "quota_runs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_quota_runs_TenantId_At",
                schema: "storage",
                table: "quota_runs",
                columns: new[] { "TenantId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_usage_counters_TenantId",
                schema: "storage",
                table: "usage_counters",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_usage_counters_TenantId_Scope",
                schema: "storage",
                table: "usage_counters",
                columns: new[] { "TenantId", "Scope" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "quota_nodes",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "quota_runs",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "usage_counters",
                schema: "storage");

            migrationBuilder.DropIndex(
                name: "IX_items_TenantId_UnitId",
                schema: "storage",
                table: "items");

            migrationBuilder.DropColumn(
                name: "UnitId",
                schema: "storage",
                table: "uploads");

            migrationBuilder.DropColumn(
                name: "UnitId",
                schema: "storage",
                table: "items");
        }
    }
}
