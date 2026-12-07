using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261207140000_RemoveCaseReportFaoTheCourt")]
public partial class RemoveCaseReportFaoTheCourt : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("DELETE FROM [CaseAssessmentFields] WHERE [FieldPath] = N'report.fao_the_court'");

    // Removed Case settings are not recreated on rollback; recovery is by restore.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
