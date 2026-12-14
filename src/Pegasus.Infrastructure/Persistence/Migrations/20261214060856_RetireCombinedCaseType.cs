using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RetireCombinedCaseType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Stop before changing the schema if the current evidence or any
            // Principal's rules need a decision under the serving version.
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM [dbo].[Cases]
                           WHERE DATALENGTH([Type]) <> DATALENGTH(RTRIM([Type]))
                              OR [Type] COLLATE Latin1_General_100_BIN2 NOT IN (N'inspection', N'inspection_and_audit', N'audit', N'triage'))
                    OR EXISTS (SELECT 1 FROM [dbo].[IntakeMailClassificationDecisions]
                               WHERE DATALENGTH([CaseType]) <> DATALENGTH(RTRIM([CaseType]))
                                  OR [CaseType] COLLATE Latin1_General_100_BIN2 NOT IN (N'inspection', N'inspection_and_audit', N'audit'))
                    OR EXISTS (SELECT 1 FROM [dbo].[IntakeAllocationAttempts]
                               WHERE DATALENGTH([CaseType]) <> DATALENGTH(RTRIM([CaseType]))
                                  OR [CaseType] COLLATE Latin1_General_100_BIN2 NOT IN (N'inspection', N'inspection_and_audit', N'audit'))
                    THROW 51601, 'Unknown Case or intake type. Reconcile before conversion.', 1;

                IF EXISTS (
                    SELECT 1
                    FROM [dbo].[Principals] AS p
                    CROSS APPLY OPENJSON(p.[ReportSendingRulesJson], '$.rules') AS r
                    CROSS APPLY OPENJSON(r.[value], '$.if') AS g
                    CROSS APPLY OPENJSON(g.[value]) AS c
                    OUTER APPLY OPENJSON(c.[value], '$.values') AS operand
                    WHERE JSON_VALUE(c.[value], '$.fact') = N'CaseType'
                      AND (operand.[value] IS NULL
                           OR DATALENGTH(operand.[value]) <> DATALENGTH(RTRIM(operand.[value]))
                           OR operand.[value] COLLATE Latin1_General_100_BIN2 NOT IN (N'Inspection', N'Audit')))
                    THROW 51602, 'A Principal has a report sending rule that needs a Case type decision.', 1;

                IF EXISTS (
                    SELECT 1
                    FROM [dbo].[PrincipalSubmissions] AS p
                    CROSS APPLY (VALUES (JSON_VALUE(p.[DeclaredInstructionJson], '$.caseType'))) AS declaration([type])
                    WHERE declaration.[type] IS NULL
                       OR DATALENGTH(declaration.[type]) <> DATALENGTH(RTRIM(declaration.[type]))
                       OR declaration.[type] COLLATE Latin1_General_100_BIN2 NOT IN (N'Inspection', N'Audit', N'Triage', N'InspectionAndAudit')
                       OR (declaration.[type] = N'InspectionAndAudit' AND NOT EXISTS (
                           SELECT 1
                           FROM [dbo].[IntakeStagedReceipts] AS s
                           JOIN [dbo].[IntakeWorkItems] AS w ON w.[StagedReceiptId] = s.[Id]
                           JOIN [dbo].[CaseIntakeLinks] AS l ON l.[IntakeReceiptId] = w.[ProcessedReceiptId]
                           JOIN [dbo].[Cases] AS c ON c.[Id] = l.[CaseId]
                           WHERE s.[SourceChannel] = N'principal_api'
                             AND s.[ExternalReceiptToken] = LOWER(REPLACE(CONVERT(nvarchar(36), p.[Id]), N'-', N''))
                             AND w.[State] = N'completed' AND w.[CompletedAtUtc] IS NOT NULL
                             AND c.[PrincipalId] = p.[PrincipalId] AND c.[Type] = N'inspection_and_audit')))
                    THROW 51603, 'Resolve outstanding or unknown Principal declarations before conversion.', 1;
                """);

            // The old PCH/QDOS mailbox route promoted an Inspection after
            // hashing it. Check that one surviving request against the v1
            // AllocateIntake.CommandHash material, including the receipt version.
            // An unrepeatable request must finish before the switch.
            migrationBuilder.Sql(
                """
                IF EXISTS (
                    SELECT 1
                    FROM [dbo].[IntakeAllocationAttempts] AS a
                    LEFT JOIN [dbo].[IntakeReceipts] AS r ON r.[Id] = a.[IntakeReceiptId]
                    LEFT JOIN [dbo].[IntakeMailClassificationDecisions] AS d ON d.[IntakeReceiptId] = a.[IntakeReceiptId]
                    CROSS APPLY (
                        SELECT (
                            SELECT 1 AS [SchemaVersion],
                                   CASE a.[Kind] WHEN N'automatic' THEN 'Automatic' WHEN N'staff_create' THEN 'StaffCreate' END AS [Kind],
                                   LOWER(CONVERT(char(36), a.[IntakeReceiptId])) AS [Command.ReceiptId],
                                   a.[ExpectedReceiptVersion] AS [Command.ExpectedReceiptVersion],
                                   0 AS [Command.CaseType],
                                   a.[PrincipalCode] AS [Command.PrincipalCode],
                                   a.[InstructionComplete] AS [Command.Completeness.InstructionComplete],
                                   a.[ImagesComplete] AS [Command.Completeness.ImagesComplete],
                                   LOWER(CONVERT(char(36), a.[StandaloneAuditEvidenceId])) AS [Command.StandaloneAuditEvidenceId],
                                   CONVERT(char(10), a.[AcceptedInspectionDeadline], 23) AS [Command.AcceptedInspectionDeadline],
                                   a.[ActorKind] AS [ActorKind], a.[ActorSubjectId] AS [SubjectId],
                                   JSON_QUERY(N'[]') AS [Roles],
                                   a.[OperationKey] AS [OperationKey], a.[Reason] AS [Reason]
                            FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
                        ) AS [body]
                    ) AS material
                    WHERE a.[Status] = N'pending' AND a.[CaseType] = N'inspection_and_audit'
                      AND (a.[Kind] NOT IN (N'automatic', N'staff_create')
                           OR r.[Id] IS NULL OR r.[SourceChannel] <> N'mailbox' OR r.[Version] <> a.[ExpectedReceiptVersion]
                           OR a.[PrincipalCode] NOT IN (N'PCH', N'QDOS')
                           OR a.[ActorKind] NOT IN (N'SystemWorker', N'Automation') OR a.[ActorRolesJson] <> N'[]'
                           OR (a.[Kind] = N'automatic' AND COALESCE(d.[CaseType], N'') NOT IN (N'inspection', N'inspection_and_audit'))
                           OR a.[CommandHash] <> LOWER(CONVERT(char(64),
                               HASHBYTES('SHA2_256', CONVERT(varchar(max), material.[body] COLLATE Latin1_General_100_BIN2_UTF8)), 2))))
                    THROW 51604, 'Resolve the original pending allocation command before conversion.', 1;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases");

            // Convert each live value independently. References, work, immutable
            // snapshots, declarations and the original request hashes stay intact.
            migrationBuilder.Sql(
                """
                UPDATE [dbo].[Cases] SET [Type] = N'inspection' WHERE [Type] = N'inspection_and_audit';
                UPDATE [dbo].[IntakeMailClassificationDecisions] SET [CaseType] = N'inspection'
                WHERE [CaseType] = N'inspection_and_audit';
                UPDATE [dbo].[IntakeAllocationAttempts] SET [CaseType] = N'inspection'
                WHERE [CaseType] = N'inspection_and_audit';
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_IntakeMailClassificationDecisions_CaseType",
                table: "IntakeMailClassificationDecisions",
                sql: "[CaseType] IS NULL OR [CaseType] IN (N'inspection', N'audit')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_IntakeAllocationAttempts_CaseType",
                table: "IntakeAllocationAttempts",
                sql: "[CaseType] IS NULL OR [CaseType] IN (N'inspection', N'audit')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases",
                sql: "[AuditReference] IS NULL OR ([Type] = N'inspection' AND [AuditReference] = N'a.' + [Reference]) OR ([Type] = N'audit' AND LEFT([Reference], 2) = N'a.' AND LEN([Reference]) > 2 AND [AuditReference] = STUFF([Reference], 1, 2, N'ap.'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Cases_Type",
                table: "Cases",
                sql: "[Type] IN (N'inspection', N'audit', N'triage')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException(
                "Converted Cases and intake decisions cannot be distinguished from other Inspections. This migration is forward only.");
    }
}
