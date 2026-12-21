using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Intake.ThirdPartyReports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Intake;

public sealed class InstructionCaseFillTests
{
    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.Held)]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    public void ACaseWhoseReportIsNotSentIsFilled(CaseLifecycleState state)
    {
        Assert.True(InstructionCaseFill.MayFill(state, archived: false, hasReportSentEvidence: false));
        Assert.False(InstructionCaseFill.MayFill(state, archived: true, hasReportSentEvidence: false));
        Assert.False(InstructionCaseFill.MayFill(state, archived: false, hasReportSentEvidence: true));
    }

    [Fact]
    public void OnlyTheStatesAutomaticFilingReachesAreFilled()
    {
        foreach (var state in Enum.GetValues<CaseLifecycleState>())
        {
            Assert.Equal(
                CaseAssociationEligibility.IsFormalCaseEligible(state, hasReportSentEvidence: false),
                InstructionCaseFill.MayFill(state, archived: false, hasReportSentEvidence: false));
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void OnlyAnEmptyDetailFills(bool hasFact, bool hasConfirmed, bool fills) =>
        Assert.Equal(fills, InstructionCaseFill.Fills(hasFact, hasConfirmed));

    [Fact]
    public void OnlyADefinitiveInstructionWithItsDraftFills()
    {
        Assert.True(InstructionCaseFill.IsDefinitive(IntakeDecision.CaseCreated, DfdInstructionExtractionPolicy.Key, hasDraft: true));
        Assert.False(InstructionCaseFill.IsDefinitive(IntakeDecision.NeedsSorting, DfdInstructionExtractionPolicy.Key, hasDraft: true));
        Assert.False(InstructionCaseFill.IsDefinitive(IntakeDecision.CaseCreated, null, hasDraft: true));
        Assert.False(InstructionCaseFill.IsDefinitive(IntakeDecision.CaseCreated, DfdInstructionExtractionPolicy.Key, hasDraft: false));
    }

    [Theory]
    [InlineData(CaseDataFieldNames.InspectionDate)]
    [InlineData(CaseDataFieldNames.PrincipalCode)]
    [InlineData(CaseDataFieldNames.InspectionDeadline)]
    [InlineData(CaseDataFieldNames.VehicleMileage)]
    [InlineData(CaseDataFieldNames.VehicleMileageUnit)]
    public void TheDetailsCaseCreationOwnsAreNeverFilled(string fieldName) =>
        Assert.False(InstructionCaseFill.IsFilled(fieldName));

    [Theory]
    [InlineData(CaseDataFieldNames.ClaimSourceId, CaseDataFieldNames.ClaimSourceName)]
    [InlineData(CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataFieldNames.ClaimSourceName)]
    [InlineData(CaseDataFieldNames.RepairerAddress, CaseDataFieldNames.RepairerName)]
    [InlineData(CaseDataFieldNames.InspectionMode, CaseDataFieldNames.InspectionAddress)]
    [InlineData(CaseDataFieldNames.VehicleMileageUnit, CaseDataFieldNames.VehicleMileage)]
    [InlineData(CaseDataFieldNames.ClaimNumber, CaseDataFieldNames.ClaimNumber)]
    public void LinkedDetailsFillTogether(string fieldName, string group) =>
        Assert.Equal(group, InstructionCaseFill.GroupOf(fieldName));

    [Fact]
    public void TheHistoryLineNamesTheDetailsFilledInTheApprovedWording()
    {
        string[] filled = [CaseDataFieldNames.InspectionAddress, CaseDataFieldNames.ClaimNumber, CaseDataFieldNames.IncidentDate];

        Assert.Equal(
            "Details filled from the instruction: Claim reference, Incident date, Inspection address",
            InstructionCaseFill.History(filled));
    }

    [Fact]
    public void TheHistoryLineNamesAGroupOnceByItsCasePageName()
    {
        string[] filled =
        [
            CaseDataFieldNames.RepairerId, CaseDataFieldNames.RepairerName, CaseDataFieldNames.RepairerAddress,
            CaseDataFieldNames.ClaimSourceId, CaseDataFieldNames.ClaimSourceName,
            CaseDataFieldNames.InspectionMode, CaseDataFieldNames.InspectionAddress,
            CaseDataFieldNames.VehicleMileage, CaseDataFieldNames.VehicleMileageUnit
        ];

        Assert.Equal(
            "Details filled from the instruction: Inspection address, Mileage, Claim source, Repairer",
            InstructionCaseFill.History(filled));
    }

    [Fact]
    public void ASavePreparedBeforeTheFillKeepsTheInstructionsDetails()
    {
        var persisted = new CaseEditableData(
            ClaimNumber: "RJP/00000", AccidentCircumstances: "Example circumstances", ClaimantAddress: "1 Home Road",
            VatStatus: false, InspectionAddress: "1 Example Road, AB1 2CD", InspectionMode: CaseInspectionMode.PhysicalAddress,
            RepairerName: "Named Garage", RepairerAddress: "2 Garage Road");
        var filled = new HashSet<string>(StringComparer.Ordinal)
        {
            CaseDataFieldNames.ClaimNumber, CaseDataFieldNames.AccidentCircumstances, CaseDataFieldNames.ClaimantAddress,
            CaseDataFieldNames.VatStatus, CaseDataFieldNames.InspectionAddress, CaseDataFieldNames.InspectionMode,
            CaseDataFieldNames.RepairerName, CaseDataFieldNames.RepairerAddress
        };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), persisted, filled);

        Assert.Equal(persisted, kept);
    }

    [Fact]
    public void AValueStaffTypedOverAnInstructionFillIsTheirs()
    {
        var persisted = new CaseEditableData(ClaimNumber: "RJP/00000");
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.ClaimNumber };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(ClaimNumber: "TYPED/1"), persisted, filled);

        Assert.Equal("TYPED/1", kept.ClaimNumber);
    }

    private static readonly Guid FilledGarage = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid ChosenGarage = new("00000000-0000-0000-0000-0000000000b1");

    private static readonly CaseEditableData FilledRepairer = new(
        RepairerId: FilledGarage, RepairerVersion: 2, RepairerName: "Filled Garage", RepairerAddress: "1 Filled Road");

    private static readonly HashSet<string> RepairerFilled = new(StringComparer.Ordinal)
    {
        CaseDataFieldNames.RepairerId, CaseDataFieldNames.RepairerName, CaseDataFieldNames.RepairerAddress
    };

    [Fact]
    public void AGarageStaffChoseWithNoAddressDoesNotTakeTheFilledGaragesAddress()
    {
        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(RepairerId: ChosenGarage, RepairerVersion: 5, RepairerName: "Chosen Garage"),
            FilledRepairer,
            RepairerFilled);

        Assert.Equal(ChosenGarage, kept.RepairerId);
        Assert.Equal(5, kept.RepairerVersion);
        Assert.Equal("Chosen Garage", kept.RepairerName);
        Assert.Null(kept.RepairerAddress);
    }

    [Fact]
    public void AGarageNameStaffTypedDoesNotTakeTheFilledGaragesRecordOrAddress()
    {
        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(RepairerName: "Typed Garage"), FilledRepairer, RepairerFilled);

        Assert.Null(kept.RepairerId);
        Assert.Equal("Typed Garage", kept.RepairerName);
        Assert.Null(kept.RepairerAddress);
    }

    [Fact]
    public void AGarageAddressStaffTypedDoesNotBringBackTheFilledGaragesName()
    {
        var persisted = FilledRepairer with { RepairerAddress = null };
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.RepairerId, CaseDataFieldNames.RepairerName };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(RepairerAddress: "9 Typed Road"), persisted, filled);

        Assert.Null(kept.RepairerId);
        Assert.Null(kept.RepairerName);
        Assert.Equal("9 Typed Road", kept.RepairerAddress);
    }

    [Fact]
    public void ARepairerLeftAsThePageShowedItKeepsTheWholeFilledGarage()
    {
        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), FilledRepairer, RepairerFilled);

        Assert.Equal(FilledRepairer, kept);
    }

    [Fact]
    public void AModeStaffChoseDoesNotTakeTheFilledAddress()
    {
        var persisted = new CaseEditableData(InspectionAddress: "1 Example Road, AB1 2CD", InspectionMode: CaseInspectionMode.PhysicalAddress);
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.InspectionAddress, CaseDataFieldNames.InspectionMode };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(InspectionMode: CaseInspectionMode.ImageBasedAssessment), persisted, filled);

        Assert.Null(kept.InspectionAddress);
        Assert.Equal(CaseInspectionMode.ImageBasedAssessment, kept.InspectionMode);
    }

    [Fact]
    public void TheFilledAddressComesBackUnderTheModeItWasFilledWith()
    {
        var persisted = new CaseEditableData(InspectionAddress: "1 Example Road, AB1 2CD", InspectionMode: CaseInspectionMode.PhysicalAddress);
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.InspectionAddress, CaseDataFieldNames.InspectionMode };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(InspectionMode: CaseInspectionMode.PhysicalAddress), persisted, filled);

        Assert.Equal("1 Example Road, AB1 2CD", kept.InspectionAddress);
        Assert.Equal(CaseInspectionMode.PhysicalAddress, kept.InspectionMode);
    }

    [Fact]
    public void AGarageAddressStaffClearedComesBackOnlyIfAFillWroteIt()
    {
        // The page showed the address alone; a fill wrote the record and name.
        var persisted = FilledRepairer;
        var filled = new HashSet<string>(StringComparer.Ordinal)
        {
            CaseDataFieldNames.RepairerId, CaseDataFieldNames.RepairerVersion, CaseDataFieldNames.RepairerName
        };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), persisted, filled);

        Assert.Equal(FilledGarage, kept.RepairerId);
        Assert.Equal(2, kept.RepairerVersion);
        Assert.Equal("Filled Garage", kept.RepairerName);
        Assert.Null(kept.RepairerAddress);
    }

    [Fact]
    public void AnInspectionAddressStaffClearedComesBackOnlyIfAFillWroteIt()
    {
        // The page showed the address alone; a fill wrote the mode.
        var persisted = new CaseEditableData(InspectionAddress: "1 Example Road, AB1 2CD", InspectionMode: CaseInspectionMode.PhysicalAddress);
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.InspectionMode };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), persisted, filled);

        Assert.Null(kept.InspectionAddress);
        Assert.Equal(CaseInspectionMode.PhysicalAddress, kept.InspectionMode);
    }

    [Theory]
    [InlineData("ZZ99ZZZ", "AB12CDE", "DFD", "DFD", true)]
    [InlineData("AB12CDE", "AB12CDE", "DFD", "QDOS", true)]
    [InlineData("AB12CDE", null, "DFD", "DFD", false)]
    [InlineData(null, "AB12CDE", "DFD", "DFD", false)]
    [InlineData("AB12 CDE", "ab12cde", "DFD", "DFD", false)]
    [InlineData("AB12CDE", "AB12CDE", null, "DFD", false)]
    [InlineData("AB12CDE", "AB12CDE", " dfd ", "DFD", false)]
    public void AnInstructionForAnotherVehicleOrPrincipalIsForAnotherCase(
        string? instructionRegistration, string? caseRegistration, string? instructionPrincipal, string? casePrincipal, bool another) =>
        Assert.Equal(
            another,
            InstructionCaseFill.IsForAnotherCase(instructionRegistration, caseRegistration, instructionPrincipal, casePrincipal));

    [Theory]
    [InlineData("SMC", "Tarren Way South, Moreton, CH46 4TP")]
    [InlineData("Car2Go", "220 Price Street, Birkenhead, Merseyside, CH41 3PS")]
    [InlineData("smc ltd", "Tarren Way South, Moreton, CH46 4TP")]
    public void ADfdLocationNamingOneContactTakesItsAddress(string location, string address) =>
        Assert.Equal(address, DfdLocationContactAddress.Resolve(location, Contacts()));

    [Theory]
    [InlineData("Whippendell Road, Watford")]
    [InlineData("Twins")]
    [InlineData("No Address Garage")]
    [InlineData("")]
    public void ADfdLocationNamingNoSingleContactWithAnAddressKeepsItsText(string location) =>
        Assert.Null(DfdLocationContactAddress.Resolve(location, Contacts()));

    [Fact]
    public void TheContactAddressRuleIsDfdsAlone()
    {
        Assert.True(DfdLocationContactAddress.Applies(DfdInstructionExtractionPolicy.Key));
        Assert.False(DfdLocationContactAddress.Applies(QdosInstructionExtractionPolicy.Key));
        Assert.False(DfdLocationContactAddress.Applies(null));
    }

    [Fact]
    public async Task FilingALinkedDefinitiveInstructionFillsItsCase()
    {
        var fill = new FillSpy();
        var caseId = Guid.NewGuid();
        var receipt = LinkedReceipt(caseId) with
        {
            Decision = IntakeDecision.CaseCreated,
            ExtractionPolicyKey = DfdInstructionExtractionPolicy.Key,
            ExtractionPolicyVersion = DfdInstructionExtractionPolicy.Version,
            InstructionDraft = new("DFD", "A Example", "RJP/00000", "AB12CDE", null, null, null, null, null, "SMC")
        };

        await Filer(fill).ExecuteAsync(receipt);

        Assert.Equal((caseId, receipt.Id), Assert.Single(fill.Calls));
    }

    [Fact]
    public async Task FilingAnythingButADefinitiveInstructionFillsNothing()
    {
        var fill = new FillSpy();

        await Filer(fill).ExecuteAsync(LinkedReceipt(Guid.NewGuid()));

        Assert.Empty(fill.Calls);
    }

    private static PromoteAssociatedIntakeCaseEvidence Filer(FillSpy fill) =>
        new(null!, null!, null!, instructionFill: fill);

    private static IntakeReceipt LinkedReceipt(Guid caseId) =>
        VehicleCaptureFixture.Receipt() with { Assets = [], ManualAssociationVersion = 1, ManualLinkedCaseId = caseId };

    private static (string Name, string? Address)[] Contacts() =>
    [
        ("SMC", "Tarren Way South, Moreton, CH46 4TP"),
        ("Car 2 Go", "220 Price Street, Birkenhead, Merseyside, CH41 3PS"),
        ("Twins Bodyshop", "1 Example Road"),
        ("Twins", "2 Example Road"),
        ("TWINS LIMITED", "3 Example Road"),
        ("No Address Garage", null)
    ];

    private sealed class FillSpy : IFillCaseFromInstruction
    {
        public List<(Guid CaseId, Guid ReceiptId)> Calls { get; } = [];

        public Task FillAsync(Guid caseId, Guid receiptId, CancellationToken cancellationToken)
        {
            Calls.Add((caseId, receiptId));
            return Task.CompletedTask;
        }
    }
}
