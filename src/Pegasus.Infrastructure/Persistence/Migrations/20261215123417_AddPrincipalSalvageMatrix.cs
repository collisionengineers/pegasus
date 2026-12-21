using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A Principal's salvage matrix returns (operator, 15 December 2026: "re-add
/// the salvage matrix concept entirely, based around how AX salvage matrix is
/// structured. each principal to have a configurable salvage matrix, but only
/// AX will have one to start with"). Principals gain the nullable
/// <c>SalvageMatrixJson</c>, and AX's is seeded from the operator's sheet of
/// 15 December 2026 ("% of PAV paid to customer and deducted from settlement
/// by insurer": Cat A one band, Cat B four, Cat S and Cat N eight each).
/// Additive: one nullable column, and one guarded update that sets only that
/// new column on AX; no existing value is rewritten, and a database without
/// AX leaves every Principal without a matrix.
/// </summary>
public partial class AddPrincipalSalvageMatrix : Migration
{
    /// <summary>AX's bands as the Contacts Salvage matrix tab stores them.</summary>
    internal const string AxSalvageMatrixJson =
        """
        [{"category":"A","from":0.01,"to":9999999.99,"percentage":0},{"category":"B","from":0.01,"to":2500,"percentage":0},{"category":"B","from":2500.01,"to":7000,"percentage":1},{"category":"B","from":7000.01,"to":15000,"percentage":2},{"category":"B","from":15000.01,"to":9999999.99,"percentage":3},{"category":"S","from":0.01,"to":1000,"percentage":0},{"category":"S","from":1000.01,"to":2500,"percentage":2},{"category":"S","from":2500.01,"to":5000,"percentage":4},{"category":"S","from":5000.01,"to":7500,"percentage":6},{"category":"S","from":7500.01,"to":10000,"percentage":8},{"category":"S","from":10000.01,"to":15000,"percentage":12},{"category":"S","from":15000.01,"to":20000,"percentage":14},{"category":"S","from":20000.01,"to":9999999.99,"percentage":16},{"category":"N","from":0.01,"to":1000,"percentage":0},{"category":"N","from":1000.01,"to":2500,"percentage":4},{"category":"N","from":2500.01,"to":5000,"percentage":6},{"category":"N","from":5000.01,"to":7500,"percentage":10},{"category":"N","from":7500.01,"to":10000,"percentage":14},{"category":"N","from":10000.01,"to":15000,"percentage":16},{"category":"N","from":15000.01,"to":20000,"percentage":18},{"category":"N","from":20000.01,"to":9999999.99,"percentage":20}]
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SalvageMatrixJson",
            table: "Principals",
            type: "nvarchar(max)",
            nullable: true);

        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(
                "UPDATE [dbo].[Principals] SET [SalvageMatrixJson] = N'" + AxSalvageMatrixJson
                + "' WHERE [Code] = N'AX' AND [SalvageMatrixJson] IS NULL;");
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(
            name: "SalvageMatrixJson",
            table: "Principals");
}
