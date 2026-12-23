using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCaseWorkUndone : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UndoneAtUtc",
                table: "CaseWorks",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks",
                columns: new[] { "CaseId", "Kind" },
                unique: true,
                filter: "[UndoneAtUtc] IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CaseWorks_Undone",
                table: "CaseWorks",
                sql: "[UndoneAtUtc] IS NULL OR [Kind] = N'audit'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CaseWorks_Undone",
                table: "CaseWorks");

            migrationBuilder.DropColumn(
                name: "UndoneAtUtc",
                table: "CaseWorks");

            migrationBuilder.CreateIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks",
                columns: new[] { "CaseId", "Kind" },
                unique: true);
        }
    }
}
