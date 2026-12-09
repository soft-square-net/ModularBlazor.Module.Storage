using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.Oracle
{
    /// <inheritdoc />
    public partial class QuotaTree : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "UnitId",
                table: "storage_uploads",
                type: "RAW(16)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UnitId",
                table: "storage_items",
                type: "RAW(16)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "storage_quota_nodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "NVARCHAR2(160)", maxLength: 160, nullable: false),
                    Kind = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: false),
                    UnitPath = table.Column<string>(type: "NVARCHAR2(1000)", maxLength: 1000, nullable: true),
                    ParentScope = table.Column<string>(type: "NVARCHAR2(160)", maxLength: 160, nullable: true),
                    Limit = table.Column<long>(type: "NUMBER(19)", nullable: true),
                    Mode = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    MayBorrow = table.Column<bool>(type: "BOOLEAN", nullable: false),
                    DefaultUserLimit = table.Column<long>(type: "NUMBER(19)", nullable: true),
                    WarnAt = table.Column<string>(type: "NVARCHAR2(40)", maxLength: 40, nullable: false),
                    OverAllocated = table.Column<bool>(type: "BOOLEAN", nullable: false),
                    Enforce = table.Column<bool>(type: "BOOLEAN", nullable: true),
                    SetAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    SetBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    Version = table.Column<int>(type: "NUMBER(10)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_quota_nodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "storage_quota_runs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    By = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    Fixed = table.Column<bool>(type: "BOOLEAN", nullable: false),
                    VersionsCounted = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    BytesCounted = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    Drifted = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    Detail = table.Column<string>(type: "NVARCHAR2(1800)", maxLength: 1800, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_quota_runs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "storage_usage_counters",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "NVARCHAR2(160)", maxLength: 160, nullable: false),
                    Used = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    Pending = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    Files = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    Announced = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_usage_counters", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_storage_items_TenantId_UnitId",
                table: "storage_items",
                columns: new[] { "TenantId", "UnitId" });

            migrationBuilder.CreateIndex(
                name: "IX_storage_quota_nodes_TenantId",
                table: "storage_quota_nodes",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_quota_nodes_TenantId_Scope",
                table: "storage_quota_nodes",
                columns: new[] { "TenantId", "Scope" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_storage_quota_runs_TenantId",
                table: "storage_quota_runs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_quota_runs_TenantId_At",
                table: "storage_quota_runs",
                columns: new[] { "TenantId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_storage_usage_counters_TenantId",
                table: "storage_usage_counters",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_usage_counters_TenantId_Scope",
                table: "storage_usage_counters",
                columns: new[] { "TenantId", "Scope" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_quota_nodes");

            migrationBuilder.DropTable(
                name: "storage_quota_runs");

            migrationBuilder.DropTable(
                name: "storage_usage_counters");

            migrationBuilder.DropIndex(
                name: "IX_storage_items_TenantId_UnitId",
                table: "storage_items");

            migrationBuilder.DropColumn(
                name: "UnitId",
                table: "storage_uploads");

            migrationBuilder.DropColumn(
                name: "UnitId",
                table: "storage_items");
        }
    }
}
