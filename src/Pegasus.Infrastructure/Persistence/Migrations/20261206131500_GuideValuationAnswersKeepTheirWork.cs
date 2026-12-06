using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Each guide valuation ask keeps the work it was made for and the figures it
/// answered, so a card can be tied to the mileage it was priced at and asking
/// again at another mileage, in any order and on either work, is allowed.
/// GuideValuationFetches gains WorkId, RetailValue and TradeValue (all null on
/// a row written before, which ties to no card); the unique index on the whole
/// ask is replaced by a unique index on the live claim of a work's source and
/// month, so a repeated mileage is no longer a duplicate row and two presses at
/// once still ask once. ExternalWorkItems gains WorkId, the work an automatic
/// request was made for. Additive: two columns' worth of new nullable data
/// and an index swap; no row is rewritten and no column is dropped.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261206131500_GuideValuationAnswersKeepTheirWork")]
public partial class GuideValuationAnswersKeepTheirWork : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "WorkId",
            table: "GuideValuationFetches",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "RetailValue",
            table: "GuideValuationFetches",
            type: "decimal(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "TradeValue",
            table: "GuideValuationFetches",
            type: "decimal(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "WorkId",
            table: "ExternalWorkItems",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_GuideValuationFetches_CaseId_WorkId_Source_GuideMonth",
            table: "GuideValuationFetches",
            columns: new[] { "CaseId", "WorkId", "Source", "GuideMonth" },
            unique: true,
            filter: "[State] = N'Asking' AND [WorkId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_GuideValuationFetches_CaseId_WorkId_Source_GuideMonth_AnsweredAtUtc",
            table: "GuideValuationFetches",
            columns: new[] { "CaseId", "WorkId", "Source", "GuideMonth", "AnsweredAtUtc" });

        migrationBuilder.DropIndex(
            name: "IX_GuideValuationFetches_CaseId_Source_GuideMonth_Registration_Mileage_MileageUnit",
            table: "GuideValuationFetches");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "The same ask can be answered more than once, so the unique index on the whole ask is not restored.");
}
