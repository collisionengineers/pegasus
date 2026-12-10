using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCaseDeclaredReportSends : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CaseDeclaredReportSends",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Channel = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    MailboxId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MailboxAddress = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    MarkedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    MarkedByKind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    MarkedBySubjectId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    MarkedViaConnector = table.Column<bool>(type: "bit", nullable: false),
                    CreditedEngineerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GenerationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UndoneAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ReplacementEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CaseDeclaredReportSends", x => x.Id);
                    table.CheckConstraint("CK_CaseDeclaredReportSends_ChannelMailbox", "([Channel] = N'Email' AND [MailboxId] IS NOT NULL AND [MailboxAddress] IS NOT NULL) OR ([Channel] = N'WhatsApp' AND [MailboxId] IS NULL AND [MailboxAddress] IS NULL)");
                    table.ForeignKey(
                        name: "FK_CaseDeclaredReportSends_ApprovedMailboxes_MailboxId",
                        column: x => x.MailboxId,
                        principalTable: "ApprovedMailboxes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CaseDeclaredReportSends_CaseReportGenerations_GenerationId",
                        column: x => x.GenerationId,
                        principalTable: "CaseReportGenerations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CaseDeclaredReportSends_CaseReportSentEvidence_ReplacementEvidenceId",
                        column: x => x.ReplacementEvidenceId,
                        principalTable: "CaseReportSentEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CaseDeclaredReportSends_CaseWorks_WorkId",
                        column: x => x.WorkId,
                        principalTable: "CaseWorks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CaseDeclaredReportSends_GenerationId",
                table: "CaseDeclaredReportSends",
                column: "GenerationId");

            migrationBuilder.CreateIndex(
                name: "IX_CaseDeclaredReportSends_MailboxId",
                table: "CaseDeclaredReportSends",
                column: "MailboxId");

            migrationBuilder.CreateIndex(
                name: "IX_CaseDeclaredReportSends_ReplacementEvidenceId",
                table: "CaseDeclaredReportSends",
                column: "ReplacementEvidenceId");

            migrationBuilder.CreateIndex(
                name: "IX_CaseDeclaredReportSends_WorkId",
                table: "CaseDeclaredReportSends",
                column: "WorkId",
                unique: true,
                filter: "[UndoneAtUtc] IS NULL");

            migrationBuilder.Sql("""
                GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[CaseDeclaredReportSends] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[CaseDeclaredReportSends] TO [pegasus_web_runtime_role];
                GRANT SELECT ON OBJECT::[dbo].[CaseDeclaredReportSends] TO [pegasus_worker_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[CaseDeclaredReportSends] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CaseDeclaredReportSends");
        }
    }
}
