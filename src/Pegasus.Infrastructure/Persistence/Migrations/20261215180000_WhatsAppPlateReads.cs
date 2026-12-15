using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Keeps the plate read taken of a WhatsApp picture before its set is claimed. Additive; no backfill.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215180000_WhatsAppPlateReads")]
public partial class WhatsAppPlateReads : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateBlobKey",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(400)",
            maxLength: 400,
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "PreClaimPlateConfidence",
            table: "RetainedWhatsAppMessages",
            type: "float",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateEngineKey",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateEngineVersion",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateFailureCode",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateFailureReason",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateModelHashes",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateOutcome",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateRegistration",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(20)",
            maxLength: 20,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreClaimPlateSha256",
            table: "RetainedWhatsAppMessages",
            type: "nchar(64)",
            fixedLength: true,
            maxLength: 64,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "PreClaimPlateBlobKey",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateConfidence",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateEngineKey",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateEngineVersion",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateFailureCode",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateFailureReason",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateModelHashes",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateOutcome",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateRegistration",
            table: "RetainedWhatsAppMessages");

        migrationBuilder.DropColumn(
            name: "PreClaimPlateSha256",
            table: "RetainedWhatsAppMessages");
    }
}
