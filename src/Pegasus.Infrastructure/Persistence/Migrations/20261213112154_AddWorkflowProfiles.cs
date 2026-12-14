using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkflowProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RequireImages",
                table: "WorkflowConfigurations");

            migrationBuilder.DropColumn(
                name: "RequireInstructions",
                table: "WorkflowConfigurations");

            migrationBuilder.AddColumn<Guid>(
                name: "WorkflowProfileId",
                table: "Principals",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("3b8f0f52-6a0d-4c1e-9d57-2f4c6f1b7a10"));

            migrationBuilder.CreateTable(
                name: "WorkflowProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    RequireClaimantName = table.Column<bool>(type: "bit", nullable: false),
                    RequireClaimNumber = table.Column<bool>(type: "bit", nullable: false),
                    RequireVehicleRegistration = table.Column<bool>(type: "bit", nullable: false),
                    RequireVehicleMake = table.Column<bool>(type: "bit", nullable: false),
                    RequireVehicleModel = table.Column<bool>(type: "bit", nullable: false),
                    RequireVehicleMileage = table.Column<bool>(type: "bit", nullable: false),
                    RequireIncidentDate = table.Column<bool>(type: "bit", nullable: false),
                    RequireInspectionAddress = table.Column<bool>(type: "bit", nullable: false),
                    RequireImages = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowProfiles", x => x.Id);
                    table.CheckConstraint("CK_WorkflowProfiles_Name", "[Name] <> ''");
                    table.CheckConstraint("CK_WorkflowProfiles_Version", "[Version] > 0");
                });

            migrationBuilder.InsertData(
                table: "WorkflowProfiles",
                columns: new[] { "Id", "Name", "RequireClaimNumber", "RequireClaimantName", "RequireImages", "RequireIncidentDate", "RequireInspectionAddress", "RequireVehicleMake", "RequireVehicleMileage", "RequireVehicleModel", "RequireVehicleRegistration", "Version" },
                values: new object[] { new Guid("3b8f0f52-6a0d-4c1e-9d57-2f4c6f1b7a10"), "Default", true, true, true, true, true, true, true, true, true, 1 });

            migrationBuilder.CreateIndex(
                name: "IX_Principals_WorkflowProfileId",
                table: "Principals",
                column: "WorkflowProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowProfiles_Name",
                table: "WorkflowProfiles",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Principals_WorkflowProfiles_WorkflowProfileId",
                table: "Principals",
                column: "WorkflowProfileId",
                principalTable: "WorkflowProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""
                GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WorkflowProfiles] TO [pegasus_web_runtime_role];
                GRANT SELECT ON OBJECT::[dbo].[WorkflowProfiles] TO [pegasus_worker_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[WorkflowProfiles] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Principals_WorkflowProfiles_WorkflowProfileId",
                table: "Principals");

            migrationBuilder.DropTable(
                name: "WorkflowProfiles");

            migrationBuilder.DropIndex(
                name: "IX_Principals_WorkflowProfileId",
                table: "Principals");

            migrationBuilder.DropColumn(
                name: "WorkflowProfileId",
                table: "Principals");

            migrationBuilder.AddColumn<bool>(
                name: "RequireImages",
                table: "WorkflowConfigurations",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequireInstructions",
                table: "WorkflowConfigurations",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.UpdateData(
                table: "WorkflowConfigurations",
                keyColumn: "Id",
                keyValue: "case-workflow",
                columns: new[] { "RequireImages", "RequireInstructions" },
                values: new object[] { true, true });
        }
    }
}
