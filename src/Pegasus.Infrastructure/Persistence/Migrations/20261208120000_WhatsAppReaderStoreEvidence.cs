using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261208120000_WhatsAppReaderStoreEvidence")]
public partial class WhatsAppReaderStoreEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "LastStoreChangeUtc", table: "WhatsAppBridgeStates", type: "datetimeoffset", nullable: true);
        migrationBuilder.AddColumn<string>(name: "PayloadJson", table: "WhatsAppMessageReaderObservations", type: "nvarchar(max)", nullable: true);
        migrationBuilder.CreateTable(
            name: "WhatsAppReceiptReaderObservations",
            columns: table => new
            {
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ReaderId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false, collation: "Latin1_General_100_BIN2"),
                ReceiverJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppReceiptReaderObservations", x => new { x.MessageId, x.ReaderId, x.ReceiverJid });
                table.ForeignKey("FK_WhatsAppReceiptReaderObservations_RetainedWhatsAppMessages_MessageId", x => x.MessageId,
                    "RetainedWhatsAppMessages", "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppReceiptReaderObservations] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppReceiptReaderObservations] TO [pegasus_web_runtime_role];
            GRANT SELECT, DELETE ON OBJECT::[dbo].[WhatsAppReceiptReaderObservations] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("WhatsAppReceiptReaderObservations");
        migrationBuilder.DropColumn(name: "PayloadJson", table: "WhatsAppMessageReaderObservations");
        migrationBuilder.DropColumn(name: "LastStoreChangeUtc", table: "WhatsAppBridgeStates");
    }
}
