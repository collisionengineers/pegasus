using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261215220100_ScheduledMailBookingEvidence")]
public sealed class ScheduledMailBookingEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("BookingEvidenceJson", "ScheduledMail", type: "nvarchar(max)", nullable: true);
        migrationBuilder.AddColumn<string>("HoldReasonsJson", "ScheduledMail", type: "nvarchar(max)", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("BookingEvidenceJson", "ScheduledMail");
        migrationBuilder.DropColumn("HoldReasonsJson", "ScheduledMail");
    }
}
