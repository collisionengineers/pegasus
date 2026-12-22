using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrincipalCourtPartsOmissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CourtPartsOmissions",
                table: "Principals",
                type: "int",
                nullable: false,
                defaultValue: 7);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Principals_CourtPartsOmissions",
                table: "Principals",
                sql: "[CourtPartsOmissions] BETWEEN 0 AND 4095");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Principals_CourtPartsOmissions",
                table: "Principals");

            migrationBuilder.DropColumn(
                name: "CourtPartsOmissions",
                table: "Principals");
        }
    }
}
