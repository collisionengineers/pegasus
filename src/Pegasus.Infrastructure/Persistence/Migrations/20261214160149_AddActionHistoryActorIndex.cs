using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddActionHistoryActorIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ActionHistory_ActorSubjectId_OccurredAtUtc_Id",
                table: "ActionHistory",
                columns: new[] { "ActorSubjectId", "OccurredAtUtc", "Id" },
                descending: new[] { false, true, true })
                .Annotation("SqlServer:Include", new[] { "AggregateType", "AggregateId", "EventKind", "ActorKind", "Outcome", "CorrelationId" })
                .Annotation("SqlServer:Online", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ActionHistory_ActorSubjectId_OccurredAtUtc_Id",
                table: "ActionHistory");
        }
    }
}
