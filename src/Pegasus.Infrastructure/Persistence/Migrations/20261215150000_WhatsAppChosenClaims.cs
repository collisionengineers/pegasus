using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Allows Web claims, records their origin and permits Worker release.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215150000_WhatsAppChosenClaims")]
public partial class WhatsAppChosenClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(name: "StaffChosen", table: "WhatsAppBurstClaims",
            type: "bit", nullable: false, defaultValue: false);
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql("GRANT INSERT ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_web_runtime_role];");
            migrationBuilder.Sql("GRANT INSERT ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] TO [pegasus_web_runtime_role];");
            migrationBuilder.Sql("REVOKE DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] FROM [pegasus_worker_runtime_role];");
            migrationBuilder.Sql("GRANT DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_worker_runtime_role];");
            migrationBuilder.Sql("GRANT DELETE ON OBJECT::[dbo].[IntakeSubmissionGroups] TO [pegasus_worker_runtime_role];");
            migrationBuilder.Sql("GRANT SELECT ON OBJECT::[dbo].[IntakeSubmissionGroupHistory] TO [pegasus_worker_runtime_role];");
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "StaffChosen", table: "WhatsAppBurstClaims");
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql("REVOKE INSERT ON OBJECT::[dbo].[WhatsAppBurstClaims] FROM [pegasus_web_runtime_role];");
            migrationBuilder.Sql("REVOKE INSERT ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] FROM [pegasus_web_runtime_role];");
            migrationBuilder.Sql("DENY DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_worker_runtime_role];");
            migrationBuilder.Sql("REVOKE DELETE ON OBJECT::[dbo].[IntakeSubmissionGroups] FROM [pegasus_worker_runtime_role];");
            migrationBuilder.Sql("REVOKE SELECT ON OBJECT::[dbo].[IntakeSubmissionGroupHistory] FROM [pegasus_worker_runtime_role];");
        }
    }
}
