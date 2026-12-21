using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Two reads the Worker makes every minute seek instead of reading the whole table: a staged receipt by its storage key, and the oldest expired content cache entries (#2860). Additive; indexes only, no data changes.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261218100000_SweepLookupIndexes")]
public partial class SweepLookupIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_IntakeStagedReceipts_StorageKey",
            table: "IntakeStagedReceipts",
            column: "StorageKey");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentContentCacheEntries_ExpiresAtUtc",
            table: "DocumentContentCacheEntries",
            column: "ExpiresAtUtc")
            .Annotation("SqlServer:Include", new[] { "ReadLeaseExpiresAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_DocumentContentCacheEntries_ExpiresAtUtc",
            table: "DocumentContentCacheEntries");

        migrationBuilder.DropIndex(
            name: "IX_IntakeStagedReceipts_StorageKey",
            table: "IntakeStagedReceipts");
    }
}
