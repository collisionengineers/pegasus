using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Persistence.Migrations;
using Harness = Pegasus.IntegrationTests.CaseDataCompletenessPersistenceTests.CaseDataHarness;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class ClaimantVatMigrationTests
{
    private const string LegacyPath = "settlement.claimant_vat_registered";

    [Fact]
    public async Task AssessmentDecisionMovesWithItsProvenanceAndTheConversionIsIdempotent()
    {
        await using var harness = await Harness.CreateAsync();
        await using var db = await harness.Factory.CreateDbContextAsync();
        await db.CaseDataFields.Where(row => row.WorkId == harness.CaseId && row.FieldName == CaseDataFieldNames.VatStatus)
            .ExecuteDeleteAsync();
        var at = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        db.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
        {
            WorkId = harness.CaseId, FieldPath = LegacyPath, Value = "false",
            RecordedByKind = "Staff", RecordedBy = "vat-staff", RecordedAtUtc = at
        });
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlRawAsync(UnifyClaimantVatRegistration.Sql);
        await db.Database.ExecuteSqlRawAsync(UnifyClaimantVatRegistration.Sql);

        var field = await db.CaseDataFields.AsNoTracking().SingleAsync(row =>
            row.WorkId == harness.CaseId && row.FieldName == CaseDataFieldNames.VatStatus);
        Assert.Equal("false", field.Value);
        Assert.Equal("confirmed", field.ValueKind);
        Assert.Equal("vat-staff", field.ConfirmedByActor);
        Assert.Equal(at, field.ConfirmedAtUtc);
        Assert.False(await db.CaseAssessmentFields.AsNoTracking().AnyAsync(row =>
            row.WorkId == harness.CaseId && row.FieldPath == LegacyPath));
    }

    [Fact]
    public async Task ConfirmedClearStillHidesTheNormalisedInstructionFact()
    {
        await using var harness = await Harness.CreateAsync();
        await using var db = await harness.Factory.CreateDbContextAsync();
        await db.CaseDataFields.Where(row => row.WorkId == harness.CaseId && row.FieldName == CaseDataFieldNames.VatStatus)
            .ExecuteDeleteAsync();
        db.CaseDataFields.AddRange(
            new CaseDataFieldEntity
            {
                WorkId = harness.CaseId, FieldName = CaseDataFieldNames.VatStatus, ValueKind = "fact",
                ValueType = "text", Value = "VAT Registered", SourceKind = "intake_evidence", SourceIdentity = "receipt",
                SourceLabel = "instruction", PolicyKey = "instruction", PolicyVersion = 1
            },
            new CaseDataFieldEntity
            {
                WorkId = harness.CaseId, FieldName = CaseDataFieldNames.VatStatus, ValueKind = "confirmed",
                ValueType = "text", Value = "", SourceKind = "staff_correction", SourceIdentity = "vat-staff",
                SourceLabel = "staff case-data correction", PolicyKey = "case-data-edit", PolicyVersion = 1,
                ConfirmedByActor = "vat-staff", ConfirmedAtUtc = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)
            });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync(UnifyClaimantVatRegistration.Sql);
        var fields = await db.CaseDataFields.AsNoTracking().Where(row => row.WorkId == harness.CaseId
            && row.FieldName == CaseDataFieldNames.VatStatus).ToListAsync();
        Assert.Equal("true", Assert.Single(fields, row => row.ValueKind == "fact").Value);
        Assert.Equal("", Assert.Single(fields, row => row.ValueKind == "confirmed").Value);
        Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VatStatus));
    }

    [Fact]
    public async Task AddressLabelFactIsDeletedAndOtherConfirmedAddressIsRefused()
    {
        await using var harness = await Harness.CreateAsync();
        await using var db = await harness.Factory.CreateDbContextAsync();
        await db.CaseDataFields.Where(row => row.WorkId == harness.CaseId && row.FieldName == CaseDataFieldNames.VatStatus)
            .ExecuteDeleteAsync();
        db.CaseDataFields.Add(new CaseDataFieldEntity
        {
            WorkId = harness.CaseId, FieldName = CaseDataFieldNames.VatStatus, ValueKind = "fact",
            ValueType = "text", Value = "Address:", SourceKind = "intake_evidence", SourceIdentity = "receipt",
            SourceLabel = "PCH instruction", PolicyKey = "pch_instruction", PolicyVersion = 2
        });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync(UnifyClaimantVatRegistration.Sql);
        Assert.False(await db.CaseDataFields.AsNoTracking().AnyAsync(row => row.WorkId == harness.CaseId
            && row.FieldName == CaseDataFieldNames.VatStatus));
    }

    [Theory]
    [InlineData("fact", "")]
    [InlineData("suggestion", "")]
    [InlineData("confirmed", " ")]
    [InlineData("fact", "address:")]
    [InlineData("fact", " Address:")]
    [InlineData("fact", "Address: ")]
    public async Task UnexpectedBlanksAndAddressVariantsRefuseBeforeChangingKnownValues(string kind, string value)
    {
        await using var harness = await Harness.CreateAsync();
        await using var db = await harness.Factory.CreateDbContextAsync();
        await db.CaseDataFields.Where(row => row.WorkId == harness.CaseId && row.FieldName == CaseDataFieldNames.VatStatus)
            .ExecuteDeleteAsync();
        var recordedAt = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        CaseDataFieldEntity Row(string rowKind, string rowValue) => new()
        {
            WorkId = harness.CaseId, FieldName = CaseDataFieldNames.VatStatus, ValueKind = rowKind,
            ValueType = "text", Value = rowValue, SourceKind = "staff_correction", SourceIdentity = "staff",
            SourceLabel = "staff case-data correction", PolicyKey = "case-data-edit", PolicyVersion = 1,
            ConfirmedByActor = rowKind == "confirmed" ? "staff" : null,
            ConfirmedAtUtc = rowKind == "confirmed" ? recordedAt : null
        };
        var validKind = kind == "fact" ? "confirmed" : "fact";
        db.CaseDataFields.AddRange(Row(kind, value), Row(validKind, "VAT registered"));
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(UnifyClaimantVatRegistration.Sql));
        var rows = await db.CaseDataFields.AsNoTracking().Where(row => row.WorkId == harness.CaseId
            && row.FieldName == CaseDataFieldNames.VatStatus).ToListAsync();
        Assert.Equal(value, Assert.Single(rows, row => row.ValueKind == kind).Value);
        Assert.Equal("VAT registered", Assert.Single(rows, row => row.ValueKind == validKind).Value);
    }

    [Theory]
    [InlineData("unknown", false)]
    [InlineData("Address:", false)]
    [InlineData("", true)]
    public async Task UnknownValuesAndConflictingClearsRefuseWithoutRewriting(string fieldValue, bool assessment)
    {
        await using var harness = await Harness.CreateAsync();
        await using var db = await harness.Factory.CreateDbContextAsync();
        await db.CaseDataFields.Where(row => row.WorkId == harness.CaseId && row.FieldName == CaseDataFieldNames.VatStatus)
            .ExecuteDeleteAsync();
        db.CaseDataFields.Add(new CaseDataFieldEntity
        {
            WorkId = harness.CaseId, FieldName = CaseDataFieldNames.VatStatus,
            ValueKind = "confirmed", ValueType = "text", Value = fieldValue,
            SourceKind = "staff_correction", SourceIdentity = "vat-staff", SourceLabel = "staff case-data correction",
            PolicyKey = "case-data-edit", PolicyVersion = 1, ConfirmedByActor = "vat-staff",
            ConfirmedAtUtc = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)
        });
        if (assessment)
        {
            db.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
            {
                WorkId = harness.CaseId, FieldPath = LegacyPath, Value = "false", RecordedByKind = "Staff",
                RecordedBy = "vat-staff", RecordedAtUtc = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)
            });
        }
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(UnifyClaimantVatRegistration.Sql));
        Assert.Equal(fieldValue, await db.CaseDataFields.AsNoTracking().Where(row => row.WorkId == harness.CaseId
            && row.FieldName == CaseDataFieldNames.VatStatus).Select(row => row.Value).SingleAsync());
        Assert.Equal(assessment, await db.CaseAssessmentFields.AsNoTracking().AnyAsync(row =>
            row.WorkId == harness.CaseId && row.FieldPath == LegacyPath));
    }
}
