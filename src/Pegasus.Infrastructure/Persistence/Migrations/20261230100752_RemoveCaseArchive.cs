using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveCaseArchive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CaseWorkflows_ArchiveMetadata",
                table: "CaseWorkflows");

            migrationBuilder.DropColumn(
                name: "ArchiveReason",
                table: "CaseWorkflows");

            migrationBuilder.DropColumn(
                name: "ArchivedAtUtc",
                table: "CaseWorkflows");

            migrationBuilder.DropColumn(
                name: "ArchivedByKind",
                table: "CaseWorkflows");

            migrationBuilder.DropColumn(
                name: "ArchivedByRolesJson",
                table: "CaseWorkflows");

            migrationBuilder.DropColumn(
                name: "ArchivedBySubjectId",
                table: "CaseWorkflows");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArchiveReason",
                table: "CaseWorkflows",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAtUtc",
                table: "CaseWorkflows",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchivedByKind",
                table: "CaseWorkflows",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchivedByRolesJson",
                table: "CaseWorkflows",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ArchivedBySubjectId",
                table: "CaseWorkflows",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_CaseWorkflows_ArchiveMetadata",
                table: "CaseWorkflows",
                sql: "([ArchivedAtUtc] IS NULL AND [ArchivedByKind] IS NULL AND [ArchivedBySubjectId] IS NULL AND [ArchivedByRolesJson] IS NULL AND [ArchiveReason] IS NULL) OR ([ArchivedAtUtc] IS NOT NULL AND [ArchivedByKind] IS NOT NULL AND [ArchivedBySubjectId] IS NOT NULL AND [ArchivedByRolesJson] IS NOT NULL AND [ArchiveReason] IS NOT NULL AND [ArchiveReason] <> '')");
        }
    }
}
