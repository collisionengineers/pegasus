using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261207130000_PrincipalReportAddressee")]
public partial class PrincipalReportAddressee : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "ReportAddresseeMode", table: "Principals", type: "nvarchar(40)", maxLength: 40, nullable: false, defaultValue: "PrincipalNameAndAddress");
        migrationBuilder.AddColumn<string>(name: "ReportAddresseeLines", table: "Principals", type: "nvarchar(1000)", maxLength: 1000, nullable: true);
        migrationBuilder.AddColumn<bool>(name: "ReportAddresseeReportFao", table: "Principals", type: "bit", nullable: false, defaultValue: true);
        migrationBuilder.AddColumn<bool>(name: "ReportAddresseeFeeFao", table: "Principals", type: "bit", nullable: false, defaultValue: false);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "ReportAddresseeMode", table: "Principals");
        migrationBuilder.DropColumn(name: "ReportAddresseeLines", table: "Principals");
        migrationBuilder.DropColumn(name: "ReportAddresseeReportFao", table: "Principals");
        migrationBuilder.DropColumn(name: "ReportAddresseeFeeFao", table: "Principals");
    }
}
