using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCaseImageFilings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CaseImageFilings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Sha256 = table.Column<string>(type: "nchar(64)", fixedLength: true, maxLength: 64, nullable: false),
                    IntakeAssetId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    StagedReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RequestFingerprint = table.Column<string>(type: "nchar(64)", fixedLength: true, maxLength: 64, nullable: true),
                    OwnsHash = table.Column<bool>(type: "bit", nullable: false),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    VersionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ReleasedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    OverriddenBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    OverriddenAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CaseImageFilings", x => x.Id);
                    table.CheckConstraint("CK_CaseImageFilings_Override", "([OverriddenAtUtc] IS NULL AND [OverriddenBy] IS NULL) OR ([OverriddenAtUtc] IS NOT NULL AND [OverriddenBy] IS NOT NULL AND [OwnsHash] = 0 AND [ReleasedAtUtc] IS NULL AND ([IntakeAssetId] IS NOT NULL OR [StagedReceiptId] IS NOT NULL))");
                    table.CheckConstraint("CK_CaseImageFilings_Release", "[ReleasedAtUtc] IS NULL OR [OwnsHash] = 0");
                    table.CheckConstraint("CK_CaseImageFilings_Version", "[VersionId] IS NULL OR [OwnsHash] = 1 OR [OverriddenAtUtc] IS NOT NULL OR [ReleasedAtUtc] IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_CaseImageFilings_Cases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "Cases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CaseImageFilings_DocumentVersions_VersionId",
                        column: x => x.VersionId,
                        principalTable: "DocumentVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CaseImageFilings_IntakeAssets_IntakeAssetId",
                        column: x => x.IntakeAssetId,
                        principalTable: "IntakeAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CaseImageFilings_IntakeStagedReceipts_StagedReceiptId",
                        column: x => x.StagedReceiptId,
                        principalTable: "IntakeStagedReceipts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CaseImageFilings_CaseId_OperationKey",
                table: "CaseImageFilings",
                columns: new[] { "CaseId", "OperationKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CaseImageFilings_CaseId_Sha256",
                table: "CaseImageFilings",
                columns: new[] { "CaseId", "Sha256" },
                unique: true,
                filter: "[OwnsHash] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_CaseImageFilings_IntakeAssetId",
                table: "CaseImageFilings",
                column: "IntakeAssetId",
                filter: "[IntakeAssetId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CaseImageFilings_StagedReceiptId",
                table: "CaseImageFilings",
                column: "StagedReceiptId",
                filter: "[StagedReceiptId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CaseImageFilings_VersionId",
                table: "CaseImageFilings",
                column: "VersionId",
                unique: true,
                filter: "[VersionId] IS NOT NULL");

            // Filing decisions are kept: both hosts read, add and settle them; nothing deletes one.
            migrationBuilder.Sql("""
                GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[CaseImageFilings] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[CaseImageFilings] TO [pegasus_web_runtime_role];
                GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[CaseImageFilings] TO [pegasus_worker_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[CaseImageFilings] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CaseImageFilings");
        }
    }
}
