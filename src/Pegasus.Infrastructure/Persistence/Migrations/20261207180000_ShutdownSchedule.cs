using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Additive: the one scheduled maintenance shutdown.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207180000_ShutdownSchedule")]
public partial class ShutdownSchedule : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ShutdownSchedule",
            columns: table => new
            {
                Slot = table.Column<int>(type: "int", nullable: false),
                ReleaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                StartsAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                EndsAt = table.Column<DateTime>(type: "datetime2", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ShutdownSchedule", row => row.Slot);
                table.CheckConstraint("CK_ShutdownSchedule_Slot", "[Slot] = 1");
            });
        migrationBuilder.Sql("GRANT SELECT ON OBJECT::[dbo].[ShutdownSchedule] TO [pegasus_web_runtime_role];");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("ShutdownSchedule");
}
