using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A Principal decides whether its fee notes print Collision Engineers' bank
/// details in their Payment Details grid (operator, 15 December 2026; #2759):
/// one bit column, on by default, which is what every Principal that predates
/// it keeps. Additive: no row is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215120000_PrincipalFeeNoteBankDetails")]
public partial class PrincipalFeeNoteBankDetails : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "FeeNoteBankDetails",
            table: "Principals",
            type: "bit",
            nullable: false,
            defaultValue: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "FeeNoteBankDetails", table: "Principals");
    }
}
