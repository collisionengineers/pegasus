using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIntakeRecordNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IntakeRecordNotes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ImageIntakeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UnidentifiedItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ActorKind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ActorSubjectId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ActorRolesJson = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ViaConnector = table.Column<bool>(type: "bit", nullable: false),
                    OccurredAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    OperationKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    RequestHash = table.Column<string>(type: "nchar(64)", fixedLength: true, maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntakeRecordNotes", x => x.Id);
                    table.CheckConstraint("CK_IntakeRecordNotes_OneOwner", "([ImageIntakeId] IS NOT NULL AND [UnidentifiedItemId] IS NULL) OR ([ImageIntakeId] IS NULL AND [UnidentifiedItemId] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_IntakeRecordNotes_ImageIntakes_ImageIntakeId",
                        column: x => x.ImageIntakeId,
                        principalTable: "ImageIntakes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_IntakeRecordNotes_UnidentifiedItems_UnidentifiedItemId",
                        column: x => x.UnidentifiedItemId,
                        principalTable: "UnidentifiedItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ImageIntakes_MergedIntoCaseId",
                table: "ImageIntakes",
                column: "MergedIntoCaseId",
                filter: "[MergedIntoCaseId] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "ImageIntakeReference", "SubmissionGroupId", "OriginReceiptId", "SourceChannel", "LifecycleState" });

            migrationBuilder.CreateIndex(
                name: "IX_IntakeRecordNotes_ImageIntakeId_OccurredAtUtc_Id",
                table: "IntakeRecordNotes",
                columns: new[] { "ImageIntakeId", "OccurredAtUtc", "Id" },
                descending: new[] { false, true, true },
                filter: "[ImageIntakeId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_IntakeRecordNotes_ImageIntakeId_OperationKey",
                table: "IntakeRecordNotes",
                columns: new[] { "ImageIntakeId", "OperationKey" },
                unique: true,
                filter: "[ImageIntakeId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_IntakeRecordNotes_UnidentifiedItemId_OccurredAtUtc_Id",
                table: "IntakeRecordNotes",
                columns: new[] { "UnidentifiedItemId", "OccurredAtUtc", "Id" },
                descending: new[] { false, true, true },
                filter: "[UnidentifiedItemId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_IntakeRecordNotes_UnidentifiedItemId_OperationKey",
                table: "IntakeRecordNotes",
                columns: new[] { "UnidentifiedItemId", "OperationKey" },
                unique: true,
                filter: "[UnidentifiedItemId] IS NOT NULL");

            // Notes are append-only: the Web reads and adds them; nothing updates or deletes one.
            migrationBuilder.Sql("""
                GRANT SELECT, INSERT ON OBJECT::[dbo].[IntakeRecordNotes] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[IntakeRecordNotes] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[IntakeRecordNotes] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IntakeRecordNotes");

            migrationBuilder.DropIndex(
                name: "IX_ImageIntakes_MergedIntoCaseId",
                table: "ImageIntakes");
        }
    }
}
