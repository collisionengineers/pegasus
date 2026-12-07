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
    /// The words printed after a mileage are read by the rule every document
    /// reader shares (issue 2462): nothing, "Viewed" or "Provided by" leave a
    /// reading stored as the figure and unit, so the draft fills as it always
    /// did; estimated, extrapolated or researched are kept with their word and
    /// fill nothing; any other words make it not a reading.
    /// </summary>
    [Theory]
    [InlineData("Mileage: 48,000 miles Viewed", "48,000 miles", 48000L, MileageCandidateQualifier.Reading)]
    [InlineData("Mileage: 48,000 miles Provided by the repairing garage", "48,000 miles", 48000L, MileageCandidateQualifier.Reading)]
    [InlineData("Mileage: 45,000 miles.", "45,000 miles", 45000L, MileageCandidateQualifier.Reading)]
    [InlineData("Mileage: 45000    Colour: Red", "45000", 45000L, MileageCandidateQualifier.Reading)]
    [InlineData("Mileage: 48,000 miles estimated", "48,000 miles estimated", null, MileageCandidateQualifier.Estimated)]
    [InlineData("Mileage: 48,000 miles Extrapolated", "48,000 miles Extrapolated", null, MileageCandidateQualifier.Extrapolated)]
    [InlineData("Mileage: 48,000 km researched on the MOT website", "48,000 km researched on the MOT website", null, MileageCandidateQualifier.Researched)]
    [InlineData("Mileage: 48,000 miles Not Viewed", "48,000 miles Not Viewed", null, MileageCandidateQualifier.NotReading)]
    [InlineData("Mileage: 48,000 miles approx", "48,000 miles approx", null, MileageCandidateQualifier.NotReading)]
    public void TheWordsAfterAPrintedMileageDecideWhetherItIsAReading(
        string line, string stored, long? mileage, MileageCandidateQualifier qualifier)
    {
        var text = Instruction(
                "29679-01", "Mr Dan-gabriel Ilie", "BA69UMG", "Toyota PRIUS",
                "05 May 2026", "06 May 2026", "Somstar Recovery & Storage, Birmingham B5 6JX",
                "Our Client Was Travelling Along The Main Road.", "MrMartin", "FG19VFL Ford TRANSIT CONNECT")
            .Replace("Damage:", $"Damage:\n{line}", StringComparison.Ordinal);

        var result = Extract(text);

        var field = Field(result, "Vehicle mileage");
        Assert.Contains(field.Candidates, candidate => candidate.Value == stored);
        Assert.Equal(mileage, Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
        Assert.Equal(qualifier, DocumentMileage.ReadPrinted(stored)?.Qualifier);
        if (mileage is not null)
        {
            Assert.Equal(stored, field.SuggestedValue);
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
