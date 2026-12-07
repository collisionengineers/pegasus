using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Additive: let mileage readers check the latest retained MOT history.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207010000_AllowWorkerReadMileageHistory")]
public partial class AllowWorkerReadMileageHistory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("GRANT SELECT ON OBJECT::[dbo].[VehicleLookupObservations] TO [pegasus_worker_runtime_role];");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("REVOKE SELECT ON OBJECT::[dbo].[VehicleLookupObservations] FROM [pegasus_worker_runtime_role];");
}
