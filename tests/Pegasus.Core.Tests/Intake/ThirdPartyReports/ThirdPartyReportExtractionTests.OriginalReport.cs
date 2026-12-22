using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

/// <summary>
/// What each report family's printed layout fills on an Audit's Original
/// report cells (v28 P51, #840): the extraction read through
/// <see cref="OriginalReportPrefillPolicy.Read"/>. The expected cells are the
/// vocabulary's own literals, written out rather than taken from the policy.
/// </summary>
public sealed partial class ThirdPartyReportExtractionTests
{
    private const string LairdAssessment = """
            Our Reference     Your Reference                       Date

             26-                   AMA/46320/1                     1st Sep 2026
             1868852/2512559

         Repairable Damage Assessment Report

            Re: Mr Lee Rowland

            Status        Repairable
            Legal Status  Roadworthy

        Email: enquiries@laird-assessors.com   Web:  www.laird-assessors.com
        """;

    /// <summary>
    /// Page 1 of a Laird total-loss report as the production reader reads it:
    /// the salvage cells sit where a repairable report prints its repair cost.
    /// </summary>
    private const string LairdTotalLoss = """
        Vehicle Details Claim Details
        Make Hyundai
        Model Ioniq Premium Se Ev
        Registration FY21XPH
        Engineer's Value £9,903.00
        Salvage Value £990.30
        Salvage Category Category S
        Status Total Loss
        Legal Status Unroadworthy
        Impact Magnitude Moderate
        Claimant Mr Gurnam Singh
        Accident Date 27/09/2026
        Our Reference
        26-1941005/2595303
        Your Reference
        /REB/48982/1
        Date
        2nd Oct 2026
        Total Loss Damage Assessment Report
        Page 1 of 15
        Email: enquiries@laird-assessors.com
        """;

