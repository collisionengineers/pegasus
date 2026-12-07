using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Market research typed on the Case (the market research card's Manual side) is a
/// valuation source of its own, <c>ManualMarketResearch</c>. Additive: the
/// CaseValuations source check is replaced by one that admits that one more value, so
/// every existing row passes it unchanged and no row is removed or rewritten. The guide
/// valuation ledger's source check is left as it is: typed market research is never
/// asked of a provider.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207023034_TypedMarketResearchSource")]
public partial class TypedMarketResearchSource : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        // Raw SQL because the model builder can only drop and add a check, which reads as
        // narrowing; this one only widens.
        migrationBuilder.Sql(
            "ALTER TABLE [CaseValuations] DROP CONSTRAINT [CK_CaseValuations_Source];" +
            "ALTER TABLE [CaseValuations] ADD CONSTRAINT [CK_CaseValuations_Source] CHECK ([Source] IN ('Glasses', 'Cazana', 'EngineersValue', 'AiMarketResearch', 'Brego', 'SuperCap', 'Cap', 'ManualMarketResearch'));");

    // Narrowing back fails while a typed market research card exists, rather than
    // removing it.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(
            "ALTER TABLE [CaseValuations] DROP CONSTRAINT [CK_CaseValuations_Source];" +
            "ALTER TABLE [CaseValuations] ADD CONSTRAINT [CK_CaseValuations_Source] CHECK ([Source] IN ('Glasses', 'Cazana', 'EngineersValue', 'AiMarketResearch', 'Brego', 'SuperCap', 'Cap'));");
}
