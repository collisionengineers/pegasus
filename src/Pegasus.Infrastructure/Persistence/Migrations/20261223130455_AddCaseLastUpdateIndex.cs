using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCaseLastUpdateIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CaseWorkflowEvents_CaseId_OccurredAtUtc_AfterVersion_Id",
                table: "CaseWorkflowEvents",
                columns: new[] { "CaseId", "OccurredAtUtc", "AfterVersion", "Id" },
                descending: new[] { false, true, true, true })
                .Annotation("SqlServer:Include", new[] { "EventType", "ActorKind", "Reason" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CaseWorkflowEvents_CaseId_OccurredAtUtc_AfterVersion_Id",
                table: "CaseWorkflowEvents");
        }
    }
}
