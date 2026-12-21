using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261215220300_ScheduledMailCheckSent")]
public sealed class ScheduledMailCheckSent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>("CheckRequestedUtc", "ScheduledMail", type: "datetimeoffset", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("CheckNotBeforeUtc", "ScheduledMail", type: "datetimeoffset", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("CheckRequestedUtc", "ScheduledMail");
        migrationBuilder.DropColumn("CheckNotBeforeUtc", "ScheduledMail");
    }
}
