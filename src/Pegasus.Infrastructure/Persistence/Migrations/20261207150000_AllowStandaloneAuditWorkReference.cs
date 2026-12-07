using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Widens <c>CK_Cases_AuditReference</c> on <c>Cases</c> so a standalone Audit
/// Case (<c>Type = N'audit'</c>, <c>Reference</c> starting with <c>a.</c>) may
/// carry its second Audit's reference <c>ap.{base}</c>
/// (<c>STUFF([Reference], 1, 2, N'ap.')</c>, max 41 of 43 characters).
/// Inspection + Audit keeps <c>a. + [Reference]</c>. Future suffix rewrites
/// (as in <c>CaseReferenceSuffix</c>) preserve the <c>ap.</c> child when
/// <c>Reference</c> and <c>AuditReference</c> are updated in one statement.
///
/// Non-additive (<c>DropCheckConstraint</c> + <c>AddCheckConstraint</c>); no
/// existing row is rewritten. Contained destructive route with a pre-SQL
/// restore point; forward-only once any standalone Audit row carries a
/// non-null <c>AuditReference</c>.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207150000_AllowStandaloneAuditWorkReference")]
public partial class AllowStandaloneAuditWorkReference : Migration
{
    private const string PreviousConstraintSql =
        "[AuditReference] IS NULL OR ([Type] = N'inspection_and_audit' AND [AuditReference] = N'a.' + [Reference])";

    private const string UpdatedConstraintSql =
        "[AuditReference] IS NULL OR ([Type] = N'inspection_and_audit' AND [AuditReference] = N'a.' + [Reference]) OR ([Type] = N'audit' AND LEFT([Reference], 2) = N'a.' AND LEN([Reference]) > 2 AND [AuditReference] = STUFF([Reference], 1, 2, N'ap.'))";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Cases_AuditReference",
            table: "Cases");
        migrationBuilder.AddCheckConstraint(
            name: "CK_Cases_AuditReference",
            table: "Cases",
            sql: UpdatedConstraintSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Cases_AuditReference",
            table: "Cases");
        migrationBuilder.AddCheckConstraint(
            name: "CK_Cases_AuditReference",
            table: "Cases",
            sql: PreviousConstraintSql);
    }
}
