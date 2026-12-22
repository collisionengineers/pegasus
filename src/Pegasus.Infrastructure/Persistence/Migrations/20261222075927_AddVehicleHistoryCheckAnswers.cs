using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddVehicleHistoryCheckAnswers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VehicleHistoryCheckAnswers",
                columns: table => new
                {
                    CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Registration = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AnswerJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AnsweredAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RecordedCaseVersion = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VehicleHistoryCheckAnswers", x => new { x.CaseId, x.Registration });
                    table.ForeignKey(
                        name: "FK_VehicleHistoryCheckAnswers_Cases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "Cases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[VehicleHistoryCheckAnswers] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[VehicleHistoryCheckAnswers] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[VehicleHistoryCheckAnswers] TO [pegasus_worker_runtime_role];
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    REVOKE SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[VehicleHistoryCheckAnswers] FROM [pegasus_web_runtime_role];
                    REVOKE DELETE ON OBJECT::[dbo].[VehicleHistoryCheckAnswers] FROM [pegasus_worker_runtime_role];
                    """);
            }

            migrationBuilder.DropTable(
                name: "VehicleHistoryCheckAnswers");
        }
    }
}
