using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A new Case starts with its Principal's default fee as its agreed fee
/// (operator, 5 October 2026), so the fee note is not a report blocker. The
/// value is the Principal's, tagged as such, until staff change it. It also
/// starts with a Good pre-incident condition under the default's recorder,
/// so the condition is not a report blocker either. A Physical address
/// Principal's Case starts with Desktop Assessment off (operator, 4 December
/// 2026).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalDefaultFeeCreationTests
{
    /// <summary>
    /// The seeded Principals whose default fee is not the standard one: each
    /// follows the agreed fee its own fee notes show, before VAT.
    /// </summary>
    private static readonly (decimal Fee, string[] Codes)[] FeesApartFromTheStandard =
    [
        (180.00m, ["ABRAHAMS", "AMS", "AVI", "BC", "BLACK", "DFD", "KBS", "MP", "OAK", "PW", "QCL", "QDOS", "RJS", "SWAN", "TEN", "WLS", "YML"]),
        (100.00m, ["ALS", "AX"]),
        (80.00m, ["CW"]),
        (125.00m, ["ROZZII"]),
        (200.00m, ["NORTHONE", "TA"])
    ];

    [Fact]
    public async Task EverySeededPrincipalStartsAtItsOwnDefaultFee()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();

        var fees = await context.Principals.AsNoTracking().ToDictionaryAsync(item => item.Code, item => item.DefaultFee);

        Assert.Equal(150.00m, PrincipalDefaultFeePolicy.Standard);
        Assert.NotEmpty(fees);
        var apart = FeesApartFromTheStandard
            .SelectMany(group => group.Codes.Select(code => (code, group.Fee)))
            .ToDictionary(pair => pair.code, pair => pair.Fee);
        Assert.All(apart.Keys, code => Assert.True(fees.ContainsKey(code), code));
        foreach (var (code, fee) in fees)
        {
            Assert.Equal(apart.GetValueOrDefault(code, PrincipalDefaultFeePolicy.Standard), fee);
        }
    }

    [Fact]
    public async Task AnAcceptedCaseStartsWithItsPrincipalsDefaultFee()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, QdosPrincipal.Code);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        await SetQdosFeeAsync(factory.Services, 212.50m);

        await using var scope = factory.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>().ExecuteAsync(
            new(
                receipt.Id,
                0,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                $"case-accept:{Guid.NewGuid():N}",
                CaseType.Inspection,
                QdosPrincipal.Code,
                new(true, true)),
            CancellationToken.None);

        await AssertPrincipalFeeAsync(factory.Services, outcome.Identity.CaseId, "212.50");
    }

    [Theory]
    [InlineData("MP", MpInstructionExtractionPolicy.Key, "04/12/2026", false, "2026-12-04")]
    [InlineData("MP", MpInstructionExtractionPolicy.Key, null, false, null)]
    [InlineData("MP", MpInstructionExtractionPolicy.Key, "", false, null)]
    [InlineData("MP", MpInstructionExtractionPolicy.Key, "04/12/2026", true, null)]
    [InlineData("MP", MpInstructionExtractionPolicy.Key, "not a date", false, null)]
    [InlineData("AX", AxInstructionExtractionPolicy.Key, "05/01/2027", false, "2027-01-05")]
    [InlineData("AX", AxInstructionExtractionPolicy.Key, null, false, null)]
    [InlineData("AX", AxInstructionExtractionPolicy.Key, "05/01/2027", true, null)]
    [InlineData("AX", MpInstructionExtractionPolicy.Key, "05/01/2027", false, null)]
    public async Task AcceptanceFillsOnlyAnUnambiguousReviewedReportDate(
        string principalCode, string policyKey, string? reviewed, bool conflict, string? expected)
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Inspection, principalCode);
        var fields = receipt.Fields.ToList();
        if (reviewed is not null)
        {
            fields.Add(new("Report date", reviewed,
                [new("03/12/2026", IntakeEvidenceSource.DocumentContent, "instruction")], false, conflict));
        }
        await using var scope = factory.Services.CreateAsyncScope();
        await using (var setup = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var fieldsJson = EfIntakeReceiptStore.SerializeFields(fields);
            await setup.IntakeReceipts.Where(item => item.Id == receipt.Id).ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.FieldsJson, fieldsJson)
                .SetProperty(item => item.ExtractionPolicyKey, policyKey));
        }
        var outcome = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>().ExecuteAsync(
            new(receipt.Id, 0, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                $"case-accept:{Guid.NewGuid():N}", CaseType.Inspection, principalCode, new(true, true)), CancellationToken.None);
        await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var field = await context.CaseAssessmentFields.AsNoTracking().SingleOrDefaultAsync(item =>
            item.WorkId == outcome.Identity.CaseId && item.FieldPath == AssessmentVocabulary.ReportDate);
        Assert.Equal(expected, field?.Value);
        if (field is not null)
        {
            Assert.Equal(nameof(ActorKind.Automation), field.RecordedByKind);
            Assert.Equal(InstructionReportDate.RecorderId, field.RecordedBy);
        }
    }

    [Fact]
    public async Task AManualCaseStartsWithItsPrincipalsDefaultFee()
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        await SetQdosFeeAsync(factory.Services, 99.99m);

        await using var scope = factory.Services.CreateAsyncScope();
        var identity = await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                $"manual-create:{Guid.NewGuid():N}",
                QdosPrincipal.Code,
                CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "C-1", VehicleRegistration: "AB12CDE")),
            CancellationToken.None);

        await AssertPrincipalFeeAsync(factory.Services, identity.CaseId, "99.99");
    }

    [Theory]
    [InlineData(PrincipalInspectionModePolicy.PhysicalAddressCode, "false")]
    [InlineData(PrincipalInspectionModePolicy.ImageBasedAssessmentCode, null)]
    public async Task ANewCaseRecordsDesktopAssessmentOffOnlyForAPhysicalAddressPrincipal(
        string inspectionMode, string? expected)
    {
        using var factory = new IntakeWebApplicationFactory(initializeDevelopmentOffline: false);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        await using (var setup = factory.Services.CreateAsyncScope())
        await using (var context = await setup.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            await context.Principals
                .Where(item => item.Code == QdosPrincipal.Code)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.InspectionMode, inspectionMode));
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var identity = await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                $"manual-create:{Guid.NewGuid():N}",
                QdosPrincipal.Code,
                CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "C-1", VehicleRegistration: "AB12CDE")),
            CancellationToken.None);

        await using var read = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var desktop = await read.CaseAssessmentFields.AsNoTracking().SingleOrDefaultAsync(item =>
            item.WorkId == identity.CaseId && item.FieldPath == AssessmentVocabulary.ReportIncludeDesktopAssessment);
        Assert.Equal(expected, desktop?.Value);
        if (desktop is not null)
        {
            Assert.Equal(nameof(ActorKind.Automation), desktop.RecordedByKind);
            Assert.Equal(CaseReportContentSwitches.DesktopAssessmentDefaultRecorderId, desktop.RecordedBy);
        }
    }

    private static async Task SetQdosFeeAsync(IServiceProvider services, decimal fee)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        await context.Principals
            .Where(item => item.Code == QdosPrincipal.Code)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.DefaultFee, fee));
    }

    private static async Task AssertPrincipalFeeAsync(IServiceProvider services, Guid caseId, string expected)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var fee = await context.CaseAssessmentFields.AsNoTracking().SingleAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.AgreedFee);
        Assert.Equal(expected, fee.Value);
        Assert.Equal(nameof(ActorKind.Automation), fee.RecordedByKind);
        Assert.Equal(PrincipalDefaultFeePolicy.RecorderId, fee.RecordedBy);

        var condition = await context.CaseAssessmentFields.AsNoTracking().SingleAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.VehicleCondition);
        Assert.Equal(VehicleConditionDefault.Code, condition.Value);
        Assert.Equal(nameof(ActorKind.Automation), condition.RecordedByKind);
        Assert.Equal(VehicleConditionDefault.RecorderId, condition.RecordedBy);
    }
}
