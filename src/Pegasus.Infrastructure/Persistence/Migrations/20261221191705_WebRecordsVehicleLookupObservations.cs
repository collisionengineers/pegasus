using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>Lets Web record the answer of a lookup made from the Case page's lookup dialog.</summary>
    public partial class WebRecordsVehicleLookupObservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("GRANT INSERT ON OBJECT::[dbo].[VehicleLookupObservations] TO [pegasus_web_runtime_role];");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("REVOKE INSERT ON OBJECT::[dbo].[VehicleLookupObservations] FROM [pegasus_web_runtime_role];");
            }
        }
    }
}
