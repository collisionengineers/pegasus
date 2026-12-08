using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Which classifier a recorded run belongs to: the mail classifier's or the
/// WhatsApp classifier's, so the Administrator's page and the live-runs read
/// can tell a WhatsApp run from a mail one. Additive: one column with a
/// default, every stored run a mail run, as each was; no stored row changes.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261208113000_AddClassifierRunSource")]
public partial class AddClassifierRunSource : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Source",
            table: "ClassifierRuns",
            type: "nvarchar(20)",
            maxLength: 20,
            nullable: false,
            defaultValue: "mail");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Source", table: "ClassifierRuns");
    }
}
