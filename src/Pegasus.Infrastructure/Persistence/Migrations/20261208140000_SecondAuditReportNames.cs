using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A Principal's names for a standalone Audit's second Audit report (its
/// <c>ap.</c> report), for a first send and for a re-send, null for the
/// standard name (operator, 8 December 2026; #2567). Additive: two nullable
/// columns on Principals, null on every existing row, so every Principal's
/// <c>ap.</c> reports take the standard name until one is set; no existing
/// value is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261208140000_SecondAuditReportNames")]
public partial class SecondAuditReportNames : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SecondAuditReportNameFirst",
            table: "Principals",
            type: "nvarchar(120)",
            maxLength: 120,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SecondAuditReportNameResend",
            table: "Principals",
            type: "nvarchar(120)",
            maxLength: 120,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "SecondAuditReportNameResend", table: "Principals");
        migrationBuilder.DropColumn(name: "SecondAuditReportNameFirst", table: "Principals");
    }
}
