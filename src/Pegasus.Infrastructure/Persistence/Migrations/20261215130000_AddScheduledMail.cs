using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

public partial class AddScheduledMail : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ScheduledMail",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ActorSubjectId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                DueUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                MailboxId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                OperationKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Payload = table.Column<string>(type: "nvarchar(max)", nullable: false),
                State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_ScheduledMail", x => x.Id));

        migrationBuilder.CreateIndex("IX_ScheduledMail_CaseId", "ScheduledMail", "CaseId");
        migrationBuilder.CreateIndex("IX_ScheduledMail_State_DueUtc", "ScheduledMail", new[] { "State", "DueUtc" });
        migrationBuilder.CreateIndex("IX_ScheduledMail_ActorSubjectId_MailboxId_OperationKey", "ScheduledMail",
            new[] { "ActorSubjectId", "MailboxId", "OperationKey" }, unique: true);

        // Recheck the original sender and complete an accepted draft reply
        // through the same store as a send from Web.
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[ScheduledMail] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[ScheduledMail] TO [pegasus_web_runtime_role];
            GRANT SELECT, UPDATE ON OBJECT::[dbo].[ScheduledMail] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[ScheduledMail] TO [pegasus_worker_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[AspNetUsers] TO [pegasus_worker_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[AspNetUserRoles] TO [pegasus_worker_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[AspNetRoles] TO [pegasus_worker_runtime_role];
            GRANT SELECT, UPDATE ON OBJECT::[dbo].[AiJobs] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            REVOKE SELECT, UPDATE ON OBJECT::[dbo].[AiJobs] FROM [pegasus_worker_runtime_role];
            REVOKE SELECT ON OBJECT::[dbo].[AspNetRoles] FROM [pegasus_worker_runtime_role];
            REVOKE SELECT ON OBJECT::[dbo].[AspNetUserRoles] FROM [pegasus_worker_runtime_role];
            REVOKE SELECT ON OBJECT::[dbo].[AspNetUsers] FROM [pegasus_worker_runtime_role];
            """);
        migrationBuilder.DropTable(name: "ScheduledMail");
    }
}
