using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PegasusDbContext))]
[Migration("20261208100000_AddWhatsAppReaderObservations")]
public partial class AddWhatsAppReaderObservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WhatsAppMessageReaderObservations",
            columns: table => new
            {
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ReaderId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false, collation: "Latin1_General_100_BIN2"),
                FirstSeenUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastSeenUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppMessageReaderObservations", x => new { x.MessageId, x.ReaderId });
                table.ForeignKey("FK_WhatsAppMessageReaderObservations_RetainedWhatsAppMessages_MessageId", x => x.MessageId,
                    "RetainedWhatsAppMessages", "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateTable(
            name: "WhatsAppMediaReaderObservations",
            columns: table => new
            {
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ReaderId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false, collation: "Latin1_General_100_BIN2"),
                Sha256 = table.Column<string>(type: "nchar(64)", maxLength: 64, nullable: false, fixedLength: true, collation: "Latin1_General_100_BIN2"),
                FirstSeenUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastSeenUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                PutBytes = table.Column<long>(type: "bigint", nullable: false),
                PutCount = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppMediaReaderObservations", x => new { x.MessageId, x.ReaderId, x.Sha256 });
                table.ForeignKey("FK_WhatsAppMediaReaderObservations_RetainedWhatsAppMessages_MessageId", x => x.MessageId,
                    "RetainedWhatsAppMessages", "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex("IX_WhatsAppMessageReaderObservations_ReaderId_FirstSeenUtc",
            "WhatsAppMessageReaderObservations", new[] { "ReaderId", "FirstSeenUtc" });
        migrationBuilder.CreateIndex("IX_WhatsAppMediaReaderObservations_ReaderId_FirstSeenUtc",
            "WhatsAppMediaReaderObservations", new[] { "ReaderId", "FirstSeenUtc" });
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppMessageReaderObservations] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppMediaReaderObservations] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppMessageReaderObservations] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppMediaReaderObservations] TO [pegasus_web_runtime_role];
            GRANT SELECT, DELETE ON OBJECT::[dbo].[WhatsAppMessageReaderObservations] TO [pegasus_worker_runtime_role];
            GRANT SELECT, DELETE ON OBJECT::[dbo].[WhatsAppMediaReaderObservations] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("WhatsAppMediaReaderObservations");
        migrationBuilder.DropTable("WhatsAppMessageReaderObservations");
    }
}
