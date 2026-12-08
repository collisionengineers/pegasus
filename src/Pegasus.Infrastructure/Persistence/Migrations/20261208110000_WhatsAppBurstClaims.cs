using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261208110000_WhatsAppBurstClaims")]
public partial class WhatsAppBurstClaims : Migration
{
    private static readonly string[] PendingClaimColumns = ["LastAttemptedAtUtc", "ClaimedAtUtc", "FirstMessageId"];
    private static readonly string[] ClaimMemberOrdinalColumns = ["FirstMessageId", "Ordinal"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WhatsAppBurstClaims",
            columns: table => new
            {
                FirstMessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ChatId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                SubmissionToken = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false, collation: "Latin1_General_100_BIN2"),
                DeclaredCaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                FirstTimestampUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                ClaimedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastAttemptedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppBurstClaims", x => x.FirstMessageId);
                table.CheckConstraint("CK_WhatsAppBurstClaims_State", "[State] IN (N'Pending', N'Submitted', N'Skipped')");
                table.ForeignKey(
                    name: "FK_WhatsAppBurstClaims_WhatsAppChats_ChatId",
                    column: x => x.ChatId,
                    principalTable: "WhatsAppChats",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppBurstClaimMembers",
            columns: table => new
            {
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                FirstMessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Ordinal = table.Column<int>(type: "int", nullable: false),
                MemberToken = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false, collation: "Latin1_General_100_BIN2"),
                TimestampUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                StagedBlobKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                MimeType = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                FileName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppBurstClaimMembers", x => x.MessageId);
                table.ForeignKey(
                    name: "FK_WhatsAppBurstClaimMembers_RetainedWhatsAppMessages_MessageId",
                    column: x => x.MessageId,
                    principalTable: "RetainedWhatsAppMessages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_WhatsAppBurstClaimMembers_WhatsAppBurstClaims_FirstMessageId",
                    column: x => x.FirstMessageId,
                    principalTable: "WhatsAppBurstClaims",
                    principalColumn: "FirstMessageId",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppBurstClaims_ChatId",
            table: "WhatsAppBurstClaims",
            column: "ChatId");

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppBurstClaims_LastAttemptedAtUtc_ClaimedAtUtc_FirstMessageId",
            table: "WhatsAppBurstClaims",
            columns: PendingClaimColumns,
            filter: "[State] = N'Pending'");

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppBurstClaims_SubmissionToken",
            table: "WhatsAppBurstClaims",
            column: "SubmissionToken",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppBurstClaimMembers_FirstMessageId_Ordinal",
            table: "WhatsAppBurstClaimMembers",
            columns: ClaimMemberOrdinalColumns,
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppBurstClaimMembers_MemberToken",
            table: "WhatsAppBurstClaimMembers",
            column: "MemberToken",
            unique: true);

        migrationBuilder.Sql("""
            GRANT SELECT ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_web_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppBurstClaims] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WhatsAppBurstClaimMembers] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "WhatsAppBurstClaimMembers");
        migrationBuilder.DropTable(name: "WhatsAppBurstClaims");
    }
}
