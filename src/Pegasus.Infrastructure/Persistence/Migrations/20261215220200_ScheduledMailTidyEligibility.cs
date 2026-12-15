using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261215220200_ScheduledMailTidyEligibility")]
public sealed class ScheduledMailTidyEligibility : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>("BookedAtUtc", "ScheduledMail", type: "datetimeoffset", nullable: true);
        migrationBuilder.AddColumn<string>("TidyEligibilityJson", "ScheduledMail", type: "nvarchar(max)", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("BookedAtUtc", "ScheduledMail");
        migrationBuilder.DropColumn("TidyEligibilityJson", "ScheduledMail");
    }
}
