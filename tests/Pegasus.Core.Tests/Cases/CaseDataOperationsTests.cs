using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseDataOperationsTests
{
    private static readonly CaseWorkflowConfiguration Configuration = new(
        "test-case-workflow",
        7);

    [Fact]
    public void AccidentCircumstancesKeepTheBlankLineAboveTheDamageArea()
    {
        // This is the one case text field that keeps its line
        // structure, because the case export writes the labelled damage-area block below
        // the prose verbatim. Every other text field still collapses.
        var normalized = CaseDataPolicy.Normalize(new(
            AccidentCircumstances: "The insured reversed into the claimant's vehicle.\n"
                + "\n"
                + "Damage Area: rear",
            ClaimantName: "Mrs   Caroline\nReynolds"));

        Assert.Equal(
            "The insured reversed into the claimant's vehicle.\n\nDamage Area: rear",
            normalized.AccidentCircumstances);
        Assert.Equal("Mrs Caroline Reynolds", normalized.ClaimantName);
    }

    [Fact]
    public void AccidentCircumstancesCollapseWhitespaceWithinAndBetweenLines()
    {
        var normalized = CaseDataPolicy.Normalize(new(
            AccidentCircumstances: "\n\n  Prose   with    gaps  \n\n\n\nDamage Area:   rear  \n\n"));

        Assert.Equal("Prose with gaps\n\nDamage Area: rear", normalized.AccidentCircumstances);
    }

    /// <summary>Nothing is stored for the day the Case was in fact received, so it keeps its time.</summary>
    [Fact]
    public void ADateStaffSetIsStoredAsTheStartOfThatLondonDayUnlessItIsTheDayReceived()
    {
        var received = new DateTimeOffset(2026, 6, 10, 14, 30, 0, TimeSpan.Zero);

        Assert.Null(CaseDataPolicy.CorrectedReceivedAt(new DateOnly(2026, 6, 10), received, received));
        Assert.Equal(
            new DateTimeOffset(2026, 6, 7, 23, 0, 0, TimeSpan.Zero),
            CaseDataPolicy.CorrectedReceivedAt(new DateOnly(2026, 6, 8), received, received));
        // A Case with no receipt was received the day it was created.
        Assert.Null(CaseDataPolicy.CorrectedReceivedAt(new DateOnly(2026, 6, 10), null, received));
    }

    [Fact]
    public void CompletenessPolicyDependsOnlyOnCompleteInstructionsAndImages()
    {
        var evaluation = CaseCompletenessPolicy.Evaluate(
            new(true, true),
            Configuration,
            CaseVehicleGate.Open);

        Assert.True(evaluation.SatisfiesPolicy);
        Assert.Equal("test-case-workflow", evaluation.PolicyKey);
        Assert.Equal(7, evaluation.PolicyVersion);
    }

    [Fact]
    public void NormalizeRequiresInspectionAddressAndModeTogether()
    {
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(InspectionAddress: "1 Test Street, London")));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(InspectionMode: CaseInspectionMode.PhysicalAddress)));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("Image Based Assessment", CaseInspectionMode.ImageBasedAssessment)]
    [InlineData(" image based assessment ", CaseInspectionMode.ImageBasedAssessment)]
    [InlineData("1 Test Street", CaseInspectionMode.PhysicalAddress)]
    public void InspectionModeIsInferredFromTheAddress(
        string? address,
        CaseInspectionMode? expected)
    {
        Assert.Equal(expected, CaseDataPolicy.InferInspectionMode(address));
    }

    [Fact]
    public void NormalizeStorageLocationUsesTheCaseTextPolicy()
    {
        var normalized = CaseDataPolicy.Normalize(new(
            StorageLocation: "  14 Storage   Lane\nLeeds  "));

        Assert.Equal("14 Storage Lane Leeds", normalized.StorageLocation);
    }

    [Fact]
    public void NormalizeVehicleYearUsesTheCaseTextPolicy()
    {
        var normalized = CaseDataPolicy.Normalize(new(VehicleYear: "  2016 "));

        Assert.Equal("2016", normalized.VehicleYear);
        Assert.Null(CaseDataPolicy.Normalize(new(VehicleYear: "   ")).VehicleYear);
        Assert.Throws<ArgumentOutOfRangeException>(() => CaseDataPolicy.Normalize(
            new(VehicleYear: new string('9', 11))));
    }

    [Fact]
    public void InspectionAddressChoicesHaveTheD33OrderAndAvailability()
    {
        var choices = InspectionAddressChoices.Resolve(new(
            "1 Claimant Road",
            RepairerAddress: null,
            "3 Storage Way",
            ["2 Previous Street", "1 Older Avenue"]));

        Assert.Equal(
            [
                InspectionAddressChoiceKind.ImageBasedAssessment,
                InspectionAddressChoiceKind.ClaimantAddress,
                InspectionAddressChoiceKind.RepairerLocation,
                InspectionAddressChoiceKind.StorageLocation,
                InspectionAddressChoiceKind.PreviousAddress,
                InspectionAddressChoiceKind.PreviousAddress,
                InspectionAddressChoiceKind.ManualEntry
            ],
            choices.Select(choice => choice.Kind));
        Assert.False(choices[2].IsAvailable);
        Assert.All(choices.Where((_, index) => index != 2), choice => Assert.True(choice.IsAvailable));
    }

    /// <summary>
    /// A Repairer address on the Case, such as the one the WhatsApp party
    /// fill copies from the contact, is offered as Repairer location, named
    /// by the repairer it came from.
    /// </summary>
    [Fact]
    public void ARepairerAddressIsOfferedAsRepairerLocationNamedByTheRepairer()
    {
        var choices = InspectionAddressChoices.Resolve(new(
            "1 Claimant Road",
            RepairerAddress: "12 Oak Lane, OL1 3QR",
            "3 Storage Way",
            [],
            RepairerName: "Oakwood Repairs"));

        var repairer = Assert.Single(choices, choice => choice.Kind == InspectionAddressChoiceKind.RepairerLocation);
        Assert.True(repairer.IsAvailable);
        Assert.Equal("12 Oak Lane, OL1 3QR", repairer.Address);
        Assert.Equal("Oakwood Repairs", repairer.SourceLabel);
    }

    /// <summary>
    /// The Principal's reviewed inspection locations are offered by their own
    /// names, in the order given, between Storage location and the previous
    /// addresses (operator, 16 October 2026).
    /// </summary>
    [Fact]
    public void ReviewedLocationsFollowStorageAndPrecedePreviousAddresses()
    {
        var choices = InspectionAddressChoices.Resolve(new(
            "1 Claimant Road",
            RepairerAddress: null,
            "3 Storage Way",
            ["2 Previous Street"],
            DirectoryLocations:
            [
                new(Guid.NewGuid(), "Alpha Body Centre", "1 Test Street, Testtown TE1 1ST"),
                new(Guid.NewGuid(), "Beta Yard", "2 Test Street, Testtown TE2 2ST")
            ]));

        Assert.Equal(
            [
                InspectionAddressChoiceKind.ImageBasedAssessment,
                InspectionAddressChoiceKind.ClaimantAddress,
                InspectionAddressChoiceKind.RepairerLocation,
                InspectionAddressChoiceKind.StorageLocation,
                InspectionAddressChoiceKind.DirectoryLocation,
                InspectionAddressChoiceKind.DirectoryLocation,
                InspectionAddressChoiceKind.PreviousAddress,
                InspectionAddressChoiceKind.ManualEntry
            ],
            choices.Select(choice => choice.Kind));
        var locations = choices.Where(choice => choice.Kind == InspectionAddressChoiceKind.DirectoryLocation).ToArray();
        Assert.Equal(["Alpha Body Centre", "Beta Yard"], locations.Select(choice => choice.SourceLabel));
        Assert.Equal(
            ["1 Test Street, Testtown TE1 1ST", "2 Test Street, Testtown TE2 2ST"],
            locations.Select(choice => choice.Address));
        Assert.All(locations, choice => Assert.True(choice.IsAvailable));
    }

    [Fact]
    public void MergedImageSourceLocationsFollowStorageNamedByContactAndRoleAndDifferingNoticeFollowsTheHeldAddress()
    {
        var choices = InspectionAddressChoices.Resolve(new(
            "1 Claimant Road",
            RepairerAddress: null,
            "3 Storage Way",
            ["2 Previous Street"],
            DirectoryLocations:
            [
                new(Guid.NewGuid(), "Alpha Body Centre", "1 Test Street, Testtown TE1 1ST")
            ],
            ImageSourceLocations:
            [
                new(Guid.NewGuid(), "Hallam Claims", ContactRole.ClaimSource, "10 Yard Lane, Sheffield S1 2AB"),
                new(Guid.NewGuid(), "Oakwood Repairs", ContactRole.Repairer, "12 Oak Lane, OL1 3QR")
            ]));

        Assert.Equal(
            [
                InspectionAddressChoiceKind.ImageBasedAssessment,
                InspectionAddressChoiceKind.ClaimantAddress,
                InspectionAddressChoiceKind.RepairerLocation,
                InspectionAddressChoiceKind.StorageLocation,
                InspectionAddressChoiceKind.ImageSourceLocation,
                InspectionAddressChoiceKind.ImageSourceLocation,
                InspectionAddressChoiceKind.DirectoryLocation,
                InspectionAddressChoiceKind.PreviousAddress,
                InspectionAddressChoiceKind.ManualEntry
            ],
            choices.Select(choice => choice.Kind));

        var sources = choices.Where(choice => choice.Kind == InspectionAddressChoiceKind.ImageSourceLocation).ToArray();
        Assert.Equal(["Hallam Claims", "Oakwood Repairs"], sources.Select(choice => choice.SourceLabel));
        Assert.Equal([ContactRole.ClaimSource, ContactRole.Repairer], sources.Select(choice => choice.SourceRole));
        Assert.Equal(["10 Yard Lane, Sheffield S1 2AB", "12 Oak Lane, OL1 3QR"], sources.Select(choice => choice.Address));

        // Different physical address shows both differing sources; matching either, blank or IBA shows none.
        var differing = InspectionAddressChoices.DifferingImageSourceLocations("1 Claimant Road", choices);
        Assert.Equal(2, differing.Count);
        Assert.Empty(InspectionAddressChoices.DifferingImageSourceLocations(" 10 yard lane, sheffield s1 2ab ", choices));
        Assert.Empty(InspectionAddressChoices.DifferingImageSourceLocations(null, choices));
        Assert.Empty(InspectionAddressChoices.DifferingImageSourceLocations(Ext18InspectionAddressPolicy.ImageBasedAssessment, choices));

        var withoutSources = InspectionAddressChoices.Resolve(new("1 Claimant Road", null, null, []));
        Assert.Empty(InspectionAddressChoices.DifferingImageSourceLocations("1 Claimant Road", withoutSources));
    }

    [Fact]
    public void NormalizeRequiresMileageAndUnitTogether()
    {
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(VehicleMileage: 72_850)));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(VehicleMileageUnit: "miles")));

        var normalized = CaseDataPolicy.Normalize(
            new(VehicleMileage: 72_850, VehicleMileageUnit: " miles "));
        var normalizedUppercase = CaseDataPolicy.Normalize(
            new(VehicleMileage: 72_850, VehicleMileageUnit: "MILES"));

        Assert.Equal(72_850, normalized.VehicleMileage);
        Assert.Equal("miles", normalized.VehicleMileageUnit);
        Assert.Equal("miles", normalizedUppercase.VehicleMileageUnit);
    }

    [Fact]
    public void NormalizeRequiresTheExactValueForImageBasedAssessmentMode()
    {
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(
                InspectionAddress: "1 Test Street, London",
                InspectionMode: CaseInspectionMode.ImageBasedAssessment)));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(
                InspectionAddress: "image based assessment",
                InspectionMode: CaseInspectionMode.ImageBasedAssessment)));

        var normalized = CaseDataPolicy.Normalize(
            new(
                InspectionAddress: "Image Based Assessment",
                InspectionMode: CaseInspectionMode.ImageBasedAssessment));
        Assert.Equal("Image Based Assessment", normalized.InspectionAddress);
        Assert.Equal(CaseInspectionMode.ImageBasedAssessment, normalized.InspectionMode);
    }

    [Fact]
    public void NormalizeRejectsTheImageBasedAssessmentValueAsAPhysicalAddress()
    {
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(
                InspectionAddress: "Image Based Assessment",
                InspectionMode: CaseInspectionMode.PhysicalAddress)));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(
                InspectionAddress: "IMAGE BASED ASSESSMENT",
                InspectionMode: CaseInspectionMode.PhysicalAddress)));

        var normalized = CaseDataPolicy.Normalize(
            new(
                InspectionAddress: "5 Repairer Way, Leeds",
                InspectionMode: CaseInspectionMode.PhysicalAddress));
        Assert.Equal("5 Repairer Way, Leeds", normalized.InspectionAddress);
        Assert.Equal(CaseInspectionMode.PhysicalAddress, normalized.InspectionMode);
    }

    [Fact]
    public void PhysicalTreatmentRefusesABlankAddressAndTheImageBasedLiteral()
    {
        // A physical vehicle location needs a real address, and the words
        // Image Based Assessment, in any letter case, are not one.
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.ResolveInspection(
            CaseReportAddressTreatment.PhysicalVehicleLocation,
            null));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.ResolveInspection(
            CaseReportAddressTreatment.PhysicalVehicleLocation,
            "   "));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.ResolveInspection(
            CaseReportAddressTreatment.PhysicalVehicleLocation,
            "Image Based Assessment"));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.ResolveInspection(
            CaseReportAddressTreatment.PhysicalVehicleLocation,
            "IMAGE BASED ASSESSMENT"));

        Assert.Equal(
            ("5 Repairer Way, Leeds", CaseInspectionMode.PhysicalAddress),
            CaseDataPolicy.ResolveInspection(
                CaseReportAddressTreatment.PhysicalVehicleLocation,
                " 5 Repairer Way, Leeds "));
    }

    [Fact]
    public void UndeterminedTreatmentSavesNeitherAddressNorMode()
    {
        Assert.Equal(
            (null, (CaseInspectionMode?)null),
            CaseDataPolicy.ResolveInspection(CaseReportAddressTreatment.Undetermined, null));
        Assert.Equal(
            (null, (CaseInspectionMode?)null),
            CaseDataPolicy.ResolveInspection(CaseReportAddressTreatment.Undetermined, "  "));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.ResolveInspection(
            CaseReportAddressTreatment.Undetermined,
            "5 Repairer Way, Leeds"));
    }

    [Fact]
    public void ImageBasedTreatmentAlwaysStoresTheAcceptedInstructionValue()
    {
        Assert.Equal(
            ("Image Based Assessment", CaseInspectionMode.ImageBasedAssessment),
            CaseDataPolicy.ResolveInspection(CaseReportAddressTreatment.ImageBasedAssessment, null));
        Assert.Equal(
            ("Image Based Assessment", CaseInspectionMode.ImageBasedAssessment),
            CaseDataPolicy.ResolveInspection(
                CaseReportAddressTreatment.ImageBasedAssessment,
                " Image Based Assessment "));
        // Typed in another letter case the words are stored as the exact value.
        Assert.Equal(
            ("Image Based Assessment", CaseInspectionMode.ImageBasedAssessment),
            CaseDataPolicy.ResolveInspection(
                CaseReportAddressTreatment.ImageBasedAssessment,
                "image based assessment"));
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.ResolveInspection(
            CaseReportAddressTreatment.ImageBasedAssessment,
            "5 Repairer Way, Leeds"));
    }

    [Fact]
    public void ZeroOdometerIsAPresentValueNotAnAbsentOne()
    {
        var normalized = CaseDataPolicy.Normalize(
            new(VehicleMileage: 0, VehicleMileageUnit: "miles"));

        Assert.Equal(0, normalized.VehicleMileage);
        Assert.Equal("miles", normalized.VehicleMileageUnit);
        Assert.Throws<InvalidOperationException>(() => CaseDataPolicy.Normalize(
            new(VehicleMileage: 0)));
    }

    [Fact]
    public void TheOdometerDisplayUnitMustBeOneOfTheTwoUnitsTheRecordConvertsBetween()
    {
        Assert.Equal(
            "kilometres",
            CaseDataPolicy.Normalize(new(VehicleMileageDisplayUnit: " KM ")).VehicleMileageDisplayUnit);
        Assert.Throws<ArgumentException>(() => CaseDataPolicy.Normalize(
            new(VehicleMileageDisplayUnit: "furlongs")));
    }

    [Fact]
    public void TheReceivedDateIsTheOriginReceiptsLondonDayOrTheCasesCreation()
    {
        var created = new DateTimeOffset(2026, 7, 3, 9, 0, 0, TimeSpan.Zero);
        // 23:30 UTC on 1 July is 00:30 on 2 July in London (BST).
        Assert.Equal(new DateOnly(2026, 7, 2), CaseDataPolicy.ReceivedDate(new DateTimeOffset(2026, 7, 1, 23, 30, 0, TimeSpan.Zero), created));
        // A manual Case has no receipt: it was received when staff created it.
        Assert.Equal(new DateOnly(2026, 7, 3), CaseDataPolicy.ReceivedDate(null, created));
    }

    /// <summary>Issue 3057: the Created date is the day the Case arrived, whatever Instruction date staff set since.</summary>
    [Fact]
    public void TheCreatedDateStaysWhenStaffSetAnotherInstructionDate()
    {
        var created = new DateTimeOffset(2026, 7, 3, 9, 0, 0, TimeSpan.Zero);
        // 23:30 UTC on 1 July is 00:30 on 2 July in London (BST).
        var arrived = new DateTimeOffset(2026, 7, 1, 23, 30, 0, TimeSpan.Zero);
        Assert.Equal(new DateOnly(2026, 7, 2), CaseDataPolicy.CreatedDate(arrived, created));
        Assert.Equal(new DateOnly(2026, 7, 3), CaseDataPolicy.CreatedDate(null, created));

        var item = new CaseSearchItem(
            Guid.NewGuid(), "QDOS26001", null, CaseType.Inspection, "QDOS",
            CaseLifecycleState.NotReady, null, null, null, null,
            arrived, "Email", created);
        Assert.Equal(new DateOnly(2026, 7, 2), item.CreatedDate);

        var changed = item with
        {
            ReceivedAtUtc = CaseDataPolicy.CorrectedReceivedAt(new DateOnly(2026, 6, 20), arrived, created)!.Value,
            ReceivedBeforeChangeAtUtc = arrived
        };
        Assert.Equal(new DateOnly(2026, 6, 20), LondonCalendar.DateAt(changed.ReceivedAtUtc));
        Assert.Equal(new DateOnly(2026, 7, 2), changed.CreatedDate);
    }

    [Fact]
    public void AnInstructionsOwnInspectionDateDoesNotStandOnANewCase()
    {
        var date = new DateOnly(2026, 8, 20);

        // The instruction's date, printed as the letter writes it, and still
        // the instruction's after Create case posts it back unchanged.
        Assert.Null(CaseDataPolicy.InspectionDateTypedByAPerson(date,
        [
            new("20/08/2026", IntakeEvidenceSource.DocumentContent, "Completed inspection date"),
            new("2026-08-20", IntakeEvidenceSource.StaffCorrection, "keyed by staff")
        ]));
        Assert.Null(CaseDataPolicy.InspectionDateTypedByAPerson(date,
            [new("2026-08-20", IntakeEvidenceSource.SystemDefault, "Receipt date")]));
        Assert.Null(CaseDataPolicy.InspectionDateTypedByAPerson(date,
            [new("2026-08-20", IntakeEvidenceSource.PrincipalDeclaration, "Principal API")]));
        Assert.Null(CaseDataPolicy.InspectionDateTypedByAPerson(date, []));
        Assert.Null(CaseDataPolicy.InspectionDateTypedByAPerson(null, []));
    }

    [Theory]
    [InlineData(CaseType.Inspection, true)]
    [InlineData(CaseType.InspectionAndAudit, true)]
    [InlineData(CaseType.Audit, false)]
    public void OnlyAStandaloneAuditDoesNotTakeTheReceivedDate(CaseType caseType, bool takes) =>
        Assert.Equal(takes, CaseDataPolicy.TakesReceivedInspectionDate(caseType));

    [Theory]
    [InlineData(IntakeEvidenceSource.SystemDefault, true)]
    [InlineData(IntakeEvidenceSource.DocumentContent, false)]
    [InlineData(IntakeEvidenceSource.StaffCorrection, false)]
    public void ADateOnlyExtractionStoodInIsADefault(IntakeEvidenceSource source, bool defaulted)
    {
        var date = new DateOnly(2031, 5, 6);

        Assert.Equal(defaulted, CaseDataPolicy.IsDefaultedInspectionDate(date, [new("2031-05-06", source, "label")]));
    }

    /// <summary>A report's date replaced the one the page showed: posting that one back is not staff's answer.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void ASaveBehindAReplacedInspectionDateKeepsTheFill(int postedDay) =>
        Assert.Equal(
            new DateOnly(2026, 3, 9),
            CaseWorkspacePolicy.KeepFilledInspectionDate(
                Guid.NewGuid(), 1, 2,
                new DateOnly(2026, 3, postedDay), new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 1)));

    [Fact]
    public void ADifferentDateTypedOverAnUnseenFillIsRefused() =>
        Assert.Throws<CaseVersionConflictException>(() => CaseWorkspacePolicy.KeepFilledInspectionDate(
            Guid.NewGuid(), 1, 2,
            new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 1)));

    [Fact]
    public void ADifferentInspectionDateAPersonTypedStands()
    {
        var typed = new DateOnly(2026, 8, 21);

        Assert.Equal(typed, CaseDataPolicy.InspectionDateTypedByAPerson(typed,
        [
            new("2026-08-20", IntakeEvidenceSource.DocumentContent, "Completed inspection date"),
            new("2026-08-21", IntakeEvidenceSource.StaffCorrection, "keyed by staff")
        ]));
    }

    [Fact]
    public void TheCaseRecordCollapsesANameAndCanonicalizesARegistration()
    {
        var normalized = CaseDataPolicy.Normalize(new(
            ClaimantName: "  Jane   Example ",
            VehicleRegistration: " ab 12 cde "));

        Assert.Equal("Jane Example", normalized.ClaimantName);
        Assert.Equal("AB12CDE", normalized.VehicleRegistration);
    }
}
