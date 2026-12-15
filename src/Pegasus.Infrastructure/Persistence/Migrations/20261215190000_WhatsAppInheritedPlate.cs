using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Keeps the plate a byte-cut run of one vehicle read on each claim made from it. Additive; no backfill.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215190000_WhatsAppInheritedPlate")]
public partial class WhatsAppInheritedPlate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "InheritedPlateRegistration", table: "WhatsAppBurstClaims",
            type: "nvarchar(20)", maxLength: 20, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "InheritedPlateRegistration", table: "WhatsAppBurstClaims");
    }
}
