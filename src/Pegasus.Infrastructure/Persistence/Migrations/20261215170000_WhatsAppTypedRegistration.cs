using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Keeps the registration a sender typed for an automatic WhatsApp set on its claim. Additive; no backfill.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215170000_WhatsAppTypedRegistration")]
public partial class WhatsAppTypedRegistration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "TypedRegistration", table: "WhatsAppBurstClaims",
            type: "nvarchar(20)", maxLength: 20, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "TypedRegistration", table: "WhatsAppBurstClaims");
    }
}
