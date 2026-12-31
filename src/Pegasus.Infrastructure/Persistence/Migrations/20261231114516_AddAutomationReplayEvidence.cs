using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAutomationReplayEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RequestHash",
                table: "UnidentifiedHistory",
                type: "nchar(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CallerRequestHash",
                table: "StaffMailSendOperations",
                type: "nchar(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DispositionRequestHash",
                table: "ImageVrmSuggestions",
                type: "nchar(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "WhatsAppCaseLinkReplays",
                columns: table => new
                {
                    CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    RequestHash = table.Column<string>(type: "nchar(64)", fixedLength: true, maxLength: 64, nullable: false),
                    LinkedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ResultJson = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WhatsAppCaseLinkReplays", x => new { x.CaseId, x.OperationKey });
                    table.ForeignKey(
                        name: "FK_WhatsAppCaseLinkReplays_Cases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "Cases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppCaseLinkReplays] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[WhatsAppCaseLinkReplays] TO [pegasus_web_runtime_role];
                    DENY DELETE ON OBJECT::[dbo].[WhatsAppCaseLinkReplays] TO [pegasus_worker_runtime_role];
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    REVOKE SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WhatsAppCaseLinkReplays] FROM [pegasus_web_runtime_role];
                    REVOKE DELETE ON OBJECT::[dbo].[WhatsAppCaseLinkReplays] FROM [pegasus_worker_runtime_role];
                    """);
            }

            migrationBuilder.DropTable(
                name: "WhatsAppCaseLinkReplays");

            migrationBuilder.DropColumn(
                name: "RequestHash",
                table: "UnidentifiedHistory");

            migrationBuilder.DropColumn(
                name: "CallerRequestHash",
                table: "StaffMailSendOperations");

            migrationBuilder.DropColumn(
                name: "DispositionRequestHash",
                table: "ImageVrmSuggestions");
        }
    }
}
