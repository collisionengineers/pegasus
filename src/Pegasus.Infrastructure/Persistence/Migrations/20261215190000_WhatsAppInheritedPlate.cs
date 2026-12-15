using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Keeps the plate a size-cut run of one vehicle read, whether a read of the run failed, and the run a claim is one part of when it was cut by size, on each claim made from it. Additive; existing claims read false and null.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215190000_WhatsAppInheritedPlate")]
public partial class WhatsAppInheritedPlate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "InheritedPlateRegistration", table: "WhatsAppBurstClaims",
            type: "nvarchar(20)", maxLength: 20, nullable: true);
        migrationBuilder.AddColumn<bool>(name: "RunUnresolved", table: "WhatsAppBurstClaims",
            type: "bit", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<Guid>(name: "RunKey", table: "WhatsAppBurstClaims",
            type: "uniqueidentifier", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RunKey", table: "WhatsAppBurstClaims");
        migrationBuilder.DropColumn(name: "RunUnresolved", table: "WhatsAppBurstClaims");
        migrationBuilder.DropColumn(name: "InheritedPlateRegistration", table: "WhatsAppBurstClaims");
    }
}
