using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Non-additive. Workflow profiles replace the two workflow-wide
    /// requirements, an Inspection can gain and lose its Audit, each Glass's
    /// estimate is bound to its work before the key is enforced, and the
    /// combined Case type is converted. Destructive route, forward only from
    /// the pre-SQL restore point.
    /// </summary>
    public partial class CaseLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Stop before changing the schema if the current evidence, any
            // Principal's rules or a Principal's declaration needs a decision under
            // the serving version.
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

            // The old PCH/QDOS mailbox route promoted an Inspection after hashing it.
            // Check each surviving request against the v1 AllocateIntake.CommandHash
            // material, including the receipt version. The hash covers the
            // completeness as asked, the row holds the draft's own, so either is
            // accepted. An unrepeatable request must finish before the switch.
            migrationBuilder.Sql(
                """
                IF EXISTS (
                    SELECT 1
                    FROM [dbo].[IntakeAllocationAttempts] AS a
                    LEFT JOIN [dbo].[IntakeReceipts] AS r ON r.[Id] = a.[IntakeReceiptId]
                    LEFT JOIN [dbo].[IntakeMailClassificationDecisions] AS d ON d.[IntakeReceiptId] = a.[IntakeReceiptId]
                    WHERE a.[Status] = N'pending' AND a.[CaseType] = N'inspection_and_audit'
                      AND (a.[Kind] NOT IN (N'automatic', N'staff_create')
                           OR r.[Id] IS NULL OR r.[SourceChannel] <> N'mailbox' OR r.[Version] <> a.[ExpectedReceiptVersion]
                           OR a.[PrincipalCode] NOT IN (N'PCH', N'QDOS')
                           OR a.[ActorKind] NOT IN (N'SystemWorker', N'Automation') OR a.[ActorRolesJson] <> N'[]'
                           OR (a.[Kind] = N'automatic' AND COALESCE(d.[CaseType], N'') NOT IN (N'inspection', N'inspection_and_audit'))
                           OR NOT EXISTS (
                                   SELECT 1
                                   FROM (VALUES (CONVERT(bit, 1)), (CONVERT(bit, 0))) AS asked([InstructionComplete])
                                   CROSS APPLY (
                                       SELECT (
                                           SELECT 1 AS [SchemaVersion],
                                                  CASE a.[Kind] WHEN N'automatic' THEN 'Automatic' WHEN N'staff_create' THEN 'StaffCreate' END AS [Kind],
                                                  LOWER(CONVERT(char(36), a.[IntakeReceiptId])) AS [Command.ReceiptId],
                                                  a.[ExpectedReceiptVersion] AS [Command.ExpectedReceiptVersion],
                                                  0 AS [Command.CaseType],
                                                  a.[PrincipalCode] AS [Command.PrincipalCode],
                                                  asked.[InstructionComplete] AS [Command.Completeness.InstructionComplete],
                                                  a.[ImagesComplete] AS [Command.Completeness.ImagesComplete],
                                                  LOWER(CONVERT(char(36), a.[StandaloneAuditEvidenceId])) AS [Command.StandaloneAuditEvidenceId],
                                                  CONVERT(char(10), a.[AcceptedInspectionDeadline], 23) AS [Command.AcceptedInspectionDeadline],
                                                  a.[ActorKind] AS [ActorKind], a.[ActorSubjectId] AS [SubjectId],
                                                  JSON_QUERY(N'[]') AS [Roles],
                                                  a.[OperationKey] AS [OperationKey], a.[Reason] AS [Reason]
                                           FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
                                       ) AS [body]
                                   ) AS material
                                   WHERE a.[CommandHash] = LOWER(CONVERT(char(64),
                                       HASHBYTES('SHA2_256', CONVERT(varchar(max), material.[body] COLLATE Latin1_General_100_BIN2_UTF8)), 2)))))
                    THROW 51604, 'Resolve the original pending allocation command before conversion.', 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases");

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

            migrationBuilder.AddColumn<Guid>(
                name: "WorkId",
                table: "GlassRepairEstimateSessions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OriginalReportMarkedAtUtc",
                table: "DocumentOccurrences",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OriginalReportReadState",
                table: "DocumentOccurrences",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UndoneAtUtc",
                table: "CaseWorks",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OriginalReportValues",
                columns: table => new
                {
                    OccurrenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FieldPath = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    Value = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Label = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    RecordedByKind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    RecordedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OriginalReportValues", x => new { x.OccurrenceId, x.FieldPath, x.Position });
                    table.CheckConstraint("CK_OriginalReportValues_Position", "[Position] >= 0");
                    table.CheckConstraint("CK_OriginalReportValues_RecordedByKind", "[RecordedByKind] IN (N'Staff', N'Automation')");
                    table.ForeignKey(
                        name: "FK_OriginalReportValues_DocumentOccurrences_OccurrenceId",
                        column: x => x.OccurrenceId,
                        principalTable: "DocumentOccurrences",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ThirdPartyInsurers",
                columns: table => new
                {
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    AuditReports = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ThirdPartyInsurers", x => x.Name);
                    table.CheckConstraint("CK_ThirdPartyInsurers_AuditReports", "[AuditReports] IN (N'allow', N'total_loss', N'never')");
                    table.CheckConstraint("CK_ThirdPartyInsurers_Version", "[Version] > 0");
                });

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
                    RequireImages = table.Column<bool>(type: "bit", nullable: false),
                    CreateAuditPrompt = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false, defaultValue: "never"),
                    StandaloneAuditPrompt = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false, defaultValue: "never")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowProfiles", x => x.Id);
                    table.CheckConstraint("CK_WorkflowProfiles_CreateAuditPrompt", "[CreateAuditPrompt] IN (N'never', N'always', N'on_total_loss')");
                    table.CheckConstraint("CK_WorkflowProfiles_Name", "[Name] <> ''");
                    table.CheckConstraint("CK_WorkflowProfiles_StandaloneAuditPrompt", "[StandaloneAuditPrompt] IN (N'never', N'always', N'on_total_loss')");
                    table.CheckConstraint("CK_WorkflowProfiles_Version", "[Version] > 0");
                });

            migrationBuilder.InsertData(
                table: "ThirdPartyInsurers",
                columns: new[] { "Name", "AuditReports", "Version" },
                values: new object[] { "Hastings", "never", 1 });

            migrationBuilder.InsertData(
                table: "WorkflowProfiles",
                columns: new[] { "Id", "CreateAuditPrompt", "Name", "RequireClaimNumber", "RequireClaimantName", "RequireImages", "RequireIncidentDate", "RequireInspectionAddress", "RequireVehicleMake", "RequireVehicleMileage", "RequireVehicleModel", "RequireVehicleRegistration", "StandaloneAuditPrompt", "Version" },
                values: new object[] { new Guid("3b8f0f52-6a0d-4c1e-9d57-2f4c6f1b7a10"), "never", "Default", true, true, true, true, true, true, true, true, true, "never", 1 });

            // Before selection, Glass's always started on the current work. There
            // was at most one further work and no Undo. The work a result was filed
            // on decides, since a session opened before Create audit could be filed
            // after it. With no result the launch time decides, and a retained source
            // specification corroborates it and can settle a tie. Discarded
            // specifications no longer exist.
            migrationBuilder.Sql(
                """
                UPDATE s
                SET [WorkId] = chosen.[Id]
                FROM [dbo].[GlassRepairEstimateSessions] AS s
                JOIN [dbo].[CaseWorks] AS p ON p.[CaseId] = s.[CaseId] AND p.[Kind] = N'primary'
                LEFT JOIN [dbo].[CaseWorks] AS a ON a.[CaseId] = s.[CaseId] AND a.[Kind] = N'audit'
                LEFT JOIN [dbo].[CaseRepairSpecifications] AS original
                    ON original.[Id] = TRY_CONVERT(uniqueidentifier, JSON_VALUE(s.[BuildJson], '$.sourceSpecificationId'))
                LEFT JOIN [dbo].[CaseRepairSpecifications] AS built
                    ON built.[Id] = TRY_CONVERT(uniqueidentifier, JSON_VALUE(s.[BuildJson], '$.builtSpecificationId'))
                LEFT JOIN [dbo].[CaseRepairSpecifications] AS landed
                    ON landed.[Id] = TRY_CONVERT(uniqueidentifier, JSON_VALUE(s.[ResultArtifactsJson], '$.importedEstimateId'))
                CROSS APPLY (VALUES (COALESCE(landed.[WorkId], built.[WorkId]))) AS filed([WorkId])
                CROSS APPLY (VALUES (CASE
                    WHEN filed.[WorkId] IS NOT NULL THEN filed.[WorkId]
                    WHEN a.[Id] IS NULL OR s.[CreatedAtUtc] < a.[CreatedAtUtc] THEN p.[Id]
                    WHEN s.[CreatedAtUtc] > a.[CreatedAtUtc] THEN a.[Id]
                    ELSE original.[WorkId]
                END)) AS chosen([Id])
                WHERE p.[CreatedAtUtc] <= s.[CreatedAtUtc]
                  AND chosen.[Id] IN (p.[Id], a.[Id])
                  AND (filed.[WorkId] IS NOT NULL OR original.[Id] IS NULL OR original.[WorkId] = chosen.[Id]);

                IF EXISTS (SELECT 1 FROM [dbo].[GlassRepairEstimateSessions] WHERE [WorkId] IS NULL)
                    THROW 51001, 'Cannot establish one work for every historical Glass session. Check launch times and specification ownership.', 1;
                """);

            migrationBuilder.AlterColumn<Guid>(
                name: "WorkId",
                table: "GlassRepairEstimateSessions",
                type: "uniqueidentifier",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            // Each Principal starts with its existing Review requirements. Advance
            // both versions, as a change on the Principal's contact does.
            migrationBuilder.Sql(
                """
                IF (SELECT COUNT(*) FROM [dbo].[Principals] WHERE [Code] IN (N'QDOS', N'PCH')) <> 2
                    THROW 51003, 'The QDOS and PCH Principals must both exist before assigning their prompts.', 1;

                INSERT INTO [dbo].[WorkflowProfiles]
                    ([Id], [Name], [Version], [CreateAuditPrompt], [StandaloneAuditPrompt], [RequireClaimantName], [RequireClaimNumber],
                     [RequireVehicleRegistration], [RequireVehicleMake], [RequireVehicleModel], [RequireVehicleMileage],
                     [RequireIncidentDate], [RequireInspectionAddress], [RequireImages])
                SELECT NEWID(), p.[Code], 1, CASE p.[Code] WHEN N'QDOS' THEN N'always' ELSE N'on_total_loss' END,
                    CASE p.[Code] WHEN N'PCH' THEN N'on_total_loss' ELSE N'never' END,
                    f.[RequireClaimantName], f.[RequireClaimNumber], f.[RequireVehicleRegistration],
                    f.[RequireVehicleMake], f.[RequireVehicleModel], f.[RequireVehicleMileage],
                    f.[RequireIncidentDate], f.[RequireInspectionAddress], f.[RequireImages]
                FROM [dbo].[Principals] AS p
                JOIN [dbo].[WorkflowProfiles] AS f ON f.[Id] = p.[WorkflowProfileId]
                WHERE p.[Code] IN (N'QDOS', N'PCH');

                UPDATE p
                SET [WorkflowProfileId] = f.[Id], [Version] = p.[Version] + 1
                FROM [dbo].[Principals] AS p
                JOIN [dbo].[WorkflowProfiles] AS f ON f.[Name] = p.[Code]
                WHERE p.[Code] IN (N'QDOS', N'PCH');

                UPDATE o
                SET [Version] = o.[Version] + 1
                FROM [dbo].[Organizations] AS o
                WHERE EXISTS (SELECT 1 FROM [dbo].[Principals] AS p
                    WHERE p.[OrganizationId] = o.[Id] AND p.[Code] IN (N'QDOS', N'PCH'));
                """);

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

            migrationBuilder.CreateIndex(
                name: "IX_Principals_WorkflowProfileId",
                table: "Principals",
                column: "WorkflowProfileId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_IntakeMailClassificationDecisions_CaseType",
                table: "IntakeMailClassificationDecisions",
                sql: "[CaseType] IS NULL OR [CaseType] IN (N'inspection', N'audit')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_IntakeAllocationAttempts_CaseType",
                table: "IntakeAllocationAttempts",
                sql: "[CaseType] IS NULL OR [CaseType] IN (N'inspection', N'audit')");

            migrationBuilder.CreateIndex(
                name: "IX_GlassRepairEstimateSessions_WorkId",
                table: "GlassRepairEstimateSessions",
                column: "WorkId");

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOccurrences_OriginalReportReadState",
                table: "DocumentOccurrences",
                column: "OriginalReportReadState",
                filter: "[SemanticRole] = N'AuditReport'")
                .Annotation("SqlServer:Include", new[] { "CaseId", "VersionId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_DocumentOccurrences_OriginalReportReadState",
                table: "DocumentOccurrences",
                sql: "[OriginalReportReadState] IS NULL OR [OriginalReportReadState] IN (N'Read', N'NotRecognised', N'AwaitingOcr', N'Unreadable')");

            migrationBuilder.CreateIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks",
                columns: new[] { "CaseId", "Kind" },
                unique: true,
                filter: "[UndoneAtUtc] IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CaseWorks_Undone",
                table: "CaseWorks",
                sql: "[UndoneAtUtc] IS NULL OR [Kind] = N'audit'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases",
                sql: "[AuditReference] IS NULL OR ([Type] = N'inspection' AND [AuditReference] = N'a.' + [Reference]) OR ([Type] = N'audit' AND LEFT([Reference], 2) = N'a.' AND LEN([Reference]) > 2 AND [AuditReference] = STUFF([Reference], 1, 2, N'ap.'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Cases_Type",
                table: "Cases",
                sql: "[Type] IN (N'inspection', N'audit', N'triage')");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowProfiles_Name",
                table: "WorkflowProfiles",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_GlassRepairEstimateSessions_CaseWorks_WorkId",
                table: "GlassRepairEstimateSessions",
                column: "WorkId",
                principalTable: "CaseWorks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Principals_WorkflowProfiles_WorkflowProfileId",
                table: "Principals",
                column: "WorkflowProfileId",
                principalTable: "WorkflowProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(
                """
                GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WorkflowProfiles] TO [pegasus_web_runtime_role];
                GRANT SELECT ON OBJECT::[dbo].[WorkflowProfiles] TO [pegasus_worker_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[WorkflowProfiles] TO [pegasus_worker_runtime_role];
                """);

            migrationBuilder.Sql(
                """
                GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[OriginalReportValues] TO [pegasus_web_runtime_role];
                GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[OriginalReportValues] TO [pegasus_worker_runtime_role];
                """);

            migrationBuilder.Sql(
                """
                GRANT SELECT, UPDATE ON OBJECT::[dbo].[ThirdPartyInsurers] TO [pegasus_web_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[ThirdPartyInsurers] TO [pegasus_web_runtime_role];
                GRANT SELECT ON OBJECT::[dbo].[ThirdPartyInsurers] TO [pegasus_worker_runtime_role];
                DENY DELETE ON OBJECT::[dbo].[ThirdPartyInsurers] TO [pegasus_worker_runtime_role];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException(
                "Converted Cases and intake decisions cannot be distinguished from other Inspections, a Case can retain successive Audits and each estimate has a work. This migration is forward only.");
    }
}
