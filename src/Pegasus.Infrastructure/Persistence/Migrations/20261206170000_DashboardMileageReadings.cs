using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Additive: retain one dashboard reader outcome per picture and operation.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261206170000_DashboardMileageReadings")]
public partial class DashboardMileageReadings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DashboardMileageReadings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                IntakeReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                IntakeAssetId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ContentHash = table.Column<string>(type: "nchar(64)", fixedLength: true, maxLength: 64, nullable: false),
                LabelledDashboard = table.Column<bool>(type: "bit", nullable: false),
                Figure = table.Column<int>(type: "int", nullable: true),
                Unit = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                Confidence = table.Column<double>(type: "float", nullable: true),
                DeclineReason = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                EngineVersion = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                OperationKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DashboardMileageReadings", item => item.Id);
                table.ForeignKey("FK_DashboardMileageReadings_IntakeAssets_IntakeAssetId", item => item.IntakeAssetId, "IntakeAssets", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_DashboardMileageReadings_IntakeReceipts_IntakeReceiptId", item => item.IntakeReceiptId, "IntakeReceipts", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_DashboardMileageReadings_IntakeAssetId", "DashboardMileageReadings", "IntakeAssetId", unique: true);
        migrationBuilder.CreateIndex("IX_DashboardMileageReadings_IntakeReceiptId", "DashboardMileageReadings", "IntakeReceiptId");
        migrationBuilder.CreateIndex("IX_DashboardMileageReadings_OperationKey", "DashboardMileageReadings", "OperationKey", unique: true);
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT ON OBJECT::[dbo].[DashboardMileageReadings] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[DashboardMileageReadings] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[DashboardMileageReadings] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[DashboardMileageReadings] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("DashboardMileageReadings");
}
