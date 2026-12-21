using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrincipalReportFigureIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FrozenEngineerValue",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.engineerValue') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenGross",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.gross') END",
                stored: false);

            migrationBuilder.AddColumn<int>(
                name: "FrozenIsJson",
                table: "CaseReportGenerations",
                type: "int",
                nullable: false,
                computedColumnSql: "ISJSON([SnapshotJson])",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenMaterials",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.materials') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenNet",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.net') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenOurReference",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.ourReference') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenPaintLabour",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.paintLabour') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenPanelLabour",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.panelLabour') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenParts",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.parts') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenSalvageCategory",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.salvageCategory') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenSalvageValue",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.salvageValue') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenSpecialist",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.specialist') END",
                stored: false);

            migrationBuilder.AddColumn<string>(
                name: "FrozenVat",
                table: "CaseReportGenerations",
                type: "nvarchar(max)",
                nullable: true,
                computedColumnSql: "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'$.report.costs.totals.printed.vat') END",
                stored: false);

            migrationBuilder.CreateIndex(
                name: "IX_CaseReportGenerations_Id_PrincipalFigures",
                table: "CaseReportGenerations",
                column: "Id")
                .Annotation("SqlServer:Include", new[] { "FrozenIsJson", "FrozenOutcome", "FrozenOurReference", "FrozenPanelLabour", "FrozenPaintLabour", "FrozenMaterials", "FrozenParts", "FrozenSpecialist", "FrozenNet", "FrozenVat", "FrozenGross", "FrozenEngineerValue", "FrozenSalvageCategory", "FrozenSalvageValue" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CaseReportGenerations_Id_PrincipalFigures",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenEngineerValue",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenGross",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenIsJson",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenMaterials",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenNet",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenOurReference",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenPaintLabour",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenPanelLabour",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenParts",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenSalvageCategory",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenSalvageValue",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenSpecialist",
                table: "CaseReportGenerations");

            migrationBuilder.DropColumn(
                name: "FrozenVat",
                table: "CaseReportGenerations");
        }
    }
}
