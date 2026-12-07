using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Updates PCH's stored report sending rule so the <c>RefPrefix</c> condition
/// that withholds iRevolution Repair Network from Cc covers both <c>a</c> and
/// <c>ap</c> (operator, 7 December 2026: "it can be ap. and we just adjust the
/// PCH rule to be a. AND ap."). Guarded to PCH and only where the exact
/// <c>{"fact":"RefPrefix","values":["a"]}</c> condition is present; idempotent.
///
/// Non-additive data rewrite of one row (PCH). Contained destructive route
/// with a pre-SQL restore point; forward-only once SQL starts.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207160000_PchSendingRuleIncludesApPrefix")]
public partial class PchSendingRuleIncludesApPrefix : Migration
{
    /// <summary>The guarded rewrite, exposed so integration tests can exercise edge rows.</summary>
    internal const string RewriteSql =
        """
        UPDATE [dbo].[Principals]
        SET [ReportSendingRulesJson] = REPLACE(
            CONVERT(nvarchar(max), [ReportSendingRulesJson]),
            N'{"fact":"RefPrefix","values":["a"]}',
            N'{"fact":"RefPrefix","values":["a","ap"]}')
        WHERE [Code] = N'PCH'
          AND ISJSON([ReportSendingRulesJson]) = 1
          AND CHARINDEX(N'{"fact":"RefPrefix","values":["a"]}', [ReportSendingRulesJson]) > 0;
        """;

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(RewriteSql);

    // Forward-only data rewrite of PCH's stored sending rule; recovery is by pre-SQL restore point.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
