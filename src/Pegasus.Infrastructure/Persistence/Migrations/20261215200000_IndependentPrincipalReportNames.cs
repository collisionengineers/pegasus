using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Each Case type and work gets its own Principal report-name patterns (operator,
/// 15 December 2026; #2630): six nullable columns hold Inspection + Audit's
/// Inspection and Audit patterns and Audit with second Audit's first-Audit
/// patterns, initialized from the shared Inspection and Audit columns with
/// nulls preserved and all seven existing columns and <c>Version</c> untouched.
/// Additive: six nullable <c>nvarchar(120)</c> columns and one guarded update
/// setting only those new columns.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215200000_IndependentPrincipalReportNames")]
public partial class IndependentPrincipalReportNames : Migration
{
    private static readonly string[] Columns =
    [
        "InspectionAndAuditInspectionReportNameFirst",
        "InspectionAndAuditInspectionReportNameResend",
        "InspectionAndAuditAuditReportNameFirst",
        "InspectionAndAuditAuditReportNameResend",
        "AuditWithSecondAuditReportNameFirst",
        "AuditWithSecondAuditReportNameResend",
    ];

    /// <summary>Initializes the six new report-name columns from the existing shared ones.</summary>
    internal const string CopySql =
        """
        UPDATE [dbo].[Principals]
        SET [InspectionAndAuditInspectionReportNameFirst] = [InspectionReportNameFirst],
            [InspectionAndAuditInspectionReportNameResend] = [InspectionReportNameResend],
            [InspectionAndAuditAuditReportNameFirst] = [AuditReportNameFirst],
            [InspectionAndAuditAuditReportNameResend] = [AuditReportNameResend],
            [AuditWithSecondAuditReportNameFirst] = [AuditReportNameFirst],
            [AuditWithSecondAuditReportNameResend] = [AuditReportNameResend]
        WHERE [InspectionReportNameFirst] IS NOT NULL
           OR [InspectionReportNameResend] IS NOT NULL
           OR [AuditReportNameFirst] IS NOT NULL
           OR [AuditReportNameResend] IS NOT NULL;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var column in Columns)
        {
            migrationBuilder.AddColumn<string>(
                name: column,
                table: "Principals",
                type: "nvarchar(120)",
                maxLength: 120,
                nullable: true);
        }

        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(CopySql);
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var column in Columns)
        {
            migrationBuilder.DropColumn(name: column, table: "Principals");
        }
    }
}
