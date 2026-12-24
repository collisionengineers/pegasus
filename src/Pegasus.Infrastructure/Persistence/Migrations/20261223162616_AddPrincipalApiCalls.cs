using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrincipalApiCalls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrincipalApiCalls",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PrincipalId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyId = table.Column<string>(type: "nchar(16)", fixedLength: true, maxLength: 16, nullable: false),
                    CalledAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Route = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    StatusCode = table.Column<int>(type: "int", nullable: false),
                    DurationMilliseconds = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrincipalApiCalls", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PrincipalApiCalls_Principals_PrincipalId",
                        column: x => x.PrincipalId,
                        principalTable: "Principals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PrincipalApiCalls_PrincipalId_CalledAtUtc",
                table: "PrincipalApiCalls",
                columns: new[] { "PrincipalId", "CalledAtUtc" });

            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    GRANT INSERT ON OBJECT::[dbo].[PrincipalApiCalls] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[PrincipalApiCalls] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[PrincipalApiCalls] TO [pegasus_worker_runtime_role];
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    REVOKE INSERT, DELETE ON OBJECT::[dbo].[PrincipalApiCalls] FROM [pegasus_web_runtime_role];
                    REVOKE DELETE ON OBJECT::[dbo].[PrincipalApiCalls] FROM [pegasus_worker_runtime_role];
                    """);
            }

            migrationBuilder.DropTable(
                name: "PrincipalApiCalls");
        }
    }
}
