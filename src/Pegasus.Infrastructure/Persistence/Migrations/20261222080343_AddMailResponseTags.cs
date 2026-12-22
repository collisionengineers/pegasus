using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMailResponseTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ResponseNeededAtUtc",
                table: "RetainedMailboxMessages",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResponseNeededBySubjectId",
                table: "RetainedMailboxMessages",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ResponseNeededRemovedAtUtc",
                table: "RetainedMailboxMessages",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResponseNeededRemovedBySubjectId",
                table: "RetainedMailboxMessages",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsResponse",
                table: "IntakeMailClassificationDecisions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_StaffMailSendOperations_OriginalRetainedMessageId",
                table: "StaffMailSendOperations",
                column: "OriginalRetainedMessageId",
                filter: "[OriginalRetainedMessageId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StaffMailSendOperations_OriginalRetainedMessageId",
                table: "StaffMailSendOperations");

            migrationBuilder.DropColumn(
                name: "ResponseNeededAtUtc",
                table: "RetainedMailboxMessages");

            migrationBuilder.DropColumn(
                name: "ResponseNeededBySubjectId",
                table: "RetainedMailboxMessages");

            migrationBuilder.DropColumn(
                name: "ResponseNeededRemovedAtUtc",
                table: "RetainedMailboxMessages");

            migrationBuilder.DropColumn(
                name: "ResponseNeededRemovedBySubjectId",
                table: "RetainedMailboxMessages");

            migrationBuilder.DropColumn(
                name: "NeedsResponse",
                table: "IntakeMailClassificationDecisions");
        }
    }
}
