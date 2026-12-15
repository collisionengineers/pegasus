using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Intake.Fw;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class FwInstructionExtractionPolicyTests
{
    [Fact]
    public void CurrentInstructionExcludesQuotedEarlierIdentityAndVehicle()
    {
        var current = Instruction(
            "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
            "05 May 2026", "06 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
            "Our Client Was Travelling Along The Main Road.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT");
        var quoted = Instruction(
            "29674-01", "Mr Yunus Mohammed Abdul Amin", "RE05XEX", "Honda CIVIC TYPE R",
            "04 May 2026", "05 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
            "Our Clients Vehicle Was Parked.", "Asaad", "AP10FBF Toyota VERSO");

        var result = Extract(current + "\n-----Original Message-----\n" + quoted);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal("Mr Dan-gabriel Ilie", draft.ClaimantName);
        Assert.Equal("29679-01", draft.ClaimNumber);
        Assert.Equal("BA69UMG", draft.VehicleRegistration);
        Assert.Equal("Toyota PRIUS", draft.VehicleMake);
        Assert.DoesNotContain(result.Fields.SelectMany(field => field.Candidates), candidate =>
            candidate.Value.Contains("Yunus", StringComparison.Ordinal)
            || candidate.Value.Contains("RE05XEX", StringComparison.Ordinal));
    }

    [Fact]
    public void QuotedOnlyInstructionCannotPopulateCurrentDraftFacts()
    {
        var quoted = Instruction(
            "29674-01", "Mr Yunus Mohammed Abdul Amin", "RE05XEX", "Honda CIVIC TYPE R",
            "04 May 2026", "05 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
            "Our Clients Vehicle Was Parked.", "Asaad", "AP10FBF Toyota VERSO");

        var result = Extract("Please see the earlier correspondence.\n-----Original Message-----\n" + quoted);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Null(draft.ClaimantName);
        Assert.Null(draft.ClaimNumber);
        Assert.Null(draft.VehicleRegistration);
        Assert.Null(draft.VehicleMake);
        Assert.Null(draft.DateOfIncident);
        Assert.Null(draft.InspectionAddress);
        Assert.Null(draft.AccidentCircumstances);
        Assert.Empty(result.Fields.SelectMany(field => field.Candidates));
    }

    [Fact]
    public void QuotedFragmentWithoutTheInstructionMarkerYieldsNoCandidates()
    {
        var result = Extract("Please see the earlier correspondence.\n-----Original Message-----\nClaim reference: 29674-01");
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Null(draft.ClaimNumber);
        Assert.Empty(result.Fields.SelectMany(field => field.Candidates));
    }

    [Fact]
    public void ThirdPartyAndInspectionLocationRemainSeparateRoles()
    {
        var result = Extract(Instruction(
            "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
            "05 May 2026", "06 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
            "Our Client Was Travelling Along The Main Road.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT"));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal("Somstar Recovery & Storage, Birmingham B5 6JX", draft.InspectionAddress);
        Assert.Equal("MrMartin", Field(result, "Third party name").SuggestedValue);
        Assert.Equal("FG19VFL", Field(result, "Third party registration").SuggestedValue);
        Assert.Equal("Ford TRANSIT CONNECT", Field(result, "Third party vehicle").SuggestedValue);
        var roles = new FwInstructionExtractionPolicy().FieldRoles;
        Assert.Equal("claimant", roles["Claimant name"].PartyRole);
        Assert.Equal("third-party", roles["Third party name"].PartyRole);
        Assert.Equal("inspection-location", roles["Inspection address"].PartyRole);
    }

    [Fact]
    public void ConflictingCurrentInstructionsAreAmbiguousRatherThanOrdered()
    {
        var first = Instruction(
            "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
            "05 May 2026", "06 May 2026", "", "First current account.", "MrMartin",
            "FG19VFL Ford TRANSIT CONNECT");
        var second = Instruction(
            "29626-01", "Catalin Anghelache", "KS21JUW", "Mercedes-Benz E 220 AMG LNE NGT ED PRM + D A",
            "15 April 2026", "06 May 2026", "", "Second current account.", "",
            "RE71KFD Ford TRANSIT CONNECT");

        var result = Extract(first, second);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Null(draft.ClaimantName);
        Assert.Null(draft.ClaimNumber);
        Assert.Null(draft.VehicleRegistration);
        Assert.True(Field(result, "Claimant name").HasConflict);
        Assert.True(Field(result, "Claim reference").HasConflict);
        Assert.True(Field(result, "Vehicle registration").HasConflict);
    }

    [Fact]
    public void SelectorUsesDocumentEvidenceWithoutSenderRouteActivation()
    {
        var read = Read(Instruction(
            "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
            "05 May 2026", "06 May 2026", "", "Current account.", "MrMartin",
            "FG19VFL Ford TRANSIT CONNECT") + "\nwww.fairwaylegal.co.uk");

        var selection = new InstructionExtractionPolicySelector([new FwInstructionExtractionPolicy()])
            .Select(read, InstructionDocumentSignature.InstructionRole);

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("FW", selection.Policy!.PrincipalCode);
    }

    [Fact]
    public void AnInstructionSentWithoutItsFooterSelectsTheProfileAndKeepsItsInspectionLocation()
    {
        // The 31470 shape of 10 November 2026: the whole block, and nothing
        // after the inspection location that names the firm.
        var withFooter = Instruction(
            "31470-01", "Mr Eshaan Malik Davies", "OO03PFT", "Triumph TRIDENT",
            "05 November 2026", "10 November 2026",
            "Individual Specialists Car Ltd 43-49 Western Road Hockley Birmingham B18 7QD",
            "Current account.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT");
        var footerless = withFooter[..withFooter.IndexOf("Should you have", StringComparison.Ordinal)].TrimEnd();
        Assert.DoesNotContain("fairwaylegal", footerless, StringComparison.OrdinalIgnoreCase);

        var selection = new InstructionExtractionPolicySelector([new FwInstructionExtractionPolicy()])
            .Select(Read(footerless), InstructionDocumentSignature.InstructionRole);
        var draft = Assert.IsType<InstructionDraft>(Extract(footerless).InstructionDraft);

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("FW", selection.Policy!.PrincipalCode);
        Assert.Equal("31470-01", draft.ClaimNumber);
        Assert.Equal("OO03PFT", draft.VehicleRegistration);
        Assert.Equal(
            "Individual Specialists Car Ltd 43-49 Western Road Hockley Birmingham B18 7QD",
            draft.InspectionAddress);
    }

    [Theory]
    [InlineData("Mileage: 45,000 km", "45,000 km", 45000L)]
    [InlineData("Milage - 45 000 kms", "45 000 kms", 45000L)]
    [InlineData("Mileage: 45000", "45000", 45000L)]
    public void TheMileageKeepsItsPrintedUnit(string line, string printed, long mileage)
    {
        var text = Instruction(
                "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
                "05 May 2026", "06 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
                "Our Client Was Travelling Along The Main Road.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT")
            .Replace("Damage:", $"Damage:\n{line}", StringComparison.Ordinal);

        var result = Extract(text);

        Assert.Equal(printed, Field(result, "Vehicle mileage").SuggestedValue);
        Assert.Equal(mileage, Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
    }

    /// <summary>
    /// A figure immediately followed by a qualifier the shared rule names is
    /// kept with that word and fills nothing (issue 2462). The word follows
    /// after one space, two spaces, a tab or a colon.
    /// </summary>
    [Theory]
    [InlineData("row-01", " ", "estimated", "estimated")]
    [InlineData("row-02", "  ", "estimated", "estimated")]
    [InlineData("row-03", "\t", "estimated", "estimated")]
    [InlineData("row-04", " : ", "estimated", "estimated")]
    [InlineData("row-05", " ", "Extrapolated", "Extrapolated")]
    [InlineData("row-06", "  ", "Extrapolated", "Extrapolated")]
    [InlineData("row-07", "\t", "Extrapolated", "Extrapolated")]
    [InlineData("row-08", " : ", "Extrapolated", "Extrapolated")]
    [InlineData("row-09", " ", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-10", "  ", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-11", "\t", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-12", " : ", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-13", " ", "Not Viewed", "Not Viewed")]
    [InlineData("row-14", "  ", "Not Viewed", "Not Viewed")]
    [InlineData("row-15", " (", "estimated)", "estimated")]
    [InlineData("row-16", " [", "Extrapolated]", "Extrapolated")]
    [InlineData("row-17", "\t", "estimated\tRepair cost: 1,200", "estimated")]
    [InlineData("row-18", " ", "estimated.", "estimated")]
    [InlineData("row-19", " ", "estimated by the claimant", "estimated by the claimant")]
    public void AQualifierRightAfterAPrintedMileageIsKeptAndNeverFills(
        string scenario, string separator, string wording, string kept)
    {
        _ = scenario;
        var line = $"Mileage: 48,000 miles{separator}{wording}";
        var result = Extract(Instruction(
                "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
                "05 May 2026", "06 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
                "Our Client Was Travelling Along The Main Road.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT")
            .Replace("Damage:", $"Damage:\n{line}", StringComparison.Ordinal));

        var stored = $"48,000 miles {kept}";
        var field = Field(result, "Vehicle mileage");
        Assert.Contains(field.Candidates, candidate => candidate.Value == stored);
        Assert.Null(Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
        Assert.Equal(
            kept == "Not Viewed" ? MileageCandidateQualifier.NotReading : QualifierOf(kept),
            DocumentMileage.ReadPrinted(stored)?.Qualifier);
    }

    /// <summary>
    /// Every other shape stores exactly what it stored before: nothing,
    /// "Viewed", "Provided by", punctuation, other wording, another column or a
    /// date after the figure fills the draft with the figure alone.
    /// </summary>
    [Theory]
    [InlineData("row-01", "Mileage: 48,000 miles Viewed", "48,000 miles")]
    [InlineData("row-02", "Mileage: 48,000 miles Provided by the repairing garage", "48,000 miles")]
    [InlineData("row-03", "Mileage: 48,000 miles.", "48,000 miles")]
    [InlineData("row-04", "Mileage: 48,000 miles approx", "48,000 miles")]
    [InlineData("row-05", "Mileage: 45000 Colour: Red", "45000")]
    [InlineData("row-06", "Mileage: 45000    Colour: Red", "45000")]
    [InlineData("row-07", "Mileage: 45000 12/05/2026", "45000")]
    [InlineData("row-08", "Mileage: 45000 Estimated Repair Cost: 1,200", "45000")]
    [InlineData("row-09", "Mileage: 45000 Estimate No: 123", "45000")]
    [InlineData("row-10", "Mileage: 45000 Research: 3 hours", "45000")]
    [InlineData("row-11", "Mileage: 45000 | Date: 12 May 2026", "45000")]
    public void AnythingElseAfterAPrintedMileageStaysThePlainFigureItAlwaysWas(string scenario, string line, string stored)
    {
        _ = scenario;
        var result = Extract(Instruction(
                "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
                "05 May 2026", "06 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
                "Our Client Was Travelling Along The Main Road.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT")
            .Replace("Damage:", $"Damage:\n{line}", StringComparison.Ordinal));

        var field = Field(result, "Vehicle mileage");
        Assert.Equal(stored, field.SuggestedValue);
        Assert.Equal(
            DocumentMileage.ReadPrinted(stored)!.Value,
            Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
    }

    private static MileageCandidateQualifier QualifierOf(string word) =>
        DocumentMileage.ReadPrinted($"1 {word}")!.Qualifier;

    [Theory]
    [InlineData("inline-empty-damage", "Make/Model: Example Motors Saloon Damage:", "Example Motors Saloon")]
    [InlineData("inline-with-damage-text", "Make/Model: Example Motors Hatchback   Damage: Nearside wing", "Example Motors Hatchback")]
    [InlineData("inline-tab-damage", "Make/Model: Example Motors Estate\tDamage: Rear bumper", "Example Motors Estate")]
    [InlineData("inline-blank-make", "Make/Model: Damage:", null)]
    public void InlineDamageOnTheMakeAndModelLineEndsTheVehicleValue(
        string scenario, string makeModelLine, string? expectedMake)
    {
        _ = scenario;
        var text = Instruction(
                "00001-01", "Example Claimant", "AA11AAA", "PLACEHOLDER",
                "01 June 2026", "02 June 2026", "Example Garage, Exampleton EX1 1EX",
                "Example account.", "Example Third Party", "BB22BBB Example Van")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("Make/Model: PLACEHOLDER\nDamage:", makeModelLine, StringComparison.Ordinal);

        var result = Extract(text);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal(expectedMake, draft.VehicleMake);
        if (expectedMake is not null)
        {
            Assert.DoesNotContain("Damage", draft.VehicleMake, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheFirmsNameWithoutTheInstructionHeadingSelectsNothing()
    {
        var read = Read("""
            Please see attached. www.fairwaylegal.co.uk
            Vehicle Registration Number: BA69UMG
            Make/Model: Toyota PRIUS
            """);

        var selection = new InstructionExtractionPolicySelector([new FwInstructionExtractionPolicy()])
            .Select(read, InstructionDocumentSignature.InstructionRole);

        Assert.NotEqual(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Null(selection.Policy);
    }

    private static InstructionExtractionResult Extract(params string[] fragments) =>
        new FwInstructionExtractionPolicy().Extract(
            Read(fragments),
            new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero),
            new("FW", FwInstructionExtractionPolicy.DocumentProfileKeyValue, 1));

    private static IntakeSourceReadResult Read(params string[] fragments) => new(
        IntakeSourceReadStatus.Readable,
        fragments.Select((text, index) => new IntakeContentFragment(
            IntakeEvidenceSource.EmailBody,
            $"FW message part {index + 1}",
            text)).ToArray(),
        [],
        [],
        RequiresOcr: false);

    private static InstructionReviewField Field(InstructionExtractionResult result, string name) =>
        Assert.Single(result.Fields, field => field.Name == name);

    private static string Instruction(
        string reference,
        string insured,
        string registration,
        string vehicle,
        string accidentDate,
        string letterDate,
        string inspectionLocation,
        string circumstances,
        string thirdPartyName,
        string thirdPartyVehicle) => $"""
        New INSTRUCTIONS:
        Date: {letterDate}
        Our Ref: {reference}
        Our Insured: Name: {insured}
        Address: 44 Piccadilly Crescent, Tamworth B78 2EL
        Accident Date: {accidentDate} Time: 17:00
        Vehicle Registration Number: {registration}
        Make/Model: {vehicle}
        Damage:
        Accident Location: Ashby Rd B5493 Near Kings Ln
        Circumstance: {circumstances}
        Third Party Name {thirdPartyName}
        Third Party Reg: {thirdPartyVehicle}
        Inspection Location:
        {inspectionLocation}
        Should you have any query relating to the attached please kindly respond to Info@fairwaylegal.co.uk
        """;
}
