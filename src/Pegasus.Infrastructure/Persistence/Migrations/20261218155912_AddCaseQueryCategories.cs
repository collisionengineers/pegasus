using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCaseQueryCategories : Migration
    {
        /// <summary>
        /// Every existing query starts as Miscellaneous, the new column's
        /// default. A query the query criterion opened becomes Client Query,
        /// PAV: the criterion is the claimant's pre-accident-value dispute
        /// sentence, the only one there has been, and the stores stamp such a
        /// query with the query-criteria actor. A stored decision that opens a
        /// query carries the same category, so a later link opens the query
        /// with it. Only the new columns are written, and a second run changes
        /// nothing.
        /// </summary>
        internal const string BackfillSql = """
            UPDATE [dbo].[CaseQueries]
            SET [CategoryType] = N'ClientQuery', [Category] = N'Pav'
            WHERE [CategoryType] = N'Miscellaneous'
              AND [Category] IS NULL
              AND [Source] = N'Mail'
              AND [RaisedByKind] = N'SystemWorker'
              AND [RaisedBySubjectId] = N'system-worker:query-criteria';

            UPDATE [dbo].[IntakeMailClassificationDecisions]
            SET [QueryCategoryType] = N'ClientQuery', [QueryCategory] = N'Pav'
            WHERE [OpensQuery] = 1
              AND [QueryCategoryType] IS NULL;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "QueryCategory",
                table: "IntakeMailClassificationDecisions",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QueryCategoryType",
                table: "IntakeMailClassificationDecisions",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Category",
                table: "CaseQueries",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CategoryType",
                table: "CaseQueries",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "Miscellaneous");

            migrationBuilder.Sql(BackfillSql);

            migrationBuilder.AddCheckConstraint(
                name: "CK_IntakeMailClassificationDecisions_QueryCategory",
                table: "IntakeMailClassificationDecisions",
                sql: "([OpensQuery] = 0 AND [QueryCategoryType] IS NULL AND [QueryCategory] IS NULL) OR ([OpensQuery] = 1 AND (([QueryCategoryType] = 'TpiQuery' AND [QueryCategory] IN ('Pav', 'Salvage', 'RepairCosts', 'Consistency')) OR ([QueryCategoryType] = 'ClientQuery' AND [QueryCategory] IN ('Pav', 'Salvage', 'RepairCosts')) OR ([QueryCategoryType] = 'Miscellaneous' AND [QueryCategory] IS NULL)))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CaseQueries_Category",
                table: "CaseQueries",
                sql: "([CategoryType] = 'TpiQuery' AND [Category] IN ('Pav', 'Salvage', 'RepairCosts', 'Consistency')) OR ([CategoryType] = 'ClientQuery' AND [Category] IN ('Pav', 'Salvage', 'RepairCosts')) OR ([CategoryType] = 'Miscellaneous' AND [Category] IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_IntakeMailClassificationDecisions_QueryCategory",
                table: "IntakeMailClassificationDecisions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CaseQueries_Category",
                table: "CaseQueries");

            migrationBuilder.DropColumn(
                name: "QueryCategory",
                table: "IntakeMailClassificationDecisions");

            migrationBuilder.DropColumn(
                name: "QueryCategoryType",
                table: "IntakeMailClassificationDecisions");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "CaseQueries");

            migrationBuilder.DropColumn(
                name: "CategoryType",
                table: "CaseQueries");
        }
    }
}
