using Pegasus.Core.Documents;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

/// <summary>
/// A new Case's mailed attachment is an Instruction unless what it prints
/// says otherwise: an Audatex costing with no assessment number is an
/// External estimate, a photo sheet is Other. The texts are the retained text of the files a.PCH26168-p
/// and its neighbours carried, cut to what the rule reads.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class IntakeAttachmentTypePolicyTests
{
    private const string ExclusiveAudatexInvoice = """
        Exclusive Repair Network
        St. George's House, 56 Peter Street
        Manchester, M2 3NQ
        Email Address:info@exclusive-assessors.co.uk
        Invoice
        Claim Reference: EHR110660 Created: 25/11/2026
        Audatex System Using Manufacturer Times INVOICE - PAGE 1 OF 3
        Vehicle reg : DF23NMA
        Calculation 25/11/2026
        Total Labour £1,401.62
        Grand Total Incl VAT £3,069.79
        Total Due £3,069.79
        LABOUR Time Basis 10 WU=1 HR.
        63 69 19 00 R + R REAR BUMPER COVER 9.0
        """;

    private const string GarageAudatexReport = """
        TEL: SYNTHETIC COACHWORKS 0151 000 0000 1 SYNTHETIC ROAD
        Assessment Number: JK012544 Bodyshop Full Report
        Version: VBR041NG/1 Printed: 17/11/2026
        Audatex System Using Manufacturer Times
        LABOUR Time Basis 10 WU=1 HR.
        """;

    private const string ExclusivePhotoSheet = """
        Our Ref: Page 1Your Ref: EHR110660
        PM000030-15.jpg PM000030-1.jpg
        PM000030-4.jpg PM000030-13.jpg
        Our Ref: Page 2Your Ref: EHR110660
        PM000030-12.jpg PM000030-7.jpg
        """;

    private const string LairdPhotoSheet = """
        Our Reference
        26-1989072/2648052
        Your Reference
        AKH/JMO/50435/1
        Date
        6th Nov 2026
        Vehicle Images
        Page 1 of 2
        Email: enquiries@laird-assessors.com
        Web: www.laird-assessors.com
        """;

    private const string LairdReportWithPhotographs = """
        F.A.O. The Court
        Dear Sirs
        In accordance with your written instructions asking us to provide an accident damage report
        Repairable Damage Assessment Report
        Vehicle Images
        Page 9 of 10
        Email: enquiries@laird-assessors.com
        """;

    private const string ExclusiveEngineerReport = """
        Date: 22/11/2026
        Our Ref: 00047771/DAVIDR
        Your Ref: EHR110660
        REPAIRABLE REPORT
        The repairers have compiled an estimate on the Audatex System.
        Exclusive Vehicle Assessors
        """;

    private const string AuditInstruction = """
        URGENT NEW INSTRUCTION (Connexus Audit Report)
        Claim Number: 584752
        Registration No: DF23NMA
        Audit Report needed – please find original engineers report
        """;

    [Fact]
    public void AnAudatexCostingWithNoAssessmentNumberIsAnExternalEstimate() =>
        Assert.Equal(
            DocumentSemanticRole.ExternalEstimate,
            IntakeAttachmentTypePolicy.FilingType(ExclusiveAudatexInvoice));

    [Fact]
    public void AnAudatexReportWithItsAssessmentNumberIsLeftForTheWorkersHeaderRule() =>
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(GarageAudatexReport));

    [Fact]
    public void APhotoSheetOfFileNamesIsOther() =>
        Assert.Equal(DocumentSemanticRole.Other, IntakeAttachmentTypePolicy.FilingType(ExclusivePhotoSheet));

    [Fact]
    public void ACompanionSheetThatMentionsTheReportInProseIsStillOther() =>
        Assert.Equal(
            DocumentSemanticRole.Other,
            IntakeAttachmentTypePolicy.FilingType("""
                IMG_0001.jpg
                IMG_0002.jpg
                Photos for the Total Loss Report
                """));

    [Fact]
    public void APhotoSheetCaptionedWithTheReportTitleIsStillOther() =>
        Assert.Equal(
            DocumentSemanticRole.Other,
            IntakeAttachmentTypePolicy.FilingType("""
                Total Loss Report
                IMG_0001.jpg
                IMG_0002.jpg
                """));

    [Fact]
    public void LairdsVehicleImagesSheetIsOther() =>
        Assert.Equal(DocumentSemanticRole.Other, IntakeAttachmentTypePolicy.FilingType(LairdPhotoSheet));

    [Fact]
    public void ALairdReportCarryingItsPhotographsIsNotAPhotoSheet() =>
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(LairdReportWithPhotographs));

    [Fact]
    public void AnEngineerReportNamingAudatexIsNotAnEstimate() =>
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(ExclusiveEngineerReport));

    /// <summary>
    /// Recognising Audaglass reports changes no filed type (operator ruling,
    /// D31): each shape is filed as before. A report that lists its
    /// photographs by file name, as a.PCH26057-p's "ENG REPORT 1-25.pdf" and
    /// the one carrying its totals block do, reads as a photo sheet and is
    /// Other; the report alone, total loss or not, is an Instruction.
    /// </summary>
    [Theory]
    [InlineData("report", null)]
    [InlineData("photographs", DocumentSemanticRole.Other)]
    [InlineData("total-loss", null)]
    [InlineData("totals", DocumentSemanticRole.Other)]
    public void AnAudaglassReportIsFiledAsBefore(string shape, DocumentSemanticRole? filed) =>
        Assert.Equal(filed, IntakeAttachmentTypePolicy.FilingType(ThirdPartyReportExtractionTests.AudaglassShape(shape)));

    /// <summary>
    /// On an Audit of an original engineer's report, a third-party report the
    /// catalogue recognises arrived as the report being audited: it is Other
    /// until recognition records it, never an Instruction (operator,
    /// 11 December 2026), Audaglass's included.
    /// </summary>
    [Theory]
    [InlineData("report")]
    [InlineData("photographs")]
    [InlineData("total-loss")]
    [InlineData("totals")]
    public void OnAnAuditAnAudaglassReportIsOther(string shape) =>
        Assert.Equal(
            DocumentSemanticRole.Other,
            IntakeAttachmentTypePolicy.AuditFilingType(ThirdPartyReportExtractionTests.AudaglassShape(shape)));

    [Fact]
    public void OnAnAuditARecognisedReportIsOtherNotAnInstruction() =>
        Assert.Equal(DocumentSemanticRole.Other, IntakeAttachmentTypePolicy.AuditFilingType(ExclusiveEngineerReport));

    /// <summary>What is not a recognised report is typed on an Audit as on any Case.</summary>
    [Fact]
    public void OnAnAuditEveryOtherAttachmentIsTypedAsOnAnyCase()
    {
        Assert.Equal(
            DocumentSemanticRole.ExternalEstimate,
            IntakeAttachmentTypePolicy.AuditFilingType(ExclusiveAudatexInvoice));
        Assert.Equal(DocumentSemanticRole.Other, IntakeAttachmentTypePolicy.AuditFilingType(ExclusivePhotoSheet));
        Assert.Null(IntakeAttachmentTypePolicy.AuditFilingType(AuditInstruction));
        Assert.Null(IntakeAttachmentTypePolicy.AuditFilingType(GarageAudatexReport));
        Assert.Null(IntakeAttachmentTypePolicy.AuditFilingType(null));
    }

    [Fact]
    public void TheSamePhotographListWithoutTheAudaglassReportIsOther() =>
        Assert.Equal(
            DocumentSemanticRole.Other,
            IntakeAttachmentTypePolicy.FilingType(
                "Images\nName\nDSC09795.JPG\nUploaded On\n27/10/2026 10:56"));

    [Fact]
    public void TheInstructionItselfHasNoOtherType() =>
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(AuditInstruction));

    [Fact]
    public void AnAttachmentWithNoTextHasNoOtherType()
    {
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(null));
        Assert.Null(IntakeAttachmentTypePolicy.FilingType("  "));
    }

    /// <summary>
    /// A video or an archive prints nothing that could give it a type, and is
    /// filed as Other, as a photo sheet is; any other unprinted type is left
    /// to be an Instruction.
    /// </summary>
    [Theory]
    [InlineData("video/mp4")]
    [InlineData("video/quicktime")]
    [InlineData("application/zip")]
    [InlineData("application/x-rar-compressed")]
    [InlineData("application/x-7z-compressed")]
    public void AVideoOrAnArchiveIsFiledAsOther(string mediaType) =>
        Assert.Equal(DocumentSemanticRole.Other, IntakeAttachmentTypePolicy.UnprintedFilingType(mediaType));

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/jpeg")]
    [InlineData("text/vcard")]
    [InlineData(null)]
    public void AnyOtherUnprintedTypeIsLeftToBeAnInstruction(string? mediaType) =>
        Assert.Null(IntakeAttachmentTypePolicy.UnprintedFilingType(mediaType));
}
