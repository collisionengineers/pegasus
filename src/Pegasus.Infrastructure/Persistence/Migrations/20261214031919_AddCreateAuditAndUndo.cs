using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Non-additive. Bind historical estimates before enforcing the work key,
    /// assign the two initial prompts and retain previous Audits on Undo.
    /// Destructive route, forward only from the pre-SQL restore point.
    /// </summary>
    public partial class AddCreateAuditAndUndo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CaseWorks_CaseId_Kind",
                table: "CaseWorks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases");

            migrationBuilder.AddColumn<string>(
                name: "CreateAuditPrompt",
                table: "WorkflowProfiles",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "never");

            migrationBuilder.AddColumn<Guid>(
                name: "WorkId",
                table: "GlassRepairEstimateSessions",
                type: "uniqueidentifier",
                nullable: true);

            // Before selection, Glass's always started on the current work.
            // There was at most one further work and no Undo. A retained
            // source or result specification corroborates the launch and
            // can settle a tie. Discarded specifications no longer exist.
            migrationBuilder.Sql("""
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
                CROSS APPLY (VALUES (CASE
                    WHEN a.[Id] IS NULL OR s.[CreatedAtUtc] < a.[CreatedAtUtc] THEN p.[Id]
                    WHEN s.[CreatedAtUtc] > a.[CreatedAtUtc] THEN a.[Id]
                    ELSE COALESCE(original.[WorkId], built.[WorkId], landed.[WorkId])
                END)) AS chosen([Id])
                WHERE p.[CreatedAtUtc] <= s.[CreatedAtUtc]
                  AND chosen.[Id] IN (p.[Id], a.[Id])
                  AND (original.[Id] IS NULL OR original.[WorkId] = chosen.[Id])
                  AND (built.[Id] IS NULL OR built.[WorkId] = chosen.[Id])
                  AND (landed.[Id] IS NULL OR landed.[WorkId] = chosen.[Id]);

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

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UndoneAtUtc",
                table: "CaseWorks",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "WorkflowProfiles",
                keyColumn: "Id",
                keyValue: new Guid("3b8f0f52-6a0d-4c1e-9d57-2f4c6f1b7a10"),
                column: "CreateAuditPrompt",
                value: "never");

            // Each Principal starts with its existing Review requirements.
            // Never repurpose a profile somebody has already named. Advance
            // both versions, as a change on the Principal's contact does.
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [dbo].[WorkflowProfiles] WHERE [Name] IN (N'QDOS', N'PCH'))
                    THROW 51002, 'A workflow profile already uses the name QDOS or PCH.', 1;
                IF (SELECT COUNT(*) FROM [dbo].[Principals] WHERE [Code] IN (N'QDOS', N'PCH')) <> 2
                    THROW 51003, 'The QDOS and PCH Principals must both exist before assigning their prompts.', 1;

                INSERT INTO [dbo].[WorkflowProfiles]
                    ([Id], [Name], [Version], [CreateAuditPrompt], [RequireClaimantName], [RequireClaimNumber],
                     [RequireVehicleRegistration], [RequireVehicleMake], [RequireVehicleModel], [RequireVehicleMileage],
                     [RequireIncidentDate], [RequireInspectionAddress], [RequireImages])
                SELECT NEWID(), p.[Code], 1, CASE p.[Code] WHEN N'QDOS' THEN N'always' ELSE N'on_total_loss' END,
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

            migrationBuilder.AddCheckConstraint(
                name: "CK_WorkflowProfiles_CreateAuditPrompt",
                table: "WorkflowProfiles",
                sql: "[CreateAuditPrompt] IN (N'never', N'always', N'on_total_loss')");

            migrationBuilder.CreateIndex(
                name: "IX_GlassRepairEstimateSessions_WorkId",
                table: "GlassRepairEstimateSessions",
                column: "WorkId");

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
                sql: "[AuditReference] IS NULL OR ([Type] IN (N'inspection', N'inspection_and_audit') AND [AuditReference] = N'a.' + [Reference]) OR ([Type] = N'audit' AND LEFT([Reference], 2) = N'a.' AND LEN([Reference]) > 2 AND [AuditReference] = STUFF([Reference], 1, 2, N'ap.'))");

            migrationBuilder.AddForeignKey(
                name: "FK_GlassRepairEstimateSessions_CaseWorks_WorkId",
                table: "GlassRepairEstimateSessions",
                column: "WorkId",
                principalTable: "CaseWorks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException(
                "A Case can now retain successive Audits and each estimate has a work. This migration is forward only.");
    }
}
