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
            // Every staff action writes this table and the index is created on
            // production while Pegasus is serving, so it is built online where
            // the engine can: Azure SQL (5), Managed Instance (8) and
            // Enterprise or Developer (3). Express and LocalDB (4) and Standard
            // (2) build it offline.
            migrationBuilder.Sql(
                """
                DECLARE @create nvarchar(max) = N'CREATE INDEX [IX_ActionHistory_ActorSubjectId_OccurredAtUtc_Id]
                    ON [ActionHistory] ([ActorSubjectId], [OccurredAtUtc] DESC, [Id] DESC)
                    INCLUDE ([AggregateType], [AggregateId], [EventKind], [ActorKind], [Outcome], [CorrelationId])';
                IF CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
                    SET @create += N' WITH (ONLINE = ON)';
                EXEC sp_executesql @create;
                """);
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
