using Pegasus.Core.Documents;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

/// <summary>
/// A new Case's mailed attachment is an Instruction unless what it prints
/// says otherwise: an Audatex costing with no assessment number is an
/// External estimate, a photo sheet is Other, and each document that comes with
/// a vMobility repair has its own type. The texts are the retained text of the files a.PCH26168-p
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

    [Theory]
    [InlineData("engineer", null)]
    [InlineData("estimate", DocumentSemanticRole.ExternalEstimate)]
    [InlineData("authority", DocumentSemanticRole.Other)]
    [InlineData("invoice", DocumentSemanticRole.RepairInvoice)]
    [InlineData("fee-invoice", DocumentSemanticRole.Other)]
    [InlineData("photos", DocumentSemanticRole.Other)]
    public void EachVmgPackDocumentIsFiledWithItsOwnType(string kind, DocumentSemanticRole? expected)
    {
        var text = kind switch
        {
            "engineer" => VmgPack.EngineerReport,
            "estimate" => VmgPack.Estimate,
            "authority" => VmgPack.Authority,
            "invoice" => VmgPack.Invoice,
            "fee-invoice" => VmgPack.FeeInvoice,
            "photos" => VmgPack.PhotoReport,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        Assert.Equal(expected, IntakeAttachmentTypePolicy.FilingType(text));
    }

    /// <summary>One engineer's fee is charged as "Engineering Fee" on some invoices.</summary>
    [Fact]
    public void AVmgInvoiceForOneEngineeringFeeIsOther() =>
        Assert.Equal(
            DocumentSemanticRole.Other,
            IntakeAttachmentTypePolicy.FilingType(
                VmgPack.FeeInvoice.Replace("Engineering Fees", "Engineering Fee", StringComparison.Ordinal)));

    /// <summary>
    /// Each type needs all of its evidence: another sender's document, a title
    /// quoted in prose and an invoice that charges both or neither stay as they
    /// were.
    /// </summary>
    [Theory]
    [InlineData("estimate-without-gt-estimate")]
    [InlineData("estimate-title-in-prose")]
    [InlineData("another-senders-authority-note")]
    [InlineData("another-senders-invoice")]
    [InlineData("invoice-for-both")]
    [InlineData("invoice-for-neither")]
    public void ADocumentWithoutAllItsVmgEvidenceIsAnInstruction(string kind)
    {
        var text = kind switch
        {
            "estimate-without-gt-estimate" =>
                VmgPack.Estimate.Replace("GtEstimate Web", "Estimates", StringComparison.Ordinal),
            "estimate-title-in-prose" => "The Estimate Report w/o images is attached.\nGtEstimate Web",
            "another-senders-authority-note" =>
                VmgPack.Authority.Replace("VMG-", "ABC-", StringComparison.Ordinal),
            "another-senders-invoice" =>
                VmgPack.Invoice.Replace("vMobility Group Limited", "EXAMPLE REPAIRER LTD", StringComparison.Ordinal),
            "invoice-for-both" => VmgPack.Invoice + "\n" + VmgPack.FeeInvoice,
            "invoice-for-neither" => VmgPack.FeeInvoice.Replace("Engineering Fees", "Storage", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        Assert.Null(IntakeAttachmentTypePolicy.FilingType(text));
    }

    [Fact]
    public void AFileThatBindsTheVmgDocumentsTogetherTakesNoneOfTheirTypes()
    {
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(VmgPack.Estimate + "\n" + VmgPack.Authority));
        Assert.Null(IntakeAttachmentTypePolicy.FilingType(VmgPack.EngineerReport + "\n" + VmgPack.Estimate));
    }

    /// <summary>
    /// The Collection note is a scan intake keeps no text for: its file name
    /// says what it is, beside a document that prints a vMobility claim number.
    /// </summary>
    [Theory]
    [InlineData("Collection VMG-100001.pdf")]
    [InlineData("collection note (1).pdf")]
    public void AScannedCollectionNoteBesideTheVmgDocumentsIsOther(string fileName) =>
        Assert.Equal(
            DocumentSemanticRole.Other,
            IntakeAttachmentTypePolicy.ScannedFilingType(null, fileName, [null, VmgPack.Invoice, VmgPack.Authority]));

    [Fact]
    public void AnyOtherScanIsLeftToBeAnInstruction()
    {
        const string named = "Collection VMG-100001.pdf";

        // Another claim's note, no vMobility document, another name, and a page with text.
        Assert.Null(IntakeAttachmentTypePolicy.ScannedFilingType(null, "Collection VMG-100002.pdf", [VmgPack.Authority]));
        Assert.Null(IntakeAttachmentTypePolicy.ScannedFilingType(null, named, [null, AuditInstruction]));
        Assert.Null(IntakeAttachmentTypePolicy.ScannedFilingType(null, "Scan VMG-100001.pdf", [VmgPack.Authority]));
        Assert.Null(IntakeAttachmentTypePolicy.ScannedFilingType(null, "Collection instructions.pdf", [VmgPack.Authority]));
        Assert.Null(IntakeAttachmentTypePolicy.ScannedFilingType("Collection address", named, [VmgPack.Authority]));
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
