using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RetireEngineerReportDocumentType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The Engineer report document type is retired (#2455). A document
            // that still carries it becomes Other, the type the operator chose
            // for it; nothing else about the document changes.
            migrationBuilder.Sql("""
                UPDATE [dbo].[DocumentOccurrences]
                SET [SemanticRole] = N'Other'
                WHERE [SemanticRole] = N'EngineerReport';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Forward only: which documents were Engineer report is not kept.
        }
    }
}
