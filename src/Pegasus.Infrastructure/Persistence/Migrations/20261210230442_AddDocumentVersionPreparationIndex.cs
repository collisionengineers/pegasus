using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDocumentVersionPreparationIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_DocumentVersions_CreatedAtUtc_Id",
                table: "DocumentVersions",
                columns: new[] { "CreatedAtUtc", "Id" },
                filter: "[CustodyStatus] = N'Confirmed' AND [IsCurrent] = 1 AND [IsLogicallyRemoved] = 0")
                .Annotation("SqlServer:Include", new[] { "DocumentId", "ContentLength", "MediaType", "Sha256" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DocumentVersions_CreatedAtUtc_Id",
                table: "DocumentVersions");
        }
    }
}
