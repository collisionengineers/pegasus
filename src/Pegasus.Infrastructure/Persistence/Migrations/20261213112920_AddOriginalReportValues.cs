using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOriginalReportValues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OriginalReportMarkedAtUtc",
                table: "DocumentOccurrences",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OriginalReportReadState",
                table: "DocumentOccurrences",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OriginalReportValues",
                columns: table => new
                {
                    OccurrenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FieldPath = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    Value = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Label = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RecordedByKind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    RecordedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OriginalReportValues", x => new { x.OccurrenceId, x.FieldPath, x.Position });
                    table.CheckConstraint("CK_OriginalReportValues_Position", "[Position] >= 0");
                    table.CheckConstraint("CK_OriginalReportValues_RecordedByKind", "[RecordedByKind] IN (N'Staff', N'Automation')");
                    table.ForeignKey(
                        name: "FK_OriginalReportValues_DocumentOccurrences_OccurrenceId",
                        column: x => x.OccurrenceId,
                        principalTable: "DocumentOccurrences",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOccurrences_OriginalReportReadState",
                table: "DocumentOccurrences",
                column: "OriginalReportReadState",
                filter: "[SemanticRole] = N'AuditReport'")
                .Annotation("SqlServer:Include", new[] { "CaseId", "VersionId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_DocumentOccurrences_OriginalReportReadState",
                table: "DocumentOccurrences",
                sql: "[OriginalReportReadState] IS NULL OR [OriginalReportReadState] IN (N'Read', N'NotRecognised', N'AwaitingOcr', N'Unreadable')");

            migrationBuilder.Sql("""
                GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[OriginalReportValues] TO [pegasus_web_runtime_role];
                GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[OriginalReportValues] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OriginalReportValues");

            migrationBuilder.DropIndex(
                name: "IX_DocumentOccurrences_OriginalReportReadState",
                table: "DocumentOccurrences");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DocumentOccurrences_OriginalReportReadState",
                table: "DocumentOccurrences");

            migrationBuilder.DropColumn(
                name: "OriginalReportMarkedAtUtc",
                table: "DocumentOccurrences");

            migrationBuilder.DropColumn(
                name: "OriginalReportReadState",
                table: "DocumentOccurrences");
        }
    }
}
