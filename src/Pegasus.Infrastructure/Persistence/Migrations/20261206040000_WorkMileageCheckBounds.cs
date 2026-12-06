using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Stores the verdict and bounds used for each mileage check.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261206040000_WorkMileageCheckBounds")]
public partial class WorkMileageCheckBounds : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "CheckVerdict", table: "WorkMileageDecisions",
            type: "nvarchar(40)", maxLength: 40, nullable: true);
        migrationBuilder.AddColumn<long>(name: "FloorMiles", table: "WorkMileageDecisions",
            type: "bigint", nullable: true);
        migrationBuilder.AddColumn<long>(name: "CeilingMiles", table: "WorkMileageDecisions",
            type: "bigint", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "CheckVerdict", table: "WorkMileageDecisions");
        migrationBuilder.DropColumn(name: "FloorMiles", table: "WorkMileageDecisions");
        migrationBuilder.DropColumn(name: "CeilingMiles", table: "WorkMileageDecisions");
    }
}
