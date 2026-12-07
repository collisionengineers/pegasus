using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Each guide valuation ask keeps the figures it answered, and each guide card
/// keeps the answered ask it was priced by, so a card can be tied to the
/// mileage it was priced at and asking again at an earlier mileage is allowed.
/// GuideValuationFetches gains RetailValue, TradeValue and QuotedMonth (the
/// month the guide quoted; null on a row written before, which is never asked
/// again and never tied to a card); CaseValuations gains
/// PricedAtFetchId (null on a card written before, which is unknown) and a
/// filtered index on it; ExternalWorkItems gains WorkId, the work an automatic
/// request was made for. Additive only: nullable columns and one new index; no
/// row is rewritten and no column or index is dropped or changed, so the
/// previous release keeps the unique index on the whole ask that stops two
/// presses at once asking twice.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261206131500_GuideValuationAnswersKeepTheirWork")]
public partial class GuideValuationAnswersKeepTheirWork : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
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

        migrationBuilder.AddColumn<DateOnly>(
            name: "QuotedMonth",
            table: "GuideValuationFetches",
            type: "date",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "PricedAtFetchId",
            table: "CaseValuations",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "WorkId",
            table: "ExternalWorkItems",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_CaseValuations_PricedAtFetchId",
            table: "CaseValuations",
            column: "PricedAtFetchId",
            filter: "[PricedAtFetchId] IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_CaseValuations_PricedAtFetchId",
            table: "CaseValuations");

        migrationBuilder.DropColumn(name: "WorkId", table: "ExternalWorkItems");
        migrationBuilder.DropColumn(name: "PricedAtFetchId", table: "CaseValuations");
        migrationBuilder.DropColumn(name: "QuotedMonth", table: "GuideValuationFetches");
        migrationBuilder.DropColumn(name: "TradeValue", table: "GuideValuationFetches");
        migrationBuilder.DropColumn(name: "RetailValue", table: "GuideValuationFetches");
    }
}
