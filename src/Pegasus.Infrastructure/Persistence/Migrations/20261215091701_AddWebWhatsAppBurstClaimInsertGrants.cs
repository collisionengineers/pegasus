using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWebWhatsAppBurstClaimInsertGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "StaffChosen",
                table: "WhatsAppBurstClaims",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // The WhatsApp page's "send to Image Intake" act writes the same pending
            // burst claim the Worker files, so the Web role needs INSERT on both tables.
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql(
                    "GRANT INSERT ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_web_runtime_role];");
                migrationBuilder.Sql(
                    "GRANT INSERT ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] TO [pegasus_web_runtime_role];");
                migrationBuilder.Sql(
                    "REVOKE DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] FROM [pegasus_worker_runtime_role];");
                migrationBuilder.Sql(
                    "GRANT DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_worker_runtime_role];");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "StaffChosen", table: "WhatsAppBurstClaims");
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql(
                    "REVOKE INSERT ON OBJECT::[dbo].[WhatsAppBurstClaims] FROM [pegasus_web_runtime_role];");
                migrationBuilder.Sql(
                    "REVOKE INSERT ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] FROM [pegasus_web_runtime_role];");
                migrationBuilder.Sql(
                    "DENY DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_worker_runtime_role];");
            }
        }
    }
}
