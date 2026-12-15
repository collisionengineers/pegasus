using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Seeks a picture by its hash: whether Pegasus already holds the pictures of a WhatsApp set is asked before anything is created for it. Additive; an index only, no data changes.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215230000_DocumentVersionSha256Index")]
public partial class DocumentVersionSha256Index : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_DocumentVersions_Sha256",
            table: "DocumentVersions",
            column: "Sha256")
            .Annotation("SqlServer:Include", new[] { "DocumentId", "CustodyStatus" });

        migrationBuilder.CreateIndex(
            name: "IX_IntakeAssets_ContentHash",
            table: "IntakeAssets",
            column: "ContentHash")
            .Annotation("SqlServer:Include", new[] { "IntakeReceiptId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_IntakeAssets_ContentHash",
            table: "IntakeAssets");

        migrationBuilder.DropIndex(
            name: "IX_DocumentVersions_Sha256",
            table: "DocumentVersions");
    }
}
