using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Marks a new pending version recorded for an ordinary Case folder while the
/// Case still has no Box root and before any upload call began, so the next
/// sweep files it once the folder exists without waiting the two-minute inline
/// grace (operator, 15 December 2026; #2754). Additive nullable bit, no
/// backfill.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215160000_DocumentVersionEarlyFiling")]
public partial class DocumentVersionEarlyFiling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "CanFileBeforeInlineGrace",
            table: "DocumentVersions",
            type: "bit",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CanFileBeforeInlineGrace",
            table: "DocumentVersions");
    }
}
