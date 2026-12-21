using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>The outcome frozen in a report's snapshot, kept in a narrow index on the generation's Id so the Outcomes report no longer opens every snapshot of its period (#2855). Additive: a computed column that is not persisted, so no row is rewritten, and an index of its own. Building the index reads each snapshot once.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261218110000_AddFrozenOutcome")]
public partial class AddFrozenOutcome : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FrozenOutcome",
            table: "CaseReportGenerations",
            type: "nvarchar(max)",
            nullable: true,
            computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.outcome') END",
            stored: false);

        migrationBuilder.CreateIndex(
            name: "IX_CaseReportGenerations_Id_FrozenOutcome",
            table: "CaseReportGenerations",
            column: "Id")
            .Annotation("SqlServer:Include", new[] { "FrozenOutcome" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_CaseReportGenerations_Id_FrozenOutcome",
            table: "CaseReportGenerations");

        migrationBuilder.DropColumn(
            name: "FrozenOutcome",
            table: "CaseReportGenerations");
    }
}
