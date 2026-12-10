using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGlassVehicleChoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GlassVehicleChoices",
                columns: table => new
                {
                    CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Registration = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ChoiceJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ChosenByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GlassVehicleChoices", x => x.CaseId);
                    table.ForeignKey(
                        name: "FK_GlassVehicleChoices_Cases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "Cases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql("""
                GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[GlassVehicleChoices] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[GlassVehicleChoices] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[GlassVehicleChoices] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GlassVehicleChoices");
        }
    }
}
