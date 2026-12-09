using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations.Oracle
{
    /// <inheritdoc />
    public partial class MoveJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "storage_move_jobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                    TenantId = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    Source = table.Column<string>(type: "NVARCHAR2(300)", maxLength: 300, nullable: true),
                    KeepOldCopies = table.Column<bool>(type: "BOOLEAN", nullable: false),
                    Total = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    TotalBytes = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    Moved = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    MovedBytes = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    StalledRounds = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    LastError = table.Column<string>(type: "NVARCHAR2(300)", maxLength: 300, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    StartedBy = table.Column<string>(type: "NVARCHAR2(128)", maxLength: 128, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "TIMESTAMP(7) WITH TIME ZONE", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_storage_move_jobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_storage_move_jobs_TenantId",
                table: "storage_move_jobs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_storage_move_jobs_TenantId_Status",
                table: "storage_move_jobs",
                columns: new[] { "TenantId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "storage_move_jobs");
        }
    }
}
