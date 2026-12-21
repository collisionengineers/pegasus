using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Moves the claimant VAT decision to the Case field. Forward-only on the destructive route.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261215210000_UnifyClaimantVatRegistration")]
public partial class UnifyClaimantVatRegistration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Sql);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("The claimant VAT conversion is forward-only.");

    internal const string Sql = """
        IF EXISTS (
            SELECT 1 FROM [CaseDataFields]
            WHERE [FieldName] = N'vat_status'
              AND NOT ([ValueKind] = N'confirmed' AND DATALENGTH([Value]) = 0)
              AND NOT ([ValueKind] = N'fact' AND [Value] COLLATE Latin1_General_100_BIN2 = N'Address:'
                       AND DATALENGTH([Value]) = DATALENGTH(N'Address:'))
              AND LOWER(LTRIM(RTRIM([Value]))) NOT IN
                (N'true', N'false', N'yes', N'no', N'vat registered', N'is vat registered',
                 N'isn''t vat registered', N'not vat registered'))
            THROW 51000, 'Unrecognised claimant VAT value.', 1;

        IF EXISTS (
            SELECT 1 FROM [CaseAssessmentFields]
            WHERE [FieldPath] = N'settlement.claimant_vat_registered'
              AND LOWER(LTRIM(RTRIM([Value]))) NOT IN (N'true', N'false'))
            THROW 51000, 'Unrecognised claimant VAT decision.', 1;

        IF EXISTS (
            SELECT 1 FROM [CaseAssessmentFields] a
            JOIN [CaseDataFields] f ON f.[WorkId] = a.[WorkId]
                AND f.[FieldName] = N'vat_status' AND f.[ValueKind] = N'confirmed'
            WHERE a.[FieldPath] = N'settlement.claimant_vat_registered'
              AND CASE LOWER(LTRIM(RTRIM(f.[Value])))
                    WHEN N'true' THEN N'true' WHEN N'yes' THEN N'true'
                    WHEN N'vat registered' THEN N'true' WHEN N'is vat registered' THEN N'true'
                    WHEN N'false' THEN N'false' WHEN N'no' THEN N'false'
                    WHEN N'isn''t vat registered' THEN N'false' WHEN N'not vat registered' THEN N'false'
                    ELSE N'' END <> LOWER(LTRIM(RTRIM(a.[Value]))))
            THROW 51000, 'Conflicting claimant VAT decisions.', 1;

        DELETE FROM [CaseDataFields]
        WHERE [FieldName] = N'vat_status' AND [ValueKind] = N'fact'
          AND [Value] COLLATE Latin1_General_100_BIN2 = N'Address:'
          AND DATALENGTH([Value]) = DATALENGTH(N'Address:');

        UPDATE [CaseDataFields]
        SET [Value] = CASE LOWER(LTRIM(RTRIM([Value])))
            WHEN N'true' THEN N'true' WHEN N'yes' THEN N'true'
            WHEN N'vat registered' THEN N'true' WHEN N'is vat registered' THEN N'true'
            WHEN N'false' THEN N'false' WHEN N'no' THEN N'false'
            WHEN N'isn''t vat registered' THEN N'false' WHEN N'not vat registered' THEN N'false'
            ELSE [Value] END
        WHERE [FieldName] = N'vat_status' AND LTRIM(RTRIM([Value])) <> N'';

        INSERT INTO [CaseDataFields]
            ([WorkId], [FieldName], [ValueKind], [ValueType], [Value], [SourceKind],
             [SourceIdentity], [SourceLabel], [PolicyKey], [PolicyVersion], [ConfirmedByActor], [ConfirmedAtUtc])
        SELECT a.[WorkId], N'vat_status', N'confirmed', N'text', LOWER(LTRIM(RTRIM(a.[Value]))), N'staff_correction',
               a.[RecordedBy], N'staff case-data correction', N'case-data-edit', 1, a.[RecordedBy], a.[RecordedAtUtc]
        FROM [CaseAssessmentFields] a
        WHERE a.[FieldPath] = N'settlement.claimant_vat_registered'
          AND NOT EXISTS (SELECT 1 FROM [CaseDataFields] f WHERE f.[WorkId] = a.[WorkId]
                          AND f.[FieldName] = N'vat_status' AND f.[ValueKind] = N'confirmed');

        DELETE FROM [CaseAssessmentFields] WHERE [FieldPath] = N'settlement.claimant_vat_registered';
        """;
}
