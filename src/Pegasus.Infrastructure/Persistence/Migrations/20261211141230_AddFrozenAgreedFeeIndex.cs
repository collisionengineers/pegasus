using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFrozenAgreedFeeIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CaseReportGenerations_Id",
                table: "CaseReportGenerations",
                column: "Id")
                .Annotation("SqlServer:Include", new[] { "FrozenAgreedFee" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CaseReportGenerations_Id",
                table: "CaseReportGenerations");
        }
    }
}
