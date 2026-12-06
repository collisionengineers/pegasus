using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Retains whether a photo reading's date was capture or receipt time.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261206180000_WorkMileageReadingDateSource")]
public partial class WorkMileageReadingDateSource : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "ReadingDateSource", table: "WorkMileageCandidates",
            type: "nvarchar(40)", maxLength: 40, nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "ReadingDateSource", table: "WorkMileageCandidates");
}
