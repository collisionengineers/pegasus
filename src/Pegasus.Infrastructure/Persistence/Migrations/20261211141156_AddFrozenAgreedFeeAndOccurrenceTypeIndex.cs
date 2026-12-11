using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFrozenAgreedFeeAndOccurrenceTypeIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FrozenAgreedFee",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.agreedFee') END",
                stored: false);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOccurrences_CaseId_SemanticRole",
                table: "DocumentOccurrences",
                columns: new[] { "CaseId", "SemanticRole" })
                .Annotation("SqlServer:Include", new[] { "VersionId", "Source" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DocumentOccurrences_CaseId_SemanticRole",
                table: "DocumentOccurrences");

            migrationBuilder.DropColumn(
                name: "FrozenAgreedFee",
                table: "CaseReportGenerations");
        }
    }
}
