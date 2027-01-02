using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStaffRundowns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StaffRundowns",
                columns: table => new
                {
                    StaffId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    CoveredToUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StaffRundowns", x => new { x.StaffId, x.Source });
                });

            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[StaffRundowns] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[StaffRundowns] TO [pegasus_worker_runtime_role];
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    REVOKE SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[StaffRundowns] FROM [pegasus_web_runtime_role];
                    REVOKE DELETE ON OBJECT::[dbo].[StaffRundowns] FROM [pegasus_worker_runtime_role];
                    """);
            }

            migrationBuilder.DropTable(
                name: "StaffRundowns");
        }
    }
}
