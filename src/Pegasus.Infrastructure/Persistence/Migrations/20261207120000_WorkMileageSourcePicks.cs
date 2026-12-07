using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Additive: a reading kept only to be picked from the Mileage source list,
/// and the source a staff pick names.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207120000_WorkMileageSourcePicks")]
public partial class WorkMileageSourcePicks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(name: "PickOnly", table: "WorkMileageCandidates",
            type: "bit", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<Guid>(name: "PickedCandidateId", table: "WorkMileageCandidates",
            type: "uniqueidentifier", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "PickedCandidateId", table: "WorkMileageCandidates");
        migrationBuilder.DropColumn(name: "PickOnly", table: "WorkMileageCandidates");
    }
}
