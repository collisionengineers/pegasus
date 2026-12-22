using System.Globalization;
using System.Text.RegularExpressions;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

/// <summary>
/// Reading a third-party engineer report as source evidence.
///
/// Two kinds of test live here. The bounded ones use inline excerpts of the
/// printed layout and run everywhere, so the rules are provable on any machine.
/// The corpus ones read the reference pack's own extracted text; the pack is
/// local and git-ignored, so they skip with a stated reason when absent rather
/// than passing silently.
///
/// The recorded classification of the 29 originals is NOT restated here. It
/// has one owner — ThirdPartyReportCorpusTests, which reads the real PDFs
/// through the production reader — and a second copy of a recorded fact is a
/// second thing to keep in step. What this project proves instead is what its
/// own text shape can prove and the other cannot: that the verdict and the
/// values do not depend on how the text engine spaced the columns.
///
/// Every excerpt below is written in the shape the PDF text engine actually
/// produces, and the padding-independence test proves the same rules read the
/// same values when a text engine collapses the column padding instead.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed partial class ThirdPartyReportExtractionTests
{
    private const string ConnexusHeader = """
        Mr D Roberton                                        Date:  09/03/2026
        29 Waterton Avenue
        Gravesend                                            Our Ref:  00077570/PK
        DA12 2PY                                             Your Ref: EHR97818

                       Engineer Repairable Report - Amended Report

        Dear Sirs,

        Client/Insured: Mr D Roberton

            Vehicle: RENAULT CLIO ICONIC TCE      Colour: WHITE       Speedo: 46954     Miles

           Reg No: LD71JHJ      Registered: Sep 2021    Type: 5 Door Hatchback

            Vin No: VF1RJA00667876340       MOT Exp:

          Damage: Light        Accidental Damage Front       Incident: 05/03/2026

             Vehicle Value: £9,267.00      Repair Cost: £6,143.90 inc VAT     Roadworthy: No

        Phil Kendrick AQP CAE AMIMI
        Connexus Vehicle Assessors
        """;

    /// <summary>
    /// The Exclusive EREHR header, in the same narrative shape Connexus prints
    /// and with the printed claim-reference role that is the only proved
    /// difference between the two Exclusive signatures. Its issuer block names
    /// Exclusive rather than Connexus, so exactly one signature matches it.
    /// </summary>
    private const string ExclusiveErehrHeader = """
        Mrs A Whitfield                                      Date:  11/03/2026
        14 Barnfield Road
        Leicester                                            Our Ref:  00081204/JT
        LE3 6PQ                                              Your Ref: EHR97818

                       REPAIRABLE REPORT

        Dear Sirs,

        Client/Insured: Mrs A Whitfield

            Vehicle: FORD FOCUS TITANIUM      Colour: BLUE       Speedo: 61230     Miles

           Reg No: LN19WKC      Registered: Mar 2019    Type: 5 Door Hatchback

            Vin No: WF05XXGCC5KY12345       MOT Exp:

          Damage: Moderate        Accidental Damage Rear       Incident: 07/03/2026

             Vehicle Value: £8,450.00      Repair Cost: £5,210.44 inc VAT     Roadworthy: Yes

        Jason Turner AQP AMIMI
        Exclusive Vehicle Assessors
        """;

    /// <summary>
    /// A Connexus total-loss report, the shape PCH audit originals print
    /// (report 00085915): the total-loss title carries its category, the
    /// repair schedule's "Repairable parts" and the salvage paragraph's
    /// "repairable salvage" never name the report's outcome, and the salvage
    /// paragraph states the category the title prints.
    /// </summary>
    private const string ConnexusTotalLossCatS = """
        Mr Robert Cull                                                                      Date: 03/12/2026
        Duck End Barn
        Duck End                                                                       Our Ref: 00085915/GC
        Dunmow                                                                        Your Ref: 588269 \ FUL11259SMT
        Essex


                                              Total Loss Report - Cat S
        Dear Sirs,
        Client/Insured: Mr Robert Cull

            Vehicle: BMW X6 XDRIVE40D M SPORT AUTO                 Colour: Black                              Speedo: 105000      Miles
           Reg No: F11RWC                Registered: Jun 2015          Type: 4 Door Coupe                      Trans: Automatic
            Vin No: WBAKV420100H15075                MOT Exp:

             Vehicle Value: £13,390.00              Repair Cost: £12,403.63 inc VAT         (92.63% of PAV)       Roadworthy: No

        REPAIR SCHEDULE
        New parts required:-Rear Bumper Cover
        Repairable parts:-Repair Outer Rear Panel, Repair Inner Rear Panel, Repair Lower Tailgate

        SALVAGE
        We are not aware of any outstanding recovery charge nor have we been advised that any storage charges are
        accruing. Under the current salvage categorisation matrix, within the scope of our inspection, we consider that
        this is Category S, (Structural damage) and can be sold as repairable salvage. We suggest that the sale of the
        salvage will realise in the order of £2,678.00.

        Greg Cook
        Connexus Vehicle Assessors
        """;

    /// <summary>
    /// The Connexus total-loss report whose history records an earlier
    /// Category S loss (report 00085991): the title and the salvage paragraph
    /// say Cat N, and neither the comments' "Previous total loss" nor the
    /// MIAFTR history's "Cat S" moves the reading.
    /// </summary>
    private const string ConnexusTotalLossCatN = """
        Mr Shisir Shaki                                                                         Date: 07/12/2026
        55 Greenslade Road
        Barking                                                                              Our Ref: 00085991/PK
        Essex                                                                                Your Ref: 588771 \ .


                                                  Total Loss Report - Cat N
        Dear Sirs,
        Client/Insured: Mr Shisir Shaki

            Vehicle: TOYOTA PRIUS T4 VVT-I CVT                         Colour: Black                               Speedo: 192000      Miles
           Reg No: DX65EOE                Registered: Nov 2016            Type: 5 Door Hatchback                    Trans: CVT
            Vin No: ZVW30-0417019                        MOT Exp:

             Vehicle Value: £3,158.00                   Repair Cost: £5,189.26 inc VAT          (164.32% of PAV)       Roadworthy: No

        ENGINEER'S COMMENTS
        Previous total loss I have deducted £789.60 off valuation

        VRM and VIN Category S Insurance Loss. Vehicle Structurally Damaged But Repairable-Insurer Decided Not to
        repair TOYOTA PRIUS T4 24/10/2025

        VEHICLE HISTORY CHECK
        An entry exists on the MIAFTR register with a loss dated on 24/10/2025. Cat S Structural Damage - Not Stolen -
        recorded on 24/10/2025.

        REPAIR SCHEDULE
        Repairable parts:-Repair R/R Side Panel

        SALVAGE
        We are not aware of any outstanding recovery charge nor have we been advised that any storage charges are
        accruing. Under the current salvage categorisation matrix this would be Category 'N' meaning there was no apparent
        structural damage evident within the scope of our inspection.

        Phil Kendrick AQP CAE AMIMI
        Connexus Vehicle Assessors
        """;

    /// <summary>
    /// The Exclusive total-loss report (ET588259): the letterhead prints
    /// "Exclusive Assessors" without "Vehicle", and the claim reference is
    /// not an EHR one, so the bodyshop signature claims it. Its vehicle block
    /// prints each cell as a label and value row, the shape a colonless
    /// Speedo prints.
    /// </summary>
    private const string ExclusiveTotalLossCatN = """
                                                       Exclusive Assessors
                                                       Floor 2, St George's House, 56 Peter Street, Manchester M2 3NQ

         Mrs Tasmin Fiddy                                                                                                    Date: 03/12/2026
          2 Flint Cottage, Watton Road                                                                                      Our Ref: EVA-1330
         Norwich                                                                                                             Your Ref: 588259


                                                        TOTAL LOSS REPORT - Cat N

        Dear Sirs,

        Client: Mrs Tasmin Fiddy

         Vehicle                      Volkswagen Touareg V6 R-Line TDI          Colour                         Black

         Reg No                       VW02TAZ                                   Speedo                         117,467 miles

         Registered                   Mar 2015                                  Type                           SUV

         Vin No                       WVGZZZ7PZFD006567                         Trans                          automatic

         Roadworthy                   No

                 Vehicle Value                              Repair Cost                          % of PAV              Roadworthy

                £10,834.00                            £8,666.93 inc VAT                            80%                      No

        SALVAGE
        We are not aware of any outstanding recovery charge nor have we been advised that any storage charges are accruing. Under the
        current salvage categorisation matrix this would be Category 'N' meaning there was no apparent structural damage evident within
        the scope of our inspection.

        Jeff Parr CAE AMIMI
        Exclusive Assessors
        """;

    /// <summary>
    /// A repairable report whose body cites an earlier total-loss report: the
    /// citation is mid-sentence, never a title line, so the anchored outcome
    /// rule keeps the report's own verdict and no salvage category is read
    /// from it.
    /// </summary>
    private const string EarlierTotalLossCitation = """

        We note that this vehicle was previously recorded as a total loss and was the subject of
        an earlier Total Loss Report dated 24/10/2025, a Category S salvage.
        """;

    /// <summary>
    /// The photo sheet that follows a Connexus report in the same pack
    /// (00085915): only image file names and the reference header, so it is
    /// image evidence, never the report.
    /// </summary>
    private const string ConnexusPhotoSheet = """
            Our Ref:   85915   Your Ref: 588269                     Page 1



        PDFImage001.jpg                           PDFImage002.jpg



        PDFImage003.jpg                           PDFImage004.jpg
        """;

    /// <summary>
    /// The Audatex estimate export under Connexus's own letterhead (the
    /// DX65EOE pack): it prints the estimate title and the Audatex system,
    /// and the estimate signature denies it by that letterhead, so no widened
    /// report title claims it either.
    /// </summary>
    private const string ConnexusAudatexEstimate = """
        CONNEXUS VEHICLE ASSESSORS                                                                    Tel: 0845 6777067
        780 MANDARIN COURT
        WARRINGTON
        CHESHIRE
        WA1 1GG
        engineer@connexus.co.uk
        Assessment Number: PK005843                                                  Bodyshop Full Estimate Report
        Version: connexus/2                                                                  Printed: 07/12/2026

        This estimate has been produced using the Audatex System
        """;

    /// <summary>
    /// The request letter itself (the LT63YFU pack): it names the Connexus
    /// audit and asks for the original engineer's report, and no report
    /// signature claims a letter.
    /// </summary>
    private const string ConnexusAuditRequest = """
        To:   Collision Engineers Ltd
        Date: 7th December 2026
        From: Sam Barnes

                       URGENT NEW INSTRUCTION (Connexus Audit Report)

        Claim Number:    588609
        Registration No: LT63YFU
        Vehicle Driveable:     No
        Hire Company:   Connexus Vehicle Solutions

                               IMPORTANT NOTES

        Audit Report needed – please find original engineers report
        """;

    /// <summary>
    /// A cover letter under the assessor's own letterhead that awaits the
    /// report: it prints the instruction heading and quotes the report's
    /// title in prose and once as a line of its own, and is still not the
    /// report.
    /// </summary>
    private const string ConnexusCoverLetter = """
        URGENT NEW INSTRUCTION (Connexus Audit Report)

        Claim Number:    588269
        Registration No: F11RWC

        We are instructed on this claim and we await the Total Loss Report
        from the original engineer. The documents we hold are:

        Total Loss Report - 588269

        Please proceed and revert by return.

        Greg Cook
        Connexus Vehicle Assessors
        """;

    /// <summary>
    /// The Connexus cost narrative, wrapped mid-sentence exactly as the reader
    /// wraps it. The initial and the agreed labour are both printed and must
    /// both survive as separate amount roles.
    /// </summary>
    private const string ConnexusCosts = """
        COST OF REPAIRS
        The repairers, Miles Better Vehicle Solutions Ltd, Unit 1, Woking, GU21 5SB (Tel.
        01483 757788), have compiled an estimate in the sum of £2,394.25 plus parts at list prices plus
        £834.65 for paint and materials plus £259.82 for specialist/sundry charges. Having calculated
        the time involved in this repair we consider this to be low and we have agreed an amended
        labour figure of £3,351.95. The labour charge
        is based on 35 hours at a rate of £95.77 per hour. We have also agreed that the cost of paint
        and materials will be
        limited to £859.05. The cost of the necessary replacement parts will be approximately
        £715.97, the specialist/sundry
        charges will be £192.95, the VAT liability on this repair will amount to some £1,023.98 giving
        a total repair cost of
        £6,143.90 including VAT subject to any undisclosed damage.
        """;

    private const string MontgomeryCosts = """
        MontgomeryAssessors
              Consulting Motor Engineers, locus reports, Claims investigation.
                                 David Montgomery

        REPAIR
        Our Reference No:    DA/425
        Your Reference No:   47592/1

        Vehicle Details
        Make       RANGE ROVER                  Registration      LP02LOU
        Model          115,477                     Type            5 DOOR SUV
        Odometer      115,977                     Tax Expiry       N/A

        Repair Cost Calculations

        Hours                   26.20
        Hourly rate               90.00
        Total Labour           1,582.20
        Parts                 12,987.21
        Paint/Materials         1,228.11
        Specialist               267.00
        Sub Total             16,064.52
        VAT                   3,212.90
        Total Reserve         19,277.42

        Valuation AUGUST 2026      Trade                              Retail
        Glasses                       14,223                        18,880
        Urban edition adjustment                                       11,120
        Valuation                                                    18,880

        VEHICLE VALUE £30,000.00
        """;

    /// <summary>The same report with its adjustment printed as two lines of one amount.</summary>
    private static readonly string MontgomeryTwoEqualAdjustments = MontgomeryCosts.Replace(
        "11,120", "5,560\nCondition adjustment    5,560", StringComparison.Ordinal);

    private const string LairdSupplement = """
            Our Reference     Your Reference                       Date

             26-                   AMA/46319/1                     14th Aug 2026
             1868851/2512558

         Supplementary Report

            Dear Sirs

             Re: Mr Lee Rowland
            Road Traffic Accident on 14/06/2026

             Further to our report regarding your client's , registration LX68HLA.

            The repairing garage, have contacted us as Parts prices have altered with repair time
             increasing after further damage was found.

              Labour:                          £4,064.06 (48.80 hours at £83.28 per hour)
               Parts:                             £2,707.84
               Paint/materials:                    £2,368.03
               Specialist:                         £751.46
               Subtotal:                           £9,891.39
              VAT:                               £1,978.28
               Total:                               £11,869.67

        Email: enquiries@laird-assessors.com   Web:  www.laird-assessors.com
        """;

    private const string SPrintTotals = """
                                                     EMAIL:   sprintassessors@btinternet.com
                                                                       Consulting Engineers
        1 CHERRYTREE CRESCENT, SALFORD PRIORS, WR11 8XF.            Automotive Claims Assessors

        Our Ref       :  17288                             Date of Report     :  18 August 2026
        Your Ref     : ND 47652 1                        Date Instructed    :  12 August 2026

        Insured            : MRS. J FURNELL

        Reg No           : YH70TKZ                 OSF             :
        Make                : SUZUKI                  NSF             :
        Model               : VITARA                 OSR            :
        Body                : HATCHBACK              NSR             :
        Body                : HEAVY

        Labour Rate        £  85.00
        Repair Time In Days  :   10

        Labour         £           0.00                    V.A.T @ 20 %          £           0.00
        Paint / Materials £           0.00                     Contract Repair          £       8250.00
        Parts          £           0.00                 Excess                 £
        Specialist       £           0.00                      Vehicle Market Value     £      11790.00

        Total Exc VAT   £           0.00
        Total Inc VAT £         0.00

        Comments / Repair Notes   :
        THE ABOVE VEHICLE HAS SUSTAINED HEAVY REAR IMPACT DAMAGE, NO ESTIMATES WERE RAISED.
        NOTING ORIGINAL LABOUR £3303, PARTS, £2652, MATERIALS £1554, SPEC £287.
        """;

    /// <summary>
    /// The same sPrint header with the ordinary totals table absent, and a
    /// contract repair printed beside it. A role that prints no total is not a
    /// role that prints a zero.
    /// </summary>
    private const string SPrintContractRepairWithoutTotals = """
                                                             EMAIL:   sprintassessors@btinternet.com
                                                                               Consulting Engineers
        1 CHERRYTREE CRESCENT, SALFORD PRIORS, WR11 8XF.            Automotive Claims Assessors

        Our Ref       :  17289                             Date of Report     :  19 August 2026

        Insured            : MRS. J FURNELL

        Reg No           : YH70TKZ

        Labour Rate        £  85.00
        Repair Time In Days  :   10

        Contract Repair          £       8250.00
        """;

    [Fact]
    public void AConnexusReportIsSelectedFromItsOwnPrintedSignature()
    {
        var result = Read(ConnexusHeader);

        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.Connexus, result.Selection.Family);
        Assert.Equal(ThirdPartyDocumentRole.EngineerReport, result.Selection.DocumentRole);
        Assert.Equal("Connexus Vehicle Assessors", result.Selection.Issuer.NormalizedValue);
        Assert.Equal(SourceCandidateDisposition.Usable, result.Selection.Issuer.Disposition);
    }

    [Fact]
    public void AConnexusTotalLossReportIsSelectedFromItsOwnPrintedTitle()
    {
        var result = Read(ConnexusTotalLossCatS);

        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.Connexus, result.Selection.Family);
        Assert.Equal(ThirdPartyDocumentRole.EngineerReport, result.Selection.DocumentRole);
        Assert.Equal("Connexus Vehicle Assessors", result.Selection.Issuer.NormalizedValue);
        Assert.Single(result.Selection.Matches);
    }

    [Fact]
    public void TheExclusiveLetterheadWithoutVehicleNamesItsOwnIssuer()
    {
        var result = Read(ExclusiveTotalLossCatN);

        // No EHR claim reference, so the bodyshop signature claims it alone.
        // The issuer row records the family's own name; the printed
        // letterhead, without "Vehicle", is its raw evidence.
        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.EvaBodyshop, result.Selection.Family);
        Assert.Equal(ThirdPartyDocumentRole.EngineerReport, result.Selection.DocumentRole);
        Assert.Equal("Exclusive Vehicle Assessors", result.Selection.Issuer.NormalizedValue);
        Assert.Equal("Exclusive Assessors", result.Selection.Issuer.RawValue);
        Assert.Single(result.Selection.Matches);
    }

    [Fact]
    public void TheErehrClaimReferenceKeepsItsOwnFamilyOnATotalLossTitle()
    {
        var result = Read(ExclusiveTotalLossCatN.Replace(
            "Your Ref: 588259", "Your Ref: EHR588259", StringComparison.Ordinal));

        Assert.Equal(ThirdPartyReportFamily.ExclusiveErehr, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
    }

    [Theory]
    [InlineData("Exclusive Vehicle Assessors")]
    [InlineData("Exclusive Assessors")]
    [InlineData("Exclusive VehicleAssessors")]
    [InlineData("ExclusiveVehicle Assessors")]
    public void TheExclusiveLetterheadSpacingIsLooseWithOrWithoutVehicle(string letterhead)
    {
        var result = Read(ExclusiveErehrHeader.Replace(
            "Exclusive Vehicle Assessors", letterhead, StringComparison.Ordinal));

        Assert.Equal(ThirdPartyReportFamily.ExclusiveErehr, result.Selection.Family);
    }

    /// <summary>
    /// The annotated heading shapes the instance's own documents print: each
    /// title with its dash-suffixed annotations is read whole, whatever
    /// letters the annotations carry, and the report keeps its verdict and
    /// its title's own salvage category.
    /// </summary>
    [Theory]
    [InlineData("Amended Report")]
    [InlineData("Supplementary Report")]
    [InlineData("Cat N")]
    [InlineData("Cat N - Supplementary Report")]
    [InlineData("Cat N - Amended Report")]
    [InlineData("Cat S - Amended Report")]
    public void EveryAnnotatedNarrativeHeadingTheInstancePrintsIsRead(string annotation)
    {
        var heading = annotation is "Amended Report"
            ? "REPAIRABLE REPORT - " + annotation
            : annotation is "Supplementary Report"
                ? "Engineer Repairable Report - " + annotation
                : "TOTAL LOSS REPORT - " + annotation;
        var text = ConnexusTotalLossCatS.Replace(
            "Total Loss Report - Cat S", heading, StringComparison.Ordinal);
        // The salvage paragraph's own category worded away, the title is the
        // category's only reader.
        var titleOnly = text.Replace(
            "this is Category S, (Structural damage) and can be sold as repairable salvage",
            "this is recorded in the report's title and can be sold as repairable salvage",
            StringComparison.Ordinal);

        var result = Read(text);

        Assert.Equal(ThirdPartyReportFamily.Connexus, result.Selection.Family);
        // A total-loss title carries its category; a repairable title names
        // its own outcome.
        Assert.Equal(
            annotation.StartsWith("Cat", StringComparison.Ordinal) ? "total_loss" : "repairable",
            Cells(text).Outcome);
        // The title's own category with its revision suffix; a repairable
        // title carries none.
        var expectedTitleCategory = annotation switch
        {
            "Cat N" or "Cat N - Supplementary Report" or "Cat N - Amended Report" => "N",
            "Cat S - Amended Report" => "S",
            _ => null
        };
        Assert.Equal(
            expectedTitleCategory,
            Value(Read(titleOnly), ThirdPartyReportFields.SalvageCategory, string.Empty));
    }

    [Fact]
    public void ATitleCategoryThatConflictsWithTheSalvageParagraphIsFlagged()
    {
        // The double-annotated title carries its own category; when the
        // salvage paragraph prints a different one, both stay on the record
        // as a conflict rather than one silently winning.
        var text = ConnexusTotalLossCatS.Replace(
            "Total Loss Report - Cat S",
            "TOTAL LOSS REPORT - Cat N - Supplementary Report",
            StringComparison.Ordinal);

        var rows = Read(text).Candidates
            .Where(row => row.Field == ThirdPartyReportFields.SalvageCategory)
            .ToArray();

        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal(SourceCandidateDisposition.Conflicting, row.Disposition));
        Assert.Collection(
            rows.Select(row => row.NormalizedValue).Order(),
            value => Assert.Equal("N", value),
            value => Assert.Equal("S", value));
    }

    [Fact]
    public void APhotoSheetThatFollowsTheReportIsNotOne()
    {
        var result = Read(ConnexusPhotoSheet);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NonReportDocumentRole, result.Selection.Reason);
        Assert.Equal(ThirdPartyDocumentRole.ImageEvidence, result.Selection.DocumentRole);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void AnAudatexEstimateUnderTheReportLetterheadIsNotAReport()
    {
        var result = Read(ConnexusAudatexEstimate);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NoDocumentSignature, result.Selection.Reason);
        Assert.Null(result.Candidate);
        Assert.False(ThirdPartyReportAnalysis.IsRecordable(result));
    }

    [Fact]
    public void TheRequestLetterItselfIsNotAReport()
    {
        var result = Read(ConnexusAuditRequest);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NoDocumentSignature, result.Selection.Reason);
        Assert.Null(result.Candidate);
        Assert.False(ThirdPartyReportAnalysis.IsRecordable(result));
    }

    [Fact]
    public void ACoverLetterAwaitingTheReportIsNotOne()
    {
        var result = Read(ConnexusCoverLetter);

        // The title is quoted in prose and once as a line of its own, but the
        // letter prints the instruction heading, and a document that only
        // quotes the report's title is not the report.
        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NoDocumentSignature, result.Selection.Reason);
        Assert.Null(result.Candidate);
        Assert.False(ThirdPartyReportAnalysis.IsRecordable(result));
    }

    [Fact]
    public void ATitleMentionedInProseIsNotAReportHeading()
    {
        var result = Read("""
            Please find the Engineer Repairable Report enclosed with this letter,
            and the Total Loss Report to follow.

            Connexus Vehicle Assessors
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NoDocumentSignature, result.Selection.Reason);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void AReportCarryingAppendedPhotographFileNamesStaysTheReport()
    {
        var result = Read(ExclusiveTotalLossCatN + """

            IMG_0001.jpg
            IMG_0002.jpg
            """);

        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.EvaBodyshop, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
        Assert.NotNull(result.Candidate);
    }

    [Fact]
    public void AReportWithAnEmbeddedFeeInvoiceStaysTheReport()
    {
        var result = Read(ExclusiveTotalLossCatN + """

            INVOICE
            Total Due £866.72
            """);

        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.EvaBodyshop, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
    }

    [Fact]
    public void ACompanionSheetThatMentionsTheReportInProseKeepsItsOwnRole()
    {
        // The photo sheet mentions the report it belongs to; only an actual
        // report heading suppresses the companion roles, so the sheet stays
        // image evidence.
        var result = Read("""
            IMG_0001.jpg
            IMG_0002.jpg
            Photos for the Total Loss Report
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NonReportDocumentRole, result.Selection.Reason);
        Assert.Equal(ThirdPartyDocumentRole.ImageEvidence, result.Selection.DocumentRole);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void AnInvoiceThatMentionsTheReportInProseKeepsItsOwnRole()
    {
        var result = Read("""
            INVOICE
            Total Due £125.00
            Fee for Total Loss Report
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NonReportDocumentRole, result.Selection.Reason);
        Assert.Equal(ThirdPartyDocumentRole.Invoice, result.Selection.DocumentRole);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void TheShortExclusiveLetterheadAloneStaysEligibleForCompanionRoles()
    {
        // A photo sheet under the short letterhead is not a report: the
        // letterhead without "Vehicle" names no issuer until a report heading
        // stands under it.
        var result = Read("""
            Exclusive Assessors
            IMG_0001.jpg
            IMG_0002.jpg
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartyDocumentRole.ImageEvidence, result.Selection.DocumentRole);
    }

    [Fact]
    public void AnInvoiceThatListsTheReportTitleAsALineKeepsItsOwnRole()
    {
        // The invoice lists the report as a line of its own, but no narrative
        // issuer stands behind the title: the suppression needs both, so the
        // invoice keeps its role.
        var result = Read("""
            INVOICE
            Description
            Total Loss Report
            Total Due £125.00
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NonReportDocumentRole, result.Selection.Reason);
        Assert.Equal(ThirdPartyDocumentRole.Invoice, result.Selection.DocumentRole);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void APhotoSheetCaptionedWithTheReportTitleKeepsItsOwnRole()
    {
        var result = Read("""
            Total Loss Report
            IMG_0001.jpg
            IMG_0002.jpg
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(ThirdPartyDocumentRole.ImageEvidence, result.Selection.DocumentRole);
        Assert.Null(result.Candidate);
    }

    [Fact]
    public void AReportThatQuotesTheInstructionWordsInProseStaysAReport()
    {
        var text = ConnexusTotalLossCatS + """

            We received an urgent new instruction from the principal on 02 December 2026 and
            attended the same day.
            """;
        var result = Read(text);

        // The denial is the printed instruction heading on a line of its own;
        // a report that quotes the words in prose keeps its family.
        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.Connexus, result.Selection.Family);
        Assert.Equal("total_loss", Cells(text).Outcome);
    }

    [Fact]
    public void ARepairableReportThatCitesAnEarlierTotalLossReportKeepsItsOwnTitle()
    {
        var result = Read(ConnexusHeader + EarlierTotalLossCitation);

        var outcome = Row(result, ThirdPartyReportFields.Outcome, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, outcome!.Disposition);
        Assert.Equal("Repairable", outcome.NormalizedValue);
        Assert.Equal(
            SourceCandidateDisposition.Missing,
            Row(result, ThirdPartyReportFields.SalvageCategory, string.Empty)!.Disposition);
    }

    [Fact]
    public void TheIssuerIsNeverTakenFromTheFileNameOrTheRetainedPrincipal()
    {
        // The same printed body under a file name and a source label that both
        // claim a different issuer. Nothing but the document decides.
        var result = ThirdPartyReportExtraction.Extract(
            Readable(ConnexusHeader, label: "uploaded MontgomeryRepairable1.pdf, page 1"),
            Context());

        Assert.Equal(ThirdPartyReportFamily.Connexus, result.Selection.Family);

        // And a document whose only Montgomery evidence is its file name is not
        // a report at all.
        var nameOnly = ThirdPartyReportExtraction.Extract(
            Readable(
                "Please find the enclosed paperwork for your attention.",
                label: "uploaded MontgomeryRepairable1.pdf, page 1"),
            Context());

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, nameOnly.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NoDocumentSignature, nameOnly.Selection.Reason);
        Assert.Null(nameOnly.Candidate);
    }

    [Fact]
    public void ASourceWithNoReadableTextIsNotGivenAFamilyOrARoleWithoutOcr()
    {
        var result = ThirdPartyReportExtraction.Extract(
            new(
                IntakeSourceReadStatus.Readable,
                [],
                [],
                [],
                RequiresOcr: true,
                OcrCandidates: [new("uploaded JohnRBell1.pdf", 2)]),
            Context());

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Equal(
            ThirdPartySelectionReason.TextUnavailableRequiresOcr,
            result.Selection.Reason);
        Assert.Null(result.Selection.Family);
        Assert.Null(result.Selection.DocumentRole);
        Assert.Null(result.Candidate);

        // The scan-only page is named, with its locator, so a person can check
        // that exact page. It is never reported as a read value.
        var page = Assert.Single(
            result.Candidates,
            row => row.Field == ThirdPartyReportFields.PageRequiresHumanVerification);
        Assert.Equal(2, page.Page);
        Assert.Equal(SourceCandidateDisposition.Missing, page.Disposition);
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.PageRequiresHumanVerification);

        // Every finding it raises names the source it is about. This document
        // matched no signature, so its issuer row carries no page and no label
        // at all; filing a finding against that row would persist a statement
        // about a document while naming no part of it (C05-R-10).
        var findings = result.Candidates
            .Where(row => row.Field.StartsWith(ThirdPartyReportFields.FindingPrefix, StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(findings);
        Assert.All(
            findings,
            row => Assert.False(
                string.IsNullOrWhiteSpace(row.SourceLabel),
                $"the {row.NormalizedValue} row names no source"));

        // And the production gate keeps it: a scan-only source is the one
        // unsignatured document that has something to say about itself, so
        // discarding it here would compute these page rows and throw them
        // away (C05-R-11).
        Assert.True(ThirdPartyReportAnalysis.IsRecordable(result));
    }

    /// <summary>
    /// The other half of the recording gate: a document that was read, matched
    /// no signature and states nothing about itself is left entirely alone.
    /// Writing an empty analysis for every unrelated attachment would bury the
    /// ones that matter.
    /// </summary>
    [Fact]
    public void AReadableDocumentThatIsNoReportAndSaysNothingAboutItselfIsNotRecorded()
    {
        var result = Read("Please find the enclosed paperwork for your attention.");

        Assert.Empty(result.Selection.Matches);
        Assert.Empty(result.Findings);
        Assert.False(ThirdPartyReportAnalysis.IsRecordable(result));
    }

    /// <summary>
    /// Two findings can legitimately state the same sentence about the same
    /// page of the same document — and a source row's identifier is derived,
    /// not generated, so without the finding's position in the raised order
    /// both would derive one identifier, collide inside the single write and
    /// lose every candidate for that source rather than the duplicate
    /// (C05-R-12). The derivation stays a pure function of its inputs: the same
    /// position reproduces the same identifier.
    /// </summary>
    [Fact]
    public void TwoFindingsThatStateTheSameSentenceDoNotShareAnIdentifier()
    {
        SourceFieldCandidate Finding(int ordinal) => ThirdPartySourceCandidates.Create(
            Context(),
            ThirdPartyReportFields.Finding(ThirdPartyFindingCodes.FieldConflict),
            ThirdPartyReportProfiles.ReportDocumentRole,
            rawValue: "'estimate.net' has 2 competing printed values; both are retained.",
            normalizedValue: ThirdPartyFindingCodes.FieldConflict,
            page: 2,
            sourceLabel: "uploaded report.pdf, page 2",
            policyVersion: ThirdPartyReportValidation.PolicyVersion,
            disposition: SourceCandidateDisposition.Conflicting,
            region: "finding",
            ordinal: ordinal);

        Assert.NotEqual(Finding(1).Id, Finding(2).Id);
        Assert.Equal(Finding(1).Id, Finding(1).Id);
    }

    [Fact]
    public void TwoMatchingSignaturesAreAmbiguousRatherThanFirstMatchWins()
    {
        var result = Read(ConnexusHeader + "\n" + LairdSupplement);

        Assert.Equal(ThirdPartySelectionOutcome.Ambiguous, result.Selection.Outcome);
        Assert.Equal(
            ThirdPartySelectionReason.MultipleDocumentSignatures,
            result.Selection.Reason);
        Assert.Null(result.Selection.Family);
        Assert.Equal(SourceCandidateDisposition.Ambiguous, result.Selection.Issuer.Disposition);
        Assert.True(result.Selection.Matches.Count > 1);
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.DocumentSignatureAmbiguous);
    }

    [Fact]
    public void TheInitialAndTheAgreedLabourAreBothKeptUnderTheirOwnRole()
    {
        var result = Read(ConnexusHeader + "\n" + ConnexusCosts);

        Assert.Equal("2394.25", Value(result, ThirdPartyReportFields.LabourAmount, "initial"));
        Assert.Equal("3351.95", Value(result, ThirdPartyReportFields.LabourAmount, "agreed"));
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.InitialAndAgreedDiffer);
    }

    [Fact]
    public void AConnexusNetIsDerivedAsAFindingAndNeverWrittenBackAsASourceValue()
    {
        var result = Read(ConnexusHeader + "\n" + ConnexusCosts);

        // The document prints no agreed net. The components total £5,119.92 and
        // that total plus the printed VAT is the printed gross — recorded as
        // two findings, with no invented net row.
        Assert.Null(Value(result, ThirdPartyReportFields.Net, "agreed"));
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.NetNotPrinted
                && finding.Message.Contains("5119.92", StringComparison.Ordinal));
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.NetVatGrossReconciles);
    }

    [Fact]
    public void TheHeaderDateIsTheReportDateAndALaterCommentDateDoesNotReplaceIt()
    {
        var result = Read(
            ConnexusHeader
            + "\n\nENGINEER'S COMMENTS\n\n24/03/2026 - More damage found on stripping.\n"
            + "08/04/2026 - Final costs\n");

        Assert.Equal("2026-03-09", Value(result, ThirdPartyReportFields.ReportDate, ""));
    }

    [Fact]
    public void TheCombinedVehicleDescriptionIsAmbiguousRatherThanSplitIntoAMakeAndAModel()
    {
        var result = Read(ConnexusHeader);

        var model = Row(result, ThirdPartyReportFields.Model, "");
        Assert.Equal("RENAULT CLIO ICONIC TCE", model!.NormalizedValue);
        Assert.Equal(SourceCandidateDisposition.Ambiguous, model.Disposition);

        // The narrative layout declares no separate make rule at all, so
        // there is not even an empty make row to mistake for one.
        Assert.Null(Row(result, ThirdPartyReportFields.Make, ""));
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.MakeAndModelNotSeparated);
    }

    [Fact]
    public void TheMontgomeryHoursTimesRateContradictionIsPreservedBesideTheFiguresThatReconcile()
    {
        var result = Read(MontgomeryCosts);

        Assert.Equal(ThirdPartyReportFamily.Montgomery, result.Selection.Family);
        Assert.Equal("26.20", Value(result, ThirdPartyReportFields.LabourHours, "assessed"));
        Assert.Equal("90.00", Value(result, ThirdPartyReportFields.LabourRate, "assessed"));
        Assert.Equal("1582.20", Value(result, ThirdPartyReportFields.LabourAmount, "assessed"));

        // 26.2 x £90 is £2,358, not the printed £1,582.20. The printed labour
        // is what the component total and the gross both reconcile with, so all
        // three findings stand together and no value is repaired.
        var mismatch = Assert.Single(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.LabourHoursRateMismatch);
        Assert.Contains("2358", mismatch.Message, StringComparison.Ordinal);
        Assert.Contains("1582.2", mismatch.Message, StringComparison.Ordinal);
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ComponentSumReconciles);
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.NetVatGrossReconciles);
    }

    /// <summary>
    /// A persisted row says which printed cell it was read from. Where the
    /// printed label names something other than the field — a trade value read
    /// from a "Glasses" guide row, a pre-accident value printed as "Valuation",
    /// a gross printed as "Total Reserve" — the label stays in the raw text, so
    /// the smallest useful layout locator survives persistence rather than only
    /// the number surviving it.
    /// </summary>
    [Fact]
    public void APrintedLabelThatNamesSomethingOtherThanTheFieldIsKeptInTheRawText()
    {
        var montgomery = Read(MontgomeryCosts);

        var trade = Row(montgomery, ThirdPartyReportFields.Trade, "")!;
        Assert.Equal("14223", trade.NormalizedValue);
        Assert.Contains("Glasses", trade.RawValue!, StringComparison.Ordinal);

        var retail = Row(montgomery, ThirdPartyReportFields.Retail, "")!;
        Assert.Equal("18880", retail.NormalizedValue);
        Assert.Contains("Glasses", retail.RawValue!, StringComparison.Ordinal);

        var value = Row(montgomery, ThirdPartyReportFields.PreAccidentValue, "")!;
        Assert.Equal("18880", value.NormalizedValue);
        Assert.Contains("Valuation", value.RawValue!, StringComparison.Ordinal);

        var gross = Row(montgomery, ThirdPartyReportFields.Gross, "assessed")!;
        Assert.Equal("19277.42", gross.NormalizedValue);
        Assert.Contains("Total Reserve", gross.RawValue!, StringComparison.Ordinal);

        // The supplement's subtotal and its total are two printed cells that
        // differ by one printed word, and each row now carries its own.
        var laird = Read(LairdSupplement);
        Assert.StartsWith(
            "Subtotal:",
            Row(laird, ThirdPartyReportFields.Net, "supplement")!.RawValue,
            StringComparison.Ordinal);
        Assert.StartsWith(
            "Total:",
            Row(laird, ThirdPartyReportFields.Gross, "supplement")!.RawValue,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheMontgomeryModelAndOdometerConflictStaysVisible()
    {
        var result = Read(MontgomeryCosts);

        Assert.Equal("115,477", Value(result, ThirdPartyReportFields.Model, ""));
        Assert.Equal("115977", Value(result, ThirdPartyReportFields.Mileage, ""));
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ModelOdometerConflict);
    }

    [Fact]
    public void APrintedAdjustmentKeepsItsOwnLabelAndStillReconcilesTheValuation()
    {
        var result = Read(MontgomeryCosts);

        var adjustment = Row(result, ThirdPartyReportFields.ValuationAdjustment, "");
        Assert.Equal("11120", adjustment!.NormalizedValue);

        // The printed label is neither mileage nor condition, so it is kept
        // verbatim rather than filed under a typed slot it does not belong to.
        Assert.Contains("Urban edition adjustment", adjustment.RawValue!, StringComparison.Ordinal);
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ValuationAdjustmentReconciles);
    }

    /// <summary>
    /// Two printed adjustments of one amount are two lines of the report, so
    /// both are kept and both count towards its valuation.
    /// </summary>
    [Fact]
    public void TwoPrintedAdjustmentsOfOneAmountAreBothKept()
    {
        var result = Read(MontgomeryTwoEqualAdjustments);

        var rows = result.Candidates
            .Where(row => row.Field == ThirdPartyReportFields.ValuationAdjustment)
            .ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal("5560", row.NormalizedValue));
        Assert.Equal(2, rows.Select(row => row.Id).Distinct().Count());
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ValuationAdjustmentReconciles);
    }

    [Fact]
    public void TheLairdSupplementaryHeadingControlsAndNoBaseFieldIsFilledIn()
    {
        var result = Read(LairdSupplement);

        Assert.Equal(ThirdPartyReportFamily.Laird, result.Selection.Family);
        Assert.Equal("Supplementary Report", Value(result, ThirdPartyReportFields.Revision, ""));
        Assert.Equal("4064.06", Value(result, ThirdPartyReportFields.LabourAmount, "supplement"));
        Assert.Equal("11869.67", Value(result, ThirdPartyReportFields.Gross, "supplement"));
        Assert.Equal("26-1868851/2512558", Value(result, ThirdPartyReportFields.ReportReference, "our-ref"));

        // The base report's own assessed figures are absent from a supplement
        // and stay absent: nothing is borrowed from another document.
        Assert.Null(Value(result, ThirdPartyReportFields.LabourAmount, "assessed"));
        Assert.Null(Value(result, ThirdPartyReportFields.Net, "assessed"));
        Assert.Null(result.Candidate!.Identity.BaseReportDocumentId);
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.SupplementWithoutProvedBase);
    }

    [Fact]
    public void TheLairdSubtotalIsNotAlsoReadAsTheTotal()
    {
        var result = Read(LairdSupplement);

        // "Subtotal:" ends in "total:". An unanchored total rule read it twice
        // and reported a conflict the document does not have.
        Assert.Equal("9891.39", Value(result, ThirdPartyReportFields.Net, "supplement"));
        Assert.Equal(
            SourceCandidateDisposition.Usable,
            Row(result, ThirdPartyReportFields.Gross, "supplement")!.Disposition);
    }

    [Fact]
    public void SPrintZeroTotalsAndTheContractRepairAreDifferentAmountRoles()
    {
        var result = Read(SPrintTotals);

        Assert.Equal(ThirdPartyReportFamily.SPrint, result.Selection.Family);
        Assert.Equal("0.00", Value(result, ThirdPartyReportFields.Net, "assessed"));
        Assert.Equal("8250.00", Value(result, ThirdPartyReportFields.Net, "contract-repair"));
        Assert.Equal("3303", Value(result, ThirdPartyReportFields.LabourAmount, "initial"));
        Assert.Equal("2652", Value(result, ThirdPartyReportFields.Parts, "initial"));

        // Neither figure is chosen: the zero total is reported as not being the
        // agreed repair cost, and both stay on the record.
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ZeroTotalsWithContractRepair);
    }

    [Fact]
    public void AnUnprintedTotalIsNotReadAsAPrintedZeroBesideAContractRepair()
    {
        var result = Read(SPrintContractRepairWithoutTotals);

        Assert.Equal(ThirdPartyReportFamily.SPrint, result.Selection.Family);
        Assert.Equal("8250.00", Value(result, ThirdPartyReportFields.Net, "contract-repair"));

        // This document prints no ordinary totals at all, so they are
        // unavailable rather than zero. "The ordinary repair totals are zero"
        // would be a statement about figures the document does not make.
        Assert.Null(Value(result, ThirdPartyReportFields.Net, "assessed"));
        Assert.Null(Value(result, ThirdPartyReportFields.Gross, "assessed"));
        Assert.Null(Value(result, ThirdPartyReportFields.LabourAmount, "assessed"));
        Assert.DoesNotContain(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ZeroTotalsWithContractRepair);

        // What the document does print is still reported: a contract repair
        // figure with no stated VAT basis.
        Assert.Contains(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.ContractRepairBasisNotPrinted);
    }

    [Fact]
    public void ALairdSupplementThatNamesAnAppendedImageIsStillOnlyALairdReport()
    {
        var result = Read(LairdSupplement + "\n  ClientVehicleDamageImage1jpg-V1.jpg\n");

        // The image-evidence signature denies the Laird domain and the
        // Supplementary heading, so an appended image filename cannot make a
        // report match two signatures, turn Ambiguous, and lose every value
        // the document actually prints.
        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.Laird, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
        Assert.Equal("9891.39", Value(result, ThirdPartyReportFields.Net, "supplement"));
        Assert.DoesNotContain(
            result.Findings,
            finding => finding.Code == ThirdPartyFindingCodes.DocumentSignatureAmbiguous);
    }

    [Fact]
    public void ANegativeDocumentIsRoutedToItsOwnRoleAndGetsNoReportVerdict()
    {
        var estimate = Read("""
            Full Estimate Report
            Audatex UK Limited
            Total Estimate      £4,120.55
            """);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, estimate.Selection.Outcome);
        Assert.Equal(ThirdPartySelectionReason.NonReportDocumentRole, estimate.Selection.Reason);
        Assert.Equal(ThirdPartyDocumentRole.Estimate, estimate.Selection.DocumentRole);
        Assert.Null(estimate.Selection.Family);
        Assert.Null(estimate.Candidate);

        // No outcome, repairability or amount is asserted for it at all.
        Assert.DoesNotContain(
            estimate.Candidates,
            row => row.Field == ThirdPartyReportFields.Outcome
                || row.Field == ThirdPartyReportFields.Repairability
                || row.Field == ThirdPartyReportFields.Gross);
    }

    [Fact]
    public void AnImageOnlyReportPageYieldsImageEvidenceAndNoVehicleOrCostFacts()
    {
        var images = Read("""
             Our Ref:  43317                    Your Ref:  47510/1              Page 1

            ClientVehicleDamageImage1jpg-V1.jpg           2_ClientVehicleDamageImage2jpg-V1.jpg
            """);

        Assert.Equal(ThirdPartyDocumentRole.ImageEvidence, images.Selection.DocumentRole);
        Assert.Equal(ThirdPartySelectionReason.NonReportDocumentRole, images.Selection.Reason);
        Assert.Null(images.Candidate);
    }

    /// <summary>
    /// The reading with nothing to point at: a source whose text could not be
    /// read, which declares that it needs OCR and yet names no scan-only page.
    /// The two production readers cannot produce it today
    /// (<c>MimeKitPdfPigOpenXmlIntakeSourceReader</c> derives the flag from the
    /// OCR pages it found, and the provider reader never sets it), so the
    /// guarantee that every persisted row names its source rested on a producer
    /// invariant no test stated — a hand-built read result, a future reader or a
    /// changed one would have broken it silently (C05-R-17).
    ///
    /// Here the document-level locator is the whole answer: there is no page,
    /// no signature evidence and no scan-only row to borrow a locator from, so
    /// the source's own name is what both the verdict and the finding it raises
    /// are filed under.
    /// </summary>
    [Fact]
    public void AReadingWithNoPageAtAllStillNamesTheSourceOnEveryRowItRecords()
    {
        var result = ThirdPartyReportExtraction.Extract(
            new IntakeSourceReadResult(
                IntakeSourceReadStatus.Readable,
                [],
                [],
                [],
                RequiresOcr: true),
            Context());

        Assert.Equal(
            ThirdPartySelectionReason.TextUnavailableRequiresOcr,
            result.Selection.Reason);
        Assert.Equal(
            ThirdPartyFindingCodes.SourceRequiresOcr,
            Assert.Single(result.Findings).Code);
        Assert.All(
            result.Candidates,
            row => Assert.Equal("uploaded report.pdf", row.SourceLabel));

        // And it is still recordable, so those rows are the ones that reach
        // storage rather than being computed and dropped at the gate.
        Assert.True(ThirdPartyReportAnalysis.IsRecordable(result));
    }

    [Fact]
    public void ReadingTheSameBytesTwiceProducesTheIdenticalRecord()
    {
        var first = Read(ConnexusHeader + "\n" + ConnexusCosts);
        var second = Read(ConnexusHeader + "\n" + ConnexusCosts);

        Assert.Equal(
            first.Candidates.Select(Describe),
            second.Candidates.Select(Describe));
        Assert.Equal(
            first.Findings.Select(finding => finding.Code + "|" + finding.Message),
            second.Findings.Select(finding => finding.Code + "|" + finding.Message));

        // The identity is derived from the source hash, field, role and
        // locator, so replay is stable rather than merely equal in content.
        Assert.Equal(
            first.Candidates.Select(row => row.Id),
            second.Candidates.Select(row => row.Id));
    }

    [Theory]
    [InlineData(nameof(ConnexusHeader))]
    [InlineData(nameof(ConnexusCosts))]
    [InlineData(nameof(ConnexusTotalLossCatS))]
    [InlineData(nameof(ConnexusTotalLossCatN))]
    [InlineData(nameof(ExclusiveTotalLossCatN))]
    [InlineData(nameof(MontgomeryCosts))]
    [InlineData(nameof(LairdSupplement))]
    [InlineData(nameof(LairdTotalLoss))]
    [InlineData(nameof(SPrintTotals))]
    public void TheSameValuesAreReadWhetherOrNotTheTextEngineKeepsTheColumnPadding(string excerpt)
    {
        var text = Excerpt(excerpt);
        var padded = Read(text);
        var collapsed = Read(Collapse(text));

        Assert.Equal(padded.Selection.Family, collapsed.Selection.Family);
        Assert.Equal(
            padded.Candidates.Select(Describe),
            collapsed.Candidates.Select(Describe));
    }

    /// <summary>
    /// The verdict for every one of the 29 originals is the same whether the
    /// text engine keeps a printed column's padding or collapses it to single
    /// spaces. That is the property this project can prove and the real-PDF
    /// corpus test cannot: it reads through one engine, and this reads the same
    /// text in both shapes.
    ///
    /// It also proves that no original matches two document signatures at once.
    /// An ambiguous verdict costs a report every candidate it prints, so it is
    /// a failure here rather than a shrug.
    /// </summary>
    [Trait("Category", "Corpus")]
    [ReferencePackFact]
    public void EveryCorpusOriginalClassifiesTheSameWhicheverWayTheTextIsSpaced()
    {
        var wrong = new List<string>();
        var count = 0;

        foreach (var (name, pages) in CorpusText())
        {
            count++;
            var padded = ThirdPartyReportExtraction.Extract(Readable(pages), Context());
            var collapsed = ThirdPartyReportExtraction.Extract(
                Readable([.. pages.Select(page => (page.Page, Collapse(page.Text)))]),
                Context());
            if (!string.Equals(
                    Classification(padded),
                    Classification(collapsed),
                    StringComparison.Ordinal))
            {
                wrong.Add(
                    $"{name}: padded {Classification(padded)}, "
                    + $"collapsed {Classification(collapsed)}");
            }

            if (padded.Selection.Outcome == ThirdPartySelectionOutcome.Ambiguous)
            {
                wrong.Add(
                    $"{name}: matched {padded.Selection.Matches.Count} document signatures at once");
            }
        }

        Assert.Equal(29, count);
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The verdict for one source, in the words the record uses.</summary>
    private static string Classification(ThirdPartyReportExtractionResult result) =>
        result.Selection switch
        {
            { Family: { } family } => family.ToString(),
            { Reason: ThirdPartySelectionReason.TextUnavailableRequiresOcr } =>
                nameof(ThirdPartySelectionReason.TextUnavailableRequiresOcr),
            { DocumentRole: { } role } => role.ToString(),
            var selection => selection.Reason.ToString()
        };

    /// <summary>
    /// The per-family reading, against the pack's own extracted text: for every
    /// original that resolves to a family with rules, the reader must produce a
    /// candidate and at least one usable field. A family that classified but
    /// read nothing is a regression the classification test cannot see.
    /// </summary>
    [Trait("Category", "Corpus")]
    [ReferencePackFact]
    public void EveryClassifiedCorpusReportReadsAtLeastOneUsableField()
    {
        var empty = new List<string>();
        foreach (var (name, pages) in CorpusText())
        {
            var result = ThirdPartyReportExtraction.Extract(Readable(pages), Context());
            if (result.Selection.Family is null)
            {
                continue;
            }

            var usable = result.Candidates.Count(row =>
                row.Disposition == SourceCandidateDisposition.Usable
                && row.Field != ThirdPartyReportFields.Issuer);
            if (usable == 0)
            {
                empty.Add(name);
            }
        }

        Assert.Empty(empty);
    }

    /// <summary>
    /// A recorded row locates its value as precisely as the row that was read.
    /// The bounded region — a printed label, a section body, a finding about
    /// the values — is carried in the locator envelope the recorded candidate
    /// already owns, so nothing is lost on the way to storage.
    /// </summary>
    [Fact]
    public void TheRecordedLocatorKeepsTheRegionTheValueWasReadFrom()
    {
        // The costs narrative plus one heading-delimited section, so both
        // regions a reading produces are present in the one document.
        var result = Read(
            Excerpt(nameof(ConnexusCosts))
            + "\n\nENGINEER'S COMMENTS\nThe vehicle was inspected at the repairing garage.\n");
        var read = result.Candidates.First(row =>
            row.Field == ThirdPartyReportFields.Registration);
        var recorded = Recorded(result).Single(row => row.Id == read.Id);

        Assert.Equal("label", read.Region);
        Assert.Equal("label", recorded.Locator?.Region);
        Assert.Equal(read.Page, recorded.Page);

        // A row that was read from a section body keeps that instead, and a
        // row with no region records the envelope it always did.
        Assert.Contains(
            Recorded(result),
            row => row.Locator?.Region == "section");
        Assert.Contains(
            Recorded(result),
            row => row.Locator is null);
    }

    /// <summary>The rows one reading records, in the shape storage keeps.</summary>
    private static IReadOnlyList<RetainedInstructionCandidate> Recorded(
        ThirdPartyReportExtractionResult result) =>
        ThirdPartyReportAnalysis.ToCandidates(result, "intake_source_reader", "1");

    private static ThirdPartyReportExtractionResult Read(string text) =>
        ThirdPartyReportExtraction.Extract(Readable(text), Context());

    private static IntakeSourceReadResult Readable(
        string text,
        string label = "uploaded report.pdf, page 1") =>
        new(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.PdfContent, label, text)],
            [],
            [],
            RequiresOcr: false);

    private static IntakeSourceReadResult Readable(List<(int Page, string Text)> pages) =>
        new(
            IntakeSourceReadStatus.Readable,
            [.. pages.Select(page => new IntakeContentFragment(
                IntakeEvidenceSource.PdfContent,
                $"uploaded report.pdf, page {page.Page}",
                page.Text))],
            [],
            [],
            RequiresOcr: pages.Count == 0);

    private static ThirdPartyReportSourceContext Context() =>
        new(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            new string('a', 64),
            Occurrence: 0,
            IntakeAssetId: Guid.Parse("22222222-2222-2222-2222-222222222222"),
            ReaderVersion: "1",
            SourceLabel: "uploaded report.pdf");

    private static SourceFieldCandidate? Row(
        ThirdPartyReportExtractionResult result,
        string field,
        string referenceRole) =>
        result.Candidates.FirstOrDefault(row =>
            row.Field == field
            && row.ReferenceRole == referenceRole);

    private static string? Value(
        ThirdPartyReportExtractionResult result,
        string field,
        string referenceRole)
    {
        var row = Row(result, field, referenceRole);
        return row?.Disposition == SourceCandidateDisposition.Missing ? null : row?.NormalizedValue;
    }

    private static string Describe(SourceFieldCandidate row) =>
        string.Join(
            '|',
            row.Field,
            row.PartyRole,
            row.ReferenceRole,
            row.RawValue,
            row.NormalizedValue,
            row.Unit,
            row.Currency,
            row.Page?.ToString(CultureInfo.InvariantCulture),
            row.Disposition.ToString());

    /// <summary>
    /// The harsher text shape: a PDF text engine that joins the words of a line
    /// with one space instead of preserving the column padding. Line breaks are
    /// kept, because every engine keeps those.
    /// </summary>
    private static string Collapse(string text) =>
        string.Join(
            '\n',
            text.Split('\n').Select(line => Runs().Replace(line, " ").TrimEnd()));

    private static string Excerpt(string name) => name switch
    {
        nameof(ConnexusHeader) => ConnexusHeader,
        nameof(ConnexusCosts) => ConnexusHeader + "\n" + ConnexusCosts,
        nameof(ConnexusTotalLossCatS) => ConnexusTotalLossCatS,
        nameof(ConnexusTotalLossCatN) => ConnexusTotalLossCatN,
        nameof(ExclusiveTotalLossCatN) => ExclusiveTotalLossCatN,
        nameof(MontgomeryCosts) => MontgomeryCosts,
        nameof(LairdSupplement) => LairdSupplement,
        nameof(LairdTotalLoss) => LairdTotalLoss,
        nameof(SPrintTotals) => SPrintTotals,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown excerpt.")
    };

    /// <summary>
    /// The pack's own extracted text per original, page by page. It reads the
    /// pack's recorded text paths — never the PDFs and never a copy of them.
    /// </summary>
    private static IEnumerable<(string Name, List<(int Page, string Text)> Pages)> CorpusText()
    {
        var root = ReferencePack.Root();
        var astra = Path.Combine(root, "astra_output");
        var inventory = Path.Combine(astra, "reports", "third-party-source-inventory.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(inventory));
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            var source = entry.GetProperty("source").GetString()!;
            var textPath = entry.GetProperty("text_path").GetString()!.Replace('\\', '/');
            var full = Path.Combine(astra, textPath);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"The pack records no extracted text at {textPath}.");
            }

            yield return (Path.GetFileName(source), SplitPages(File.ReadAllText(full)));
        }
    }

    private static List<(int Page, string Text)> SplitPages(string text)
    {
        var pages = new List<(int, string)>();
        var matches = PageMarker().Matches(text);
        for (var index = 0; index < matches.Count; index++)
        {
            var start = matches[index].Index + matches[index].Length;
            var end = index + 1 < matches.Count ? matches[index + 1].Index : text.Length;
            var body = text[start..end];
            if (!string.IsNullOrWhiteSpace(body))
            {
                pages.Add((
                    int.Parse(matches[index].Groups["n"].ValueSpan, provider: CultureInfo.InvariantCulture),
                    body));
            }
        }

        return pages;
    }

    [GeneratedRegex(@"[ \t]+", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Runs();

    [GeneratedRegex(@"=== PAGE (?<n>\d+) ===\r?\n", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PageMarker();
}
