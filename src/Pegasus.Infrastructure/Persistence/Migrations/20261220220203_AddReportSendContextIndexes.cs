using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReportSendContextIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_StaffMailSendOperations_ReportContext",
                table: "StaffMailSendOperations",
                column: "ContextId",
                filter: "[Purpose] = N'CaseReport' AND [State] = N'Sent' AND [ObservedSentAtUtc] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "ObservedSentAtUtc", "ProviderSentAtUtc", "ActorKind", "ActorSubjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_StaffMailSendOperations_SecondReportContext",
                table: "StaffMailSendOperations",
                column: "SecondContextId",
                filter: "[Purpose] = N'CaseReport' AND [State] = N'Sent' AND [ObservedSentAtUtc] IS NOT NULL AND [SecondContextId] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "ObservedSentAtUtc", "ProviderSentAtUtc", "ActorKind", "ActorSubjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_CaseReportGenerations_CaseId_ReportSends",
                table: "CaseReportGenerations",
                column: "CaseId")
                .Annotation("SqlServer:Include", new[] { "WorkId", "IsInitial" });

            // The covering index above replaces this one; it is dropped last so the
            // Case read is never without an index on CaseId.
            migrationBuilder.DropIndex(
                name: "IX_CaseReportGenerations_CaseId",
                table: "CaseReportGenerations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StaffMailSendOperations_ReportContext",
                table: "StaffMailSendOperations");

            migrationBuilder.DropIndex(
                name: "IX_StaffMailSendOperations_SecondReportContext",
                table: "StaffMailSendOperations");

            migrationBuilder.DropIndex(
                name: "IX_CaseReportGenerations_CaseId_ReportSends",
                table: "CaseReportGenerations");

            migrationBuilder.CreateIndex(
                name: "IX_CaseReportGenerations_CaseId",
                table: "CaseReportGenerations",
                column: "CaseId");
        }
    }
}