    [Fact]
    public void LairdsTotalLossReportFillsEveryOriginalReportCell()
    {
        var result = Read(LairdTotalLoss);
        var reading = Cells(LairdTotalLoss);

        Assert.Equal(ThirdPartyReportFamily.Laird, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
        Assert.Equal("Laird Assessors", reading.Assessor);
        Assert.Equal("2026-10-02", reading.ReportDate);
        Assert.Equal("unroadworthy", reading.Roadworthiness);
        Assert.Equal("total_loss", reading.Outcome);
        Assert.False(reading.OutcomeUnreadable);
        Assert.Equal("990.30", Value(result, ThirdPartyReportFields.SalvageValue, ""));
        Assert.Equal("S", Value(result, ThirdPartyReportFields.SalvageCategory, ""));
        Assert.Equal("REB/48982/1", Value(result, ThirdPartyReportFields.ClaimReference, "your-ref"));
    }

    [Fact]
    public void TheConnexusNarrativeFillsEveryOriginalReportCell()
    {
        var reading = Cells(ConnexusHeader);

        Assert.Equal("Connexus Vehicle Assessors", reading.Assessor);
        Assert.Equal("2026-03-09", reading.ReportDate);
        Assert.Equal("unroadworthy", reading.Roadworthiness);
        Assert.Equal("repairable", reading.Outcome);
        Assert.False(reading.OutcomeUnreadable);
    }

    [Fact]
    public void TheNarrativeTitleIsReadAsTheReportOutcome()
    {
        var connexus = Row(Read(ConnexusHeader), ThirdPartyReportFields.Outcome, string.Empty);
        var exclusive = Row(Read(ExclusiveErehrHeader), ThirdPartyReportFields.Outcome, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, connexus!.Disposition);
        Assert.Equal("Repairable", connexus.NormalizedValue);
        Assert.Equal(SourceCandidateDisposition.Usable, exclusive!.Disposition);
        Assert.Equal("REPAIRABLE", exclusive.NormalizedValue);
    }

    [Fact]
    public void AConnexusTotalLossReportFillsEveryOriginalReportCell()
    {
        var reading = Cells(ConnexusTotalLossCatS);

        Assert.Equal("Connexus Vehicle Assessors", reading.Assessor);
        Assert.Equal("2026-12-03", reading.ReportDate);
        Assert.Equal("unroadworthy", reading.Roadworthiness);
        Assert.Equal("total_loss", reading.Outcome);
        Assert.False(reading.OutcomeUnreadable);
    }

    [Fact]
    public void TheTotalLossTitleCarriesItsSalvageCategory()
    {
        // The salvage paragraph's own category worded away, the title alone
        // carries it, and the row keeps the title's printed words.
        var result = Read(ConnexusTotalLossCatS.Replace(
            "this is Category S, (Structural damage) and can be sold as repairable salvage",
            "this is recorded in the report's title and can be sold as repairable salvage",
            StringComparison.Ordinal));
        var row = Row(result, ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("S", row.NormalizedValue);
        Assert.Equal("Total Loss Report - Cat S", row.RawValue);
    }

    [Fact]
    public void AReportWhoseHistoryRecordsAnEarlierCategoryKeepsTheCurrentOne()
    {
        var result = Read(ConnexusTotalLossCatN);

        Assert.Equal("total_loss", Cells(ConnexusTotalLossCatN).Outcome);
        Assert.Equal("N", Value(result, ThirdPartyReportFields.SalvageCategory, string.Empty));
    }

    [Fact]
    public void AHistoryThatQuotesTheMatrixSentenceForTheOldCategoryDoesNotConflict()
    {
        // The vehicle history quotes the salvage paragraph's own sentence for
        // the earlier Category S loss, before the SALVAGE section states the
        // current one: the sentence is read only where the report states it.
        var text = ConnexusTotalLossCatN.Replace(
            "An entry exists on the MIAFTR register with a loss dated on 24/10/2025. Cat S Structural Damage - Not Stolen -",
            "The previous engineer recorded, under the salvage categorisation matrix, that this was Category S.",
            StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("N", row.NormalizedValue);
        Assert.Equal("total_loss", Cells(text).Outcome);
    }

    /// <summary>
    /// The pch5 fixture's SALVAGE paragraph, as the salvage tests replace it
    /// with the shapes they prove.
    /// </summary>
    private const string SalvageParagraph = """
        SALVAGE
        We are not aware of any outstanding recovery charge nor have we been advised that any storage charges are
        accruing. Under the current salvage categorisation matrix this would be Category 'N' meaning there was no apparent
        structural damage evident within the scope of our inspection.
        """;

    [Fact]
    public void AHistoryPrintedStraightAfterTheSalvageSectionDoesNotConflict()
    {
        // The salvage paragraph is absent and a history section that quotes
        // the matrix sentence follows straight after the SALVAGE heading: the
        // section boundary ends the salvage paragraph there, and the title's
        // own category stands.
        var text = ConnexusTotalLossCatN.Replace(
            SalvageParagraph,
            """
            SALVAGE
            No assessment made.
            VEHICLE HISTORY
            Under the previous salvage categorisation matrix this was Category S.
            """,
            StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("N", row.NormalizedValue);
        Assert.Equal("total_loss", Cells(text).Outcome);
    }

    /// <summary>
    /// The shapes the instance's reports print, each with the title's own
    /// category worded away so the paragraph is the category's only reader:
    /// the matrix sentence starts on the first line after the SALVAGE heading
    /// (30 of 52) or wraps onto the second (22 of 52), and the wrap may fall
    /// inside the matched phrase itself. An ordinary lowercase continuation
    /// line is not a heading, so the paragraph keeps it.
    /// </summary>
    [Theory]
    [InlineData("first line")]
    [InlineData("wrapped line")]
    [InlineData("phrase wrap")]
    public void TheSalvageParagraphReadsBothPrintedShapes(string shape)
    {
        var body = shape switch
        {
            "first line" => """
                Under the current salvage categorisation matrix this would be Category 'N' meaning there was no
                apparent structural damage evident within the scope of our inspection.
                """,
            "wrapped line" => """
                Under the current
                salvage categorisation matrix this would be Category 'N' meaning there was no
                apparent structural damage evident within the scope of our inspection.
                """,
            _ => """
                Under the current salvage
                categorisation matrix this would be Category 'N' meaning there was no
                apparent structural damage evident within the scope of our inspection.
                """
        };
        var text = ConnexusTotalLossCatN
            .Replace("Total Loss Report - Cat N", "Total Loss Report", StringComparison.Ordinal)
            .Replace(SalvageParagraph, "SALVAGE\n" + body, StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("N", row.NormalizedValue);
    }

    [Fact]
    public void ABreakInsideTheMatchedPhraseIsNotCrossed()
    {
        // A blank line breaks the paragraph inside the matched phrase itself:
        // the phrase does not cross it, so the title's category stands without
        // a false conflict against an unread one.
        var text = ConnexusTotalLossCatN.Replace(
            SalvageParagraph,
            """
            SALVAGE
            Under the current salvage categorisation

            matrix this would be Category 'S'.
            """,
            StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("N", row.NormalizedValue);
    }

    [Fact]
    public void APaddedSalvageLineWithNoSentenceReadsNoCategoryWithoutBacktracking()
    {
        // "salvage" followed by a run of padding spaces and no matrix
        // sentence: the wrap is one character per repetition, so the failed
        // match is linear however the text is padded, and nothing is read.
        var text = ConnexusTotalLossCatN
            .Replace("Total Loss Report - Cat N", "Total Loss Report", StringComparison.Ordinal)
            .Replace(
                SalvageParagraph,
                "SALVAGE\nthe salvage" + new string(' ', 200) + "value is low.",
                StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Missing, row!.Disposition);
    }

    [Fact]
    public void TheSalvageSentenceStopsAtAFooterLine()
    {
        // A page footer interrupts the sentence before its category: the
        // paragraph ends there, so the title's category stands alone rather
        // than conflicting with an unread one.
        var text = ConnexusTotalLossCatN.Replace(
            SalvageParagraph,
            """
            SALVAGE
            Under the current salvage categorisation matrix
            Page: 2
            this would be Category 'S'.
            """,
            StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("N", row.NormalizedValue);
    }

    [Fact]
    public void TheSalvageSentenceStopsAtABlankLine()
    {
        // A blank line breaks the paragraph before its category: the sentence
        // does not continue past it.
        var text = ConnexusTotalLossCatN.Replace(
            SalvageParagraph,
            """
            SALVAGE
            Under the current salvage categorisation matrix

            this would be Category 'S'.
            """,
            StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("N", row.NormalizedValue);
    }

    [Fact]
    public void TheSalvageParagraphCarriesTheCategoryWhenTheTitleDoesNot()
    {
        // The title's own category annotation worded away, the SALVAGE
        // paragraph alone states it.
        var text = ConnexusTotalLossCatS.Replace(
            "Total Loss Report - Cat S", "Total Loss Report", StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.SalvageCategory, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal("S", row.NormalizedValue);
        Assert.Equal("total_loss", Cells(text).Outcome);
    }

    [Fact]
    public void TheExclusiveTotalLossReportFillsItsCellsAndCategory()
    {
        var reading = Cells(ExclusiveTotalLossCatN);

        // The assessor cell records the family's own issuer name; the
        // letterhead without "Vehicle" is the raw evidence beside it.
        Assert.Equal("Exclusive Vehicle Assessors", reading.Assessor);
        Assert.Equal("2026-12-03", reading.ReportDate);
        Assert.Equal("total_loss", reading.Outcome);
        Assert.Equal(
            "N",
            Value(Read(ExclusiveTotalLossCatN), ThirdPartyReportFields.SalvageCategory, string.Empty));
    }

    [Fact]
    public void ARepairableReportCitingAnEarlierTotalLossReportStaysRepairable()
    {
        var reading = Cells(ConnexusHeader + EarlierTotalLossCitation);

        Assert.Equal("repairable", reading.Outcome);
        Assert.False(reading.OutcomeUnreadable);
    }

    [Fact]
    public void TheExclusiveNarrativeFillsEveryOriginalReportCell()
    {
        var reading = Cells(ExclusiveErehrHeader);

        Assert.Equal("Exclusive Vehicle Assessors", reading.Assessor);
        Assert.Equal("2026-03-11", reading.ReportDate);
        Assert.Equal("roadworthy", reading.Roadworthiness);
        Assert.Equal("repairable", reading.Outcome);
    }

    [Fact]
    public void MontgomeryPrintsNoReportDateSoOnlyItsOutcomeAndAssessorFill()
    {
        var reading = Cells(MontgomeryCosts + "\nRoadworthy     NO\n");

        Assert.Equal("Montgomery Assessors", reading.Assessor);
        Assert.Null(reading.ReportDate);
        Assert.Equal("unroadworthy", reading.Roadworthiness);
        Assert.Equal("repairable", reading.Outcome);
    }

    [Fact]
    public void LairdsStatusAndLegalStatusFillTheOutcomeAndRoadworthiness()
    {
        var reading = Cells(LairdAssessment);

        Assert.Equal("Laird Assessors", reading.Assessor);
        Assert.Equal("2026-09-01", reading.ReportDate);
        Assert.Equal("roadworthy", reading.Roadworthiness);
        Assert.Equal("repairable", reading.Outcome);
    }

    [Fact]
    public void SPrintsVehicleStatusAndRoadworthinessWordFillTheirCells()
    {
        var reading = Cells(SPrintTotals + """

            Vehicle Status   : REPAIRABLE
            Condition        : UNROADWORTHY
            """);

        Assert.Equal("sPrint Assessors", reading.Assessor);
        Assert.Equal("2026-08-18", reading.ReportDate);
        Assert.Equal("unroadworthy", reading.Roadworthiness);
        Assert.Equal("repairable", reading.Outcome);
    }

    /// <summary>
    /// The production reader's shape of the same two layouts: Laird's header
    /// broken one cell per line, and sPrint's label keeping its column padding.
    /// </summary>
    [Fact]
    public void TheProductionReadersLairdAndSPrintShapesFillTheSameCells()
    {
        var laird = Cells("""
            Our Reference
            26-1918326/2561054
            Your Reference
            REB/ND/48099/1
            Date
            1st Sep 2026
            Repairable Damage Assessment Report
            Status Repairable
            Legal Status Roadworthy
            Email: enquiries@laird-assessors.com
            """);
        var sprint = Cells(SPrintTotals + """

            Transmission : MANUAL Vehicle  Status : REPAIRABLE
            Colour : WHITE : ROADWORTHY
            """);

        Assert.Equal("2026-09-01", laird.ReportDate);
        Assert.Equal("repairable", laird.Outcome);
        Assert.Equal("roadworthy", laird.Roadworthiness);
        Assert.Equal("repairable", sprint.Outcome);
        Assert.Equal("roadworthy", sprint.Roadworthiness);
    }

    [Fact]
    public void ConflictingRoadworthinessFillsNothingAndLeavesTheOtherCells()
    {
        var reading = Cells(ConnexusHeader + "\n     Roadworthy: Yes\n");

        Assert.Null(reading.Roadworthiness);
        Assert.Equal("Connexus Vehicle Assessors", reading.Assessor);
        Assert.Equal("repairable", reading.Outcome);
    }

    [Fact]
    public void AStatusTheCellsCannotHoldIsUnreadableAndKeepsTheVerdictOut()
    {
        var reading = Cells(LairdAssessment.Replace(
            "Status        Repairable", "Status        Uneconomical", StringComparison.Ordinal));

        Assert.Null(reading.Outcome);
        Assert.True(reading.OutcomeUnreadable);
        Assert.False(OriginalReportPrefillPolicy.Writes(reading, AuditAssessment.Repairable)
            .ContainsKey(AssessmentVocabulary.OriginalReportOutcome));
    }

    [Fact]
    public void AnOutcomeAndAStatusThatDisagreeAreUnreadable()
    {
        var candidate = Read(ConnexusHeader).Candidate!;
        var outcome = candidate.Damage.Outcome!;
        var disagreeing = candidate with
        {
            Damage = candidate.Damage with
            {
                Repairability = new ThirdPartyReportFact<string?>("TOTAL LOSS", outcome.Source)
            }
        };

        var reading = OriginalReportPrefillPolicy.Read(disagreeing, new string('a', 64));

        Assert.Null(reading.Outcome);
        Assert.True(reading.OutcomeUnreadable);
    }

    [Fact]
    public void AReportNoSignatureMatchesFillsNothingButLetsTheVerdictStandIn()
    {
        var result = Read("A letter that is not an engineer report.");
        var reading = OriginalReportPrefillPolicy.Read(result.Candidate, new string('a', 64));

        Assert.Null(result.Candidate);
        Assert.Equal(
            new Dictionary<string, string> { ["original_report.outcome"] = "total_loss" },
            OriginalReportPrefillPolicy.Writes(reading, AuditAssessment.TotalLoss));
    }

    /// <summary>
    /// The speedo reading the narrative prints is the report's mileage, in the
    /// Case's own unit words, so it can fill an empty Case mileage.
    /// </summary>
    [Fact]
    public void TheNarrativesSpeedoReadingIsTheReportsMileage()
    {
        var reading = Cells(ConnexusHeader);

        Assert.Equal(46954L, reading.Mileage);
        Assert.Equal("miles", reading.MileageUnit);
        Assert.Equal("LD71JHJ", reading.Registration);
    }

    [Fact]
    public void AReportStatingKilometresKeepsItsUnit()
    {
        var reading = Cells(ConnexusHeader.Replace(
            "Speedo: 46954     Miles", "Speedo: 46954     Km", StringComparison.Ordinal));

        Assert.Equal(46954L, reading.Mileage);
        Assert.Equal("kilometres", reading.MileageUnit);
    }

    [Fact]
    public void AReportPrintingNoMileageStatesNone()
    {
        var reading = Cells(LairdAssessment);

        Assert.Null(reading.Mileage);
        Assert.Null(reading.MileageUnit);
    }

    [Fact]
    public void EveryFilledAssessorIsOneTheSectionOffers()
    {
        foreach (var text in new[] { ConnexusHeader, ExclusiveErehrHeader, MontgomeryCosts, LairdAssessment, SPrintTotals })
        {
            Assert.Contains(Cells(text).Assessor!, ThirdPartyReportProfiles.KnownIssuers);
        }
    }

    /// <summary>
    /// The figures beside the four details, each in its field's own form, so
    /// the box shows what the report printed and nothing it did not.
    /// </summary>
    [Fact]
    public void MontgomerysPrintedFiguresAreRead()
    {
        var figures = Figures(MontgomeryCosts);

        Assert.Equal("19277.42", figures[OriginalReportFields.RepairCostIncVat]);
        Assert.Equal("16064.52", figures[OriginalReportFields.RepairCostExVat]);
        Assert.Equal("3212.90", figures[OriginalReportFields.Vat]);
        Assert.Equal("26.2", figures[OriginalReportFields.LabourHours]);
        Assert.Equal("90.00", figures[OriginalReportFields.LabourRate]);
        Assert.Equal("1582.20", figures[OriginalReportFields.Labour]);
        Assert.Equal("12987.21", figures[OriginalReportFields.Parts]);
        Assert.Equal("1228.11", figures[OriginalReportFields.PaintAndMaterials]);
        Assert.Equal("267.00", figures[OriginalReportFields.Specialist]);
        // Its "Valuation" is £18,880; the final "VEHICLE VALUE" is the one taken.
        Assert.Equal("30000.00", figures[OriginalReportFields.EngineersValue]);
        Assert.Equal("115977", figures[OriginalReportFields.Mileage]);
        Assert.Equal("miles", figures[OriginalReportFields.MileageUnit]);
        Assert.Equal("Glasses", figures[OriginalReportFields.Guide]);
        Assert.Equal("14223.00", figures[OriginalReportFields.Trade]);
        Assert.Equal("18880.00", figures[OriginalReportFields.Retail]);
        Assert.Equal("DA/425", figures[OriginalReportFields.Reference]);
        Assert.DoesNotContain(OriginalReportFields.Mid, figures.Keys);
        Assert.DoesNotContain(OriginalReportFields.SalvageCategory, figures.Keys);
    }

    [Fact]
    public void LairdsTotalLossReportGivesItsSalvageFigures()
    {
        var figures = Figures(LairdTotalLoss);

        Assert.Equal("S", figures[OriginalReportFields.SalvageCategory]);
        Assert.Equal("990.30", figures[OriginalReportFields.SalvageValue]);
        Assert.Equal("26-1941005/2595303", figures[OriginalReportFields.Reference]);
    }

    /// <summary>
    /// The narrative prints the repairer's first figures and the agreed ones:
    /// the agreed ones are the report's. It prints no final value, so its
    /// pre-accident value is taken.
    /// </summary>
    [Fact]
    public void TheAgreedCostsAreTakenOverTheFirstEstimate()
    {
        var figures = Figures(ConnexusHeader + "\n\n" + ConnexusCosts);

        Assert.Equal("6143.90", figures[OriginalReportFields.RepairCostIncVat]);
        Assert.Equal("3351.95", figures[OriginalReportFields.Labour]);
        Assert.Equal("859.05", figures[OriginalReportFields.PaintAndMaterials]);
        Assert.Equal("192.95", figures[OriginalReportFields.Specialist]);
        Assert.Equal("9267.00", figures[OriginalReportFields.EngineersValue]);
    }

    /// <summary>A supplement's costs and a contract repair's sum are not the report's repair cost.</summary>
    [Fact]
    public void ASupplementOrAContractRepairGivesNoRepairCost()
    {
        foreach (var text in new[] { LairdSupplement, SPrintContractRepairWithoutTotals })
        {
            var figures = Figures(text);

            Assert.DoesNotContain(OriginalReportFields.RepairCostIncVat, figures.Keys);
            Assert.DoesNotContain(OriginalReportFields.RepairCostExVat, figures.Keys);
        }
    }

    /// <summary>
    /// A contract repair's sum has a figure of its own. The costs sPrint prints
    /// as £0.00 beside it are not the report's costs and are left out; its
    /// labour rate, its vehicle value and its outcome stay as printed.
    /// </summary>
    [Fact]
    public void AContractRepairsSumStandsInPlaceOfItsZeroCosts()
    {
        foreach (var text in new[] { SPrintTotals, SPrintContractRepairWithoutTotals })
        {
            var figures = Figures(text);

            Assert.Equal("8250.00", figures[OriginalReportFields.ContractRepair]);
            Assert.Equal("85.00", figures[OriginalReportFields.LabourRate]);
            Assert.All(
                new[]
                {
                    OriginalReportFields.RepairCostIncVat,
                    OriginalReportFields.RepairCostExVat,
                    OriginalReportFields.Labour,
                    OriginalReportFields.Parts,
                    OriginalReportFields.PaintAndMaterials,
                    OriginalReportFields.Specialist,
                    OriginalReportFields.Vat
                },
                path => Assert.DoesNotContain(path, figures.Keys));
            Assert.Null(ReadingOf(text).Outcome);
        }
    }

    /// <summary>Costs printed as £0.00 with no contract repair sum are shown as printed.</summary>
    [Theory]
    [InlineData("Contract Repair          £       8250.00", "")]
    [InlineData("8250.00", "0.00")]
    public void ZeroCostsWithNoContractRepairStayAsPrinted(string printed, string instead)
    {
        var figures = Figures(SPrintTotals.Replace(printed, instead, StringComparison.Ordinal));

        Assert.DoesNotContain(OriginalReportFields.ContractRepair, figures.Keys);
        Assert.Equal("0.00", figures[OriginalReportFields.RepairCostIncVat]);
        Assert.Equal("0.00", figures[OriginalReportFields.Parts]);
    }

    /// <summary>sPrint prints one number of days, so no longest duration is given.</summary>
    [Fact]
    public void ARepairDurationPrintedAsOneNumberGivesNoLongest()
    {
        var figures = Figures(SPrintTotals);

        Assert.Equal("10", figures[OriginalReportFields.MinimumRepairDays]);
        Assert.DoesNotContain(OriginalReportFields.MaximumRepairDays, figures.Keys);
    }

    [Fact]
    public void EachPrintedAdjustmentIsKeptInOrderWithItsLabel()
    {
        var adjustments = ReadingOf(MontgomeryTwoEqualAdjustments).Figures
            .Where(figure => figure.Path == OriginalReportFields.ValuationAdjustment)
            .ToArray();

        Assert.Collection(
            adjustments,
            first => Assert.Equal((0, "5560.00", "Urban edition adjustment"), (first.Position, first.Value, first.Label)),
            second => Assert.Equal((1, "5560.00", "Condition adjustment"), (second.Position, second.Value, second.Label)));
    }

    /// <summary>The four details are the reading's own, so no figure repeats one.</summary>
    [Fact]
    public void NoFigureRepeatsADetail()
    {
        foreach (var text in new[] { ConnexusHeader, MontgomeryCosts, LairdTotalLoss, SPrintTotals })
        {
            Assert.DoesNotContain(
                ReadingOf(text).Figures,
                figure => AssessmentVocabulary.Definitions.ContainsKey(figure.Path));
        }
    }

    private static Dictionary<string, string> Figures(string text) =>
        ReadingOf(text).Figures
            .Where(figure => figure.Path != OriginalReportFields.ValuationAdjustment)
            .ToDictionary(figure => figure.Path, figure => figure.Value);

    private static OriginalReportReading ReadingOf(string text)
    {
        var result = Read(text);
        Assert.NotNull(result.Candidate);
        return OriginalReportPrefillPolicy.Read(result, new string('a', 64));
    }

    private static OriginalReportReading Cells(string text)
    {
        var result = Read(text);
        Assert.NotNull(result.Candidate);
        return OriginalReportPrefillPolicy.Read(result.Candidate, new string('a', 64));
    }
}
