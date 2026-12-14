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
            migrationBuilder.DropCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases");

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
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_IntakeMailClassificationDecisions_CaseType",
                table: "IntakeMailClassificationDecisions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_IntakeAllocationAttempts_CaseType",
                table: "IntakeAllocationAttempts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Cases_Type",
                table: "Cases");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Cases_AuditReference",
                table: "Cases",
                sql: "[AuditReference] IS NULL OR ([Type] IN (N'inspection', N'inspection_and_audit') AND [AuditReference] = N'a.' + [Reference]) OR ([Type] = N'audit' AND LEFT([Reference], 2) = N'a.' AND LEN([Reference]) > 2 AND [AuditReference] = STUFF([Reference], 1, 2, N'ap.'))");
        }
    }
}
