using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

public sealed class AutomaticCaseReadinessTests
{
    [Fact]
    public void ReadinessEvaluationHasValueEqualityAcrossIndependentReads()
    {
        var first = new CaseCompletenessEvaluation(false, "case-workflow", 1)
        {
            MissingRequirements = new List<string> { "Images" }
        };
        var second = first with { MissingRequirements = new List<string> { "Images" } };
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, second with { MissingRequirements = ["Inspection address"] });
    }

    [Fact]
    public void ConfiguredRequirementsChangeReadinessWithoutChangingEvidence()
    {
        var facts = new CaseCompleteness(true, false);
        var configuration = new CaseWorkflowConfiguration("case-workflow", 2) { RequireImages = false };
        Assert.True(CaseCompletenessPolicy.Evaluate(facts, configuration, CaseVehicleGate.Open).SatisfiesPolicy);
        Assert.False(facts.ImagesComplete);
        Assert.Empty(configuration.MissingRequirements(facts, CaseVehicleGate.Open));
        Assert.Equal(["Images"], (configuration with { RequireImages = true }).MissingRequirements(facts, CaseVehicleGate.Open));
    }
    private static readonly CaseWorkflowConfiguration Configuration =
        new("case-workflow", 1);

    [Fact]
    public void CompleteEvidenceIsReadyWithoutStaffConfirmation()
    {
        var completeness = new CaseCompleteness(true, true);

        Assert.True(completeness.IsReadyForReview(CaseVehicleGate.Open));
        Assert.True(CaseCompletenessPolicy.Evaluate(
            completeness, Configuration, CaseVehicleGate.Open).SatisfiesPolicy);
        Assert.Equal(
            ["ImagesComplete", "InstructionComplete"],
            typeof(CaseCompleteness).GetProperties()
                .Select(property => property.Name)
                .Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void MissingEvidenceIsNotReady(
        bool instructionComplete,
        bool imagesComplete)
    {
        var completeness = new CaseCompleteness(instructionComplete, imagesComplete);

        Assert.False(completeness.IsReadyForReview(CaseVehicleGate.Open));
        Assert.False(CaseCompletenessPolicy.Evaluate(
            completeness, Configuration, CaseVehicleGate.Open).SatisfiesPolicy);
    }

    [Fact]
    public void NoMileageKeepsACompleteCaseOutOfReview()
    {
        // No mileage keeps a Case Not ready on every route, whatever
        // the configured items; it is its own requirement.
        var completeness = new CaseCompleteness(true, true);
        var configuration = Configuration with { RequireInstructions = false, RequireImages = false };

        var noMileage = new CaseVehicleGate(true, true, true, false);
        Assert.False(completeness.IsReadyForReview(noMileage));
        var evaluation = CaseCompletenessPolicy.Evaluate(completeness, configuration, noMileage);
        Assert.False(evaluation.SatisfiesPolicy);
        Assert.Equal([CaseWorkflowConfiguration.VehicleMileageRequirement], evaluation.MissingRequirements);
    }

    [Fact]
    public void NoRegistrationKeepsACaseWithItsMileageOutOfReview()
    {
        // A Case with no registration stays Not ready even when its
        // mileage is recorded, and the registration is named as what it waits for.
        var completeness = new CaseCompleteness(true, true);
        var noRegistration = new CaseVehicleGate(false, true, true, true);

        Assert.False(completeness.IsReadyForReview(noRegistration));
        var evaluation = CaseCompletenessPolicy.Evaluate(completeness, Configuration, noRegistration);
        Assert.False(evaluation.SatisfiesPolicy);
        Assert.Equal([CaseWorkflowConfiguration.VehicleRegistrationRequirement], evaluation.MissingRequirements);
        // The name is the instruction item's own label, as the mileage's is.
        Assert.Contains(
            Pegasus.Core.Intake.InstructionDraftFields.All,
            field => field.CaseDataFieldName == CaseDataFieldNames.VehicleRegistration
                && field.Label == CaseWorkflowConfiguration.VehicleRegistrationRequirement);
    }

    [Fact]
    public void NeitherVehicleFactNamesTheRegistrationFirst()
    {
        // In the order they are asked for (the mileage after the registration).
        Assert.Equal(
            [
                CaseWorkflowConfiguration.VehicleRegistrationRequirement,
                CaseWorkflowConfiguration.VehicleMileageRequirement,
                "Images"
            ],
            Configuration.MissingRequirements(new CaseCompleteness(true, false), new CaseVehicleGate(false, true, true, false)));
    }

    [Fact]
    public void MissingItemsAppearOnceInAskingOrderBeforeImagesAndTheGarageEstimate()
    {
        string[] items = ["Claimant name", "Claim reference", "Vehicle registration", "Vehicle make",
            "Vehicle model", "Vehicle mileage", "Incident date", "Inspection address"];
        var gate = new CaseVehicleGate(false, false, false, false) { ExternalEstimateFiled = false };
        var missing = Configuration.MissingRequirements(new(false, false), gate, items);
        Assert.Equal([.. items, "Images", "External estimate"], missing);
        Assert.DoesNotContain("Instructions", missing);
    }

    [Fact]
    public void VehicleFactsStillHoldWhenBothSwitchesAreOffOrTheInstructionClearedOnce()
    {
        var gate = new CaseVehicleGate(true, false, false, true);
        var relaxed = Configuration with { RequireInstructions = false, RequireImages = false };
        Assert.Equal(["Vehicle make", "Vehicle model"],
            relaxed.MissingRequirements(new(false, false), gate, ["Claim reference"]));
        Assert.Equal(["Vehicle make", "Vehicle model"],
            Configuration.MissingRequirements(new(true, true), gate));
        Assert.False(gate.IsOpen);
        Assert.True(CaseCompletenessPolicy.VehicleGate(
            CaseLifecycleState.Review, null, null, null, null, CaseGarageFacts.None).IsOpen);
    }

    [Theory]
    [InlineData(null, "AB12CDE", null, true, false)]
    [InlineData(null, "AB12CDE", 41_000L, true, true)]
    [InlineData(null, null, 41_000L, false, true)]
    [InlineData(null, " ", 41_000L, false, true)]
    [InlineData(CaseLifecycleState.NotReady, "AB12CDE", null, true, false)]
    [InlineData(CaseLifecycleState.NotReady, "AB12CDE", 41_000L, true, true)]
    [InlineData(CaseLifecycleState.NotReady, null, 41_000L, false, true)]
    [InlineData(CaseLifecycleState.NotReady, null, null, false, false)]
    [InlineData(CaseLifecycleState.Review, null, null, true, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, null, null, true, true)]
    public void TheVehicleGateStandsOnlyOnTheWayIntoReview(
        CaseLifecycleState? state,
        string? registration,
        long? mileage,
        bool registrationRecorded,
        bool mileageRecorded)
    {
        // A Case already past Not ready has passed the gate: neither fact sends it back.
        var gate = CaseCompletenessPolicy.VehicleGate(state, registration, "Ford", "Focus", mileage, CaseGarageFacts.None);
        Assert.Equal(new CaseVehicleGate(registrationRecorded, true, true, mileageRecorded), gate);
        Assert.Equal(registrationRecorded && mileageRecorded, gate.IsOpen);
    }
}
