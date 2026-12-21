using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Records who raised, acknowledged or cancelled a Case alert and who pinned a note as an actor
    /// kind and subject in place of a staff id, so the Automation Actor acts under its own identity.
    /// Non-additive: forward-only on the destructive route.
    /// </summary>
    public partial class CaseActivityActorIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CaseAlerts_Cancellation",
                table: "CaseAlerts");

            migrationBuilder.DropPrimaryKey(
                name: "PK_CaseAlertAcknowledgements",
                table: "CaseAlertAcknowledgements");

            migrationBuilder.AddColumn<string>(
                name: "PinnedByActorKind",
                table: "CaseNotePins",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "PinnedByActorSubjectId",
                table: "CaseNotePins",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "CancelledByActorKind",
                table: "CaseAlerts",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelledByActorSubjectId",
                table: "CaseAlerts",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RaisedByActorKind",
                table: "CaseAlerts",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "RaisedByActorSubjectId",
                table: "CaseAlerts",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ActorKind",
                table: "CaseAlertAcknowledgements",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ActorSubjectId",
                table: "CaseAlertAcknowledgements",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "",
                collation: "Latin1_General_100_BIN2");

            // Carries every existing row across as the member of staff who acted. A staff subject is the
            // GUID in lower-case "D" form, as CaseActivityActor.Staff writes it; CONVERT gives upper case.
            // Each statement runs through EXEC so the batch compiles before the new columns exist.
            migrationBuilder.Sql("""
                EXEC(N'UPDATE [CaseNotePins]
                       SET [PinnedByActorKind] = N''Staff'',
                           [PinnedByActorSubjectId] = LOWER(CONVERT(nvarchar(36), [PinnedByStaffId]))');
                EXEC(N'UPDATE [CaseAlerts]
                       SET [RaisedByActorKind] = N''Staff'',
                           [RaisedByActorSubjectId] = LOWER(CONVERT(nvarchar(36), [RaisedByStaffId])),
                           [CancelledByActorKind] = CASE WHEN [CancelledByStaffId] IS NULL THEN NULL ELSE N''Staff'' END,
                           [CancelledByActorSubjectId] = LOWER(CONVERT(nvarchar(36), [CancelledByStaffId]))');
                EXEC(N'UPDATE [CaseAlertAcknowledgements]
                       SET [ActorKind] = N''Staff'',
                           [ActorSubjectId] = LOWER(CONVERT(nvarchar(36), [StaffId]))');
                EXEC(N'IF EXISTS (SELECT 1 FROM [CaseNotePins]
                                  WHERE [PinnedByActorKind] <> N''Staff'' OR LEN([PinnedByActorSubjectId]) <> 36)
                          OR EXISTS (SELECT 1 FROM [CaseAlerts]
                                  WHERE [RaisedByActorKind] <> N''Staff'' OR LEN([RaisedByActorSubjectId]) <> 36
                                     OR ([CancelledByStaffId] IS NULL AND ([CancelledByActorKind] IS NOT NULL OR [CancelledByActorSubjectId] IS NOT NULL))
                                     OR ([CancelledByStaffId] IS NOT NULL AND ([CancelledByActorKind] IS NULL OR LEN([CancelledByActorSubjectId]) <> 36)))
                          OR EXISTS (SELECT 1 FROM [CaseAlertAcknowledgements]
                                  WHERE [ActorKind] <> N''Staff'' OR LEN([ActorSubjectId]) <> 36)
                           THROW 51000, ''Case activity rows were not all carried to an actor identity.'', 1;');
                """);

            migrationBuilder.DropColumn(
                name: "PinnedByStaffId",
                table: "CaseNotePins");

            migrationBuilder.DropColumn(
                name: "CancelledByStaffId",
                table: "CaseAlerts");

            migrationBuilder.DropColumn(
                name: "RaisedByStaffId",
                table: "CaseAlerts");

            migrationBuilder.DropColumn(
                name: "StaffId",
                table: "CaseAlertAcknowledgements");

            migrationBuilder.AddPrimaryKey(
                name: "PK_CaseAlertAcknowledgements",
                table: "CaseAlertAcknowledgements",
                columns: new[] { "AlertId", "ActorKind", "ActorSubjectId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_CaseAlerts_Cancellation",
                table: "CaseAlerts",
                sql: "([CancelledByActorKind] IS NULL AND [CancelledByActorSubjectId] IS NULL AND [CancelledAtUtc] IS NULL) OR ([CancelledByActorKind] IS NOT NULL AND [CancelledByActorSubjectId] IS NOT NULL AND [CancelledAtUtc] IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("The Case activity actor identity conversion is forward-only.");
    }
}
