using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseReadinessTests
{
    private static readonly Guid ProfileId = Guid.Parse("7d1a3c52-0b6e-4a0f-8f0e-5d2b9c4e6a71");

    private static readonly WorkflowProfileRequirements NothingRequired = new()
    {
        ClaimantName = false,
        ClaimNumber = false,
        VehicleRegistration = false,
        VehicleMake = false,
        VehicleModel = false,
        VehicleMileage = false,
        IncidentDate = false,
        InspectionAddress = false,
        Images = false
    };

    private static readonly CaseReadinessItemKey[] Switched =
    [
        CaseReadinessItemKey.ClaimantName,
        CaseReadinessItemKey.ClaimNumber,
        CaseReadinessItemKey.VehicleRegistration,
        CaseReadinessItemKey.VehicleMake,
        CaseReadinessItemKey.VehicleModel,
        CaseReadinessItemKey.VehicleMileage,
        CaseReadinessItemKey.IncidentDate,
        CaseReadinessItemKey.InspectionAddress,
        CaseReadinessItemKey.Images
    ];

    private static readonly CaseReadinessItemKey[] AskedForAgain =
        [CaseReadinessItemKey.VehicleRegistration, CaseReadinessItemKey.VehicleMileage];

    private static readonly CaseReadinessItemKey[] AskedForAgainOnTheWayIn =
    [
        CaseReadinessItemKey.VehicleRegistration,
        CaseReadinessItemKey.VehicleMake,
        CaseReadinessItemKey.VehicleModel,
        CaseReadinessItemKey.VehicleMileage
    ];

    /// <summary>A new Case that nobody has answered anything on, under a profile with every switch on.</summary>
    private static readonly CaseReadinessFacts Blank = new()
    {
        CaseId = Guid.Parse("c2c7b3de-58a4-4a0c-8f5e-1b7f0d9a3e26"),
        OnTheWayIn = true,
        StorageFailed = false,
        OriginalReportMissing = false,
        InstructionComplete = false,
        HasClaimNumberToGive = true,
        ClaimantNameRecorded = false,
        ClaimNumberRecorded = false,
        VehicleRegistrationRecorded = false,
        VehicleMakeRecorded = false,
        VehicleModelRecorded = false,
        VehicleMileageRecorded = false,
        IncidentDateRecorded = false,
        InspectionAddressRecorded = false,
        ImagesComplete = false,
        ExternalEstimateAwaited = false,
        ProfileId = ProfileId,
        ProfileVersion = 3,
        Requires = new()
    };

    private static readonly CaseReadinessFacts Answered = Blank with
    {
        InstructionComplete = true,
        ClaimantNameRecorded = true,
        ClaimNumberRecorded = true,
        VehicleRegistrationRecorded = true,
        VehicleMakeRecorded = true,
        VehicleModelRecorded = true,
        VehicleMileageRecorded = true,
        IncidentDateRecorded = true,
        InspectionAddressRecorded = true,
        ImagesComplete = true
    };

    [Fact]
    public void ABlankCaseIsMissingEveryItemInAskingOrder()
    {
        var asked = InstructionDraftFields.All.Where(field => field.Required).Select(field => field.CaseLabel);

        Assert.Equal(asked.Append("Images"), Names(Blank));
        Assert.False(CaseReadiness.Evaluate(Blank).NothingHolds);
    }

    [Theory]
    [InlineData(CaseReadinessItemKey.ClaimantName)]
    [InlineData(CaseReadinessItemKey.ClaimNumber)]
    [InlineData(CaseReadinessItemKey.VehicleRegistration)]
    [InlineData(CaseReadinessItemKey.VehicleMake)]
    [InlineData(CaseReadinessItemKey.VehicleModel)]
    [InlineData(CaseReadinessItemKey.VehicleMileage)]
    [InlineData(CaseReadinessItemKey.IncidentDate)]
    [InlineData(CaseReadinessItemKey.InspectionAddress)]
    [InlineData(CaseReadinessItemKey.Images)]
    public void EachItemHoldsOnlyWhenItsSwitchIsOn(CaseReadinessItemKey item)
    {
        var onlyThis = Only(item);

        Assert.Equal([item], Keys(Blank with { Requires = onlyThis }));
        Assert.False(CaseReadiness.Evaluate(Blank with { Requires = onlyThis }).NothingHolds);
        Assert.Empty(Keys(Answered with { Requires = onlyThis }));
        Assert.DoesNotContain(item, Keys(Blank with { Requires = Except(item) }));
    }

    [Fact]
    public void ACompleteInstructionIsAskedAgainForTheVehicleOnTheWayInAndThenOnlyItsRegistrationAndMileage()
    {
        var cleared = Blank with { InstructionComplete = true, ImagesComplete = true };

        Assert.Equal(AskedForAgainOnTheWayIn, Keys(cleared));
        Assert.Equal(AskedForAgain, Keys(cleared with { OnTheWayIn = false }));
    }

    [Fact]
    public void AOneOffIsAskedForNoClaimNumber() =>
        Assert.DoesNotContain(CaseReadinessItemKey.ClaimNumber, Keys(Blank with { HasClaimNumberToGive = false }));

    [Fact]
    public void AFailedStorageHoldsWhateverTheProfileAsksFor()
    {
        var evaluation = CaseReadiness.Evaluate(Answered with { StorageFailed = true, Requires = NothingRequired });

        var item = Assert.Single(evaluation.Missing);
        Assert.Equal("Document storage failed", item.Name);
        Assert.False(evaluation.NothingHolds);
    }

    [Fact]
    public void AMissingOriginalReportIsNamedAndHoldsNothing()
    {
        var evaluation = CaseReadiness.Evaluate(Answered with { OriginalReportMissing = true });

        var item = Assert.Single(evaluation.Missing);
        Assert.Equal("Original report missing", item.Name);
        Assert.True(evaluation.NothingHolds);
    }

    [Fact]
    public void AnAwaitedEstimateHoldsOnlyOnTheWayIn()
    {
        var awaiting = Answered with { ExternalEstimateAwaited = true, Requires = NothingRequired };

        Assert.Equal([CaseReadinessItemKey.ExternalEstimate], Keys(awaiting));
        Assert.Empty(Keys(awaiting with { OnTheWayIn = false }));
    }

    [Fact]
    public void PastNotReadyTheItemsAreStillNamed() =>
        Assert.Equal(Keys(Blank), Keys(Blank with { OnTheWayIn = false }));

    [Fact]
    public void TheEvaluationNamesTheProfileAndVersionItRead()
    {
        var evaluation = CaseReadiness.Evaluate(Answered);

        Assert.True(evaluation.NothingHolds);
        Assert.Equal("workflow-profile:7d1a3c52-0b6e-4a0f-8f0e-5d2b9c4e6a71", evaluation.PolicyKey);
        Assert.Equal(3, evaluation.PolicyVersion);
        Assert.Equal(evaluation, CaseReadiness.Evaluate(Answered));
    }

    [Fact]
    public void TheFilterAQueryUsesAgreesWithTheEvaluation()
    {
        var filter = CaseReadiness.NothingHolds.Compile();
        var anyProfile = CaseReadiness.NothingHoldsUnderAnyProfile.Compile();
        CaseReadinessFacts[] cases =
        [
            Blank,
            Answered,
            Blank with { Requires = NothingRequired },
            Blank with { InstructionComplete = true, ImagesComplete = true },
            Blank with { InstructionComplete = true, ImagesComplete = true, OnTheWayIn = false },
            Answered with { StorageFailed = true },
            Answered with { OriginalReportMissing = true },
            Answered with { ExternalEstimateAwaited = true },
            Answered with { ExternalEstimateAwaited = true, OnTheWayIn = false },
            Answered with { VehicleMileageRecorded = false, Requires = NothingRequired },
            Answered with { InstructionComplete = false, Requires = NothingRequired },
            .. Switched.Select(item => Blank with { Requires = Only(item) }),
            .. Switched.Select(item => Answered with { Requires = Only(item) })
        ];

        Assert.All(cases, facts =>
        {
            Assert.Equal(CaseReadiness.Evaluate(facts).NothingHolds, filter(facts));
            Assert.Equal(
                CaseReadiness.Evaluate(facts with { Requires = new() }).NothingHolds, anyProfile(facts));
        });
    }

    /// <summary>What every list says, and the heading an item has where it stands alone.</summary>
    [Fact]
    public void TheMissingItemsReadAsOneLineAndEachHasItsHeading()
    {
        Assert.Null(CaseReadiness.Evaluate(Answered).MissingText);
        Assert.Equal("Images", CaseReadiness.Evaluate(Answered with { ImagesComplete = false }).MissingText);
        var several = CaseReadiness.Evaluate(Blank with
        {
            StorageFailed = true,
            Requires = Set(Only(CaseReadinessItemKey.VehicleMileage), CaseReadinessItemKey.Images, true)
        });
        Assert.Equal("Document storage failed, vehicle mileage and images", several.MissingText);
        Assert.Equal(
            ["Document storage failed", "Vehicle mileage missing", "Images missing"],
            several.Missing.Select(item => item.Title));
        Assert.True(several.Lacks(CaseReadinessItemKey.DocumentStorage));
        Assert.False(several.Lacks(CaseReadinessItemKey.OriginalReport));
        Assert.Equal(
            "Original report missing",
            Assert.Single(CaseReadiness.Evaluate(Answered with { OriginalReportMissing = true }).Missing).Title);
    }

    private static IEnumerable<string> Names(CaseReadinessFacts facts) =>
        CaseReadiness.Evaluate(facts).Missing.Select(item => item.Name);

    private static IEnumerable<CaseReadinessItemKey> Keys(CaseReadinessFacts facts) =>
        CaseReadiness.Evaluate(facts).Missing.Select(item => item.Key);

    private static WorkflowProfileRequirements Only(CaseReadinessItemKey item) => Set(NothingRequired, item, true);

    private static WorkflowProfileRequirements Except(CaseReadinessItemKey item) => Set(new(), item, false);

    private static WorkflowProfileRequirements Set(
        WorkflowProfileRequirements requires, CaseReadinessItemKey item, bool on) => item switch
        {
            CaseReadinessItemKey.ClaimantName => requires with { ClaimantName = on },
            CaseReadinessItemKey.ClaimNumber => requires with { ClaimNumber = on },
            CaseReadinessItemKey.VehicleRegistration => requires with { VehicleRegistration = on },
            CaseReadinessItemKey.VehicleMake => requires with { VehicleMake = on },
            CaseReadinessItemKey.VehicleModel => requires with { VehicleModel = on },
            CaseReadinessItemKey.VehicleMileage => requires with { VehicleMileage = on },
            CaseReadinessItemKey.IncidentDate => requires with { IncidentDate = on },
            CaseReadinessItemKey.InspectionAddress => requires with { InspectionAddress = on },
            CaseReadinessItemKey.Images => requires with { Images = on },
            _ => throw new ArgumentOutOfRangeException(nameof(item), item, "The item has no switch.")
        };

    /// <summary>
    /// What refuses a staff move to Review, and an assignment from it: an item
    /// asked for and never answered, or the images. A registration or mileage
    /// cleared later, the original report and the awaited estimate refuse neither.
    /// </summary>
    [Fact]
    public void ReviewIsRefusedWhileAnItemAskedForWasNeverAnswered()
    {
        Assert.Equal((true, true), Refused(Blank));
        Assert.Equal((false, false), Refused(Answered));
        Assert.Equal((true, true), Refused(Answered with { InstructionComplete = false, VehicleMakeRecorded = false }));
        Assert.Equal((true, true), Refused(Answered with { ImagesComplete = false }));
        Assert.Equal((false, false), Refused(Blank with { Requires = NothingRequired }));
        Assert.Equal((false, false), Refused(Answered with
        {
            VehicleRegistrationRecorded = false, VehicleMileageRecorded = false,
            OriginalReportMissing = true, ExternalEstimateAwaited = true
        }));
    }

    /// <summary>A failed storage refuses the move to Review, naming itself; a Case in Review may still be assigned.</summary>
    [Fact]
    public void AFailedStorageRefusesTheMoveToReviewOnly()
    {
        var failed = Answered with { StorageFailed = true };

        Assert.Equal((true, false), Refused(failed));
        Assert.Contains(
            "Document storage failed",
            Assert.Throws<CaseReviewReadinessException>(() =>
                CaseLifecycleRules.RequireReviewReadiness(failed, entersReview: true)).Message,
            StringComparison.Ordinal);
    }

    private static (bool Move, bool Assign) Refused(CaseReadinessFacts facts)
    {
        return (Refuses(entersReview: true), Refuses(entersReview: false));

        bool Refuses(bool entersReview) => Record.Exception(() =>
            CaseLifecycleRules.RequireReviewReadiness(facts, entersReview)) is CaseReviewReadinessException;
    }
}
