using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>Keeps a mailbox's first failed subscription attempt on the mailbox, for Mail settings to show.</summary>
    public partial class AddMailboxSubscriptionFailure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SubscriptionFailedAtUtc",
                table: "ApprovedMailboxes",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubscriptionFailureCode",
                table: "ApprovedMailboxes",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            // The Worker's subscription timer records and clears the failure. Its
            // role could only read this table; the grant is table-wide because a
            // column grant is not an approved scope, and the store writes only
            // these two columns.
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("GRANT UPDATE ON OBJECT::[dbo].[ApprovedMailboxes] TO [pegasus_worker_runtime_role];");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("REVOKE UPDATE ON OBJECT::[dbo].[ApprovedMailboxes] FROM [pegasus_worker_runtime_role];");
            }

            migrationBuilder.DropColumn(
                name: "SubscriptionFailedAtUtc",
                table: "ApprovedMailboxes");

            migrationBuilder.DropColumn(
                name: "SubscriptionFailureCode",
                table: "ApprovedMailboxes");
        }
    }
}
