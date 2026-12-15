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
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "ScheduledMail");
}
