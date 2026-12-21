using Pegasus.Core.Cases;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Reports;

/// <summary>
/// v28 P21, P22 and P23: the addresses the delivery form offers, the
/// documents a delivery attaches, and how the attached report is named and
/// covered when the Case has sent a report before.
/// </summary>
public sealed class CaseReportDeliveryNamingTests
{
    private static readonly Guid GenerationId = Guid.NewGuid();

    private static readonly StaffMailAttachment ReportAttachment = new(
        Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), 120, "AssessmentReport.pdf", "application/pdf");

    private static readonly StaffMailAttachment FeeAttachment = new(
        Guid.NewGuid(), Guid.NewGuid(), new string('b', 64), 60, "CE_100_fee_note.pdf", "application/pdf");

    private static readonly StaffMailAttachment ImageAttachment = new(
        Guid.NewGuid(), Guid.NewGuid(), new string('c', 64), 90, "CE_100_images.pdf", "application/pdf");

    [Fact]
    public void TheFirstReportIsNamedForTheCase() =>
        Assert.Equal(
            "QDOS26001 PK12TMZ Repairable report",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", 0));

    /// <summary>A re-issue adds one dot for each report of this Case already sent.</summary>
    [Theory]
    [InlineData(1, "QDOS26001 PK12TMZ Total loss report.")]
    [InlineData(2, "QDOS26001 PK12TMZ Total loss report..")]
    public void EachReportAlreadySentAddsADot(int sentCount, string expected) =>
        Assert.Equal(
            expected,
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Total loss", sentCount));

    /// <summary>
    /// A reference that contains the registration (a one-off, its -p suffix, a
    /// repeat, an a. Audit) prints it once.
    /// </summary>
    [Theory]
    [InlineData("AB12CDE", "AB12CDE Repairable report")]
    [InlineData("ab12cde", "ab12cde Repairable report")]
    [InlineData("AB12CDE.2", "AB12CDE.2 Repairable report")]
    [InlineData("AB12CDE-p", "AB12CDE-p Repairable report")]
    [InlineData("a.AB12CDE", "a.AB12CDE Repairable report")]
    [InlineData("ap.AB12CDE", "ap.AB12CDE Repairable report")]
    public void AOneOffNamesItsReportWithTheRegistrationOnce(string reference, string expected) =>
        Assert.Equal(
            expected,
            CaseReportDeliveryNaming.ReportName(reference, "AB12CDE", "Repairable", 0));

    [Theory]
    [InlineData(0, "ap.PCH26012-p SL16UPK Total loss report")]
    [InlineData(1, "ap.PCH26012-p SL16UPK Total loss report.")]
    public void ASecondAuditReportCarriesItsApReferenceAndResendDots(int sentCount, string expected) =>
        Assert.Equal(
            expected,
            CaseReportDeliveryNaming.ReportName("ap.PCH26012-p", "SL16UPK", "Total loss", sentCount));

    [Fact]
    public void CombinedSendWithIdenticalCustomAuditNamesNumbersTheSecondAttachment()
    {
        var first = ReportAttachment with { FileName = "SL16UPK Audit.pdf" };
        var second = ReportAttachment with { FileName = "SL16UPK Audit.pdf" };

        var distinct = CaseReportDeliveryNaming.Distinct([first, second], _ => false);

        Assert.Collection(
            distinct,
            item => Assert.Equal("SL16UPK Audit.pdf", item.FileName),
            item => Assert.Equal("SL16UPK Audit (2).pdf", item.FileName));
    }

    [Fact]
    public void ACaseWithNoRegistrationOrOutcomeStillNamesItsReport() =>
        Assert.Equal(
            "QDOS26001 report",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "  ", null, 0));

    [Fact]
    public void ANegativeSentCountIsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", -1));

    /// <summary>
    /// The template's values come from the delivery's facts: the superseded
    /// report date has a value only when a report of this Case was sent
    /// before, so a template's "supersedes" line is left out on a first send
    /// and names the date on a re-issue.
    /// </summary>
    [Fact]
    public void TheSupersedesLineNamesTheEarlierReportOnlyOnAReIssue()
    {
        const string body = SupersedesBody;

        var first = EmailTemplates.Render(
            body, Facts(CaseReportSendHistory.None).Values());
        var reissue = EmailTemplates.Render(
            body, Facts(new(1, new DateOnly(2026, 8, 19))).Values());

        Assert.DoesNotContain("supersedes", first, StringComparison.Ordinal);
        Assert.Contains(
            "This report supersedes our report dated 19 August 2026.",
            reissue,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A send recorded without the report date it superseded names no date
    /// nobody holds, so the line is left out.
    /// </summary>
    [Fact]
    public void ASendWithNoRecordedReportDateLeavesTheSupersedesLineOut()
    {
        var values = Facts(new(2, null)).Values();

        Assert.Null(values[EmailTemplates.SupersededReportDate]);
        Assert.DoesNotContain(
            "supersedes",
            EmailTemplates.Render(SupersedesBody, values),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheCoveringMessageIsFrozenAsStaffReviewedItWithPlainLineEndings()
    {
        Assert.Equal("One\nTwo", CaseReportDeliveryPolicy.CoveringMessage("One\r\nTwo\r\n  "));

        var longest = new string('a', EmailTemplates.MaximumBodyLength);
        Assert.Equal(longest, CaseReportDeliveryPolicy.CoveringMessage(longest));
    }

    [Fact]
    public void ABlankOrTooLongCoveringMessageIsRefused()
    {
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryPolicy.CoveringMessage(null));
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryPolicy.CoveringMessage(" \r\n "));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaseReportDeliveryPolicy.CoveringMessage(
            new string('a', EmailTemplates.MaximumBodyLength + 1)));
    }

    [Fact]
    public void TheReportIsRenamedAndTheCompanionsKeepTheirCustodyNamesUnlessStaffNameThem()
    {
        var named = CaseReportDeliveryNaming.Named(
            [ReportAttachment, FeeAttachment, ImageAttachment],
            "QDOS26001 PK12TMZ Repairable report");

        Assert.Equal("QDOS26001 PK12TMZ Repairable report.pdf", named[0].FileName);
        Assert.Equal(FeeAttachment, named[1]);
        Assert.Equal(ImageAttachment, named[2]);
        // The bytes a rename travels with are the same bytes.
        Assert.Equal(ReportAttachment.Sha256, named[0].Sha256);
        Assert.Equal(ReportAttachment.VersionId, named[0].VersionId);
    }

    /// <summary>
    /// Operator, 4 November 2026 (v48 item E): staff may name each of the
    /// generation's documents for the send; a kind not named keeps its policy
    /// name, and a filed estimate past the documents keeps its filed name.
    /// </summary>
    [Fact]
    public void StaffNamesReachTheDocumentsTheyNameAndAFiledEstimateKeepsItsName()
    {
        var estimate = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), new string('d', 64), 40, "Audatex 123.pdf", "application/pdf");
        var named = CaseReportDeliveryNaming.Named(
            [ReportAttachment, FeeAttachment, ImageAttachment, estimate],
            "QDOS26001 PK12TMZ Repairable report",
            [CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.FeeNote, CaseReportArtifactKind.ImagePack],
            new Dictionary<CaseReportArtifactKind, string>
            {
                [CaseReportArtifactKind.AssessmentReport] = " Our report.pdf ",
                [CaseReportArtifactKind.ImagePack] = "Photos.pdf",
                [CaseReportArtifactKind.RepairSpecification] = "Not attached.pdf",
            });

        Assert.Equal(
            ["Our report.pdf", FeeAttachment.FileName, "Photos.pdf", "Audatex 123.pdf"],
            named.Select(attachment => attachment.FileName).ToArray());
        Assert.Equal(ImageAttachment with { FileName = "Photos.pdf" }, named[2]);
        Assert.Equal(estimate, named[3]);
    }

    [Theory]
    [InlineData("report")]
    [InlineData(".pdf")]
    [InlineData("  .pdf")]
    [InlineData("report.PDF")]
    public void AStaffNameMustEndInPdfWithSomethingBeforeIt(string name)
    {
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryNaming.StaffName(name));
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryNaming.Named(
            [ReportAttachment], "QDOS26001 PK12TMZ Repairable report",
            [CaseReportArtifactKind.AssessmentReport],
            new Dictionary<CaseReportArtifactKind, string> { [CaseReportArtifactKind.AssessmentReport] = name }));
    }

    /// <summary>
    /// Operator, 4 November 2026 (v48 item C): the subject staff edited is
    /// sent, trimmed; left blank, the derived one. A line break becomes a
    /// space, and only a subject staff changed is held to 500 characters: the
    /// derived subject, blank or as prefilled, goes however long.
    /// </summary>
    [Fact]
    public void TheSubjectIsStaffsWhenGivenElseTheDerivedOneAndAChangedOneIsBounded()
    {
        Assert.Equal("Re: Claim", CaseReportDeliveryPolicy.Subject(null, "Re: Claim"));
        Assert.Equal("Re: Claim", CaseReportDeliveryPolicy.Subject("  ", "Re: Claim"));
        Assert.Equal("Our report", CaseReportDeliveryPolicy.Subject(" Our report \r\n", "Re: Claim"));
        Assert.Equal("Our report for you", CaseReportDeliveryPolicy.Subject("Our report\r\n\tfor you", "Re: Claim"));
        Assert.Equal(500, CaseReportDeliveryPolicy.MaximumSubjectLength);
        var longest = new string('s', CaseReportDeliveryPolicy.MaximumSubjectLength);
        Assert.Equal(longest, CaseReportDeliveryPolicy.Subject(longest, "Re: Claim"));
        var refused = Assert.Throws<InvalidOperationException>(
            () => CaseReportDeliveryPolicy.Subject(longest + "s", "Re: Claim"));
        Assert.Equal("A subject cannot exceed 500 characters.", refused.Message);

        var derived = "Re: " + new string('d', 600);
        Assert.Equal(derived, CaseReportDeliveryPolicy.Subject(null, derived));
        Assert.Equal(derived, CaseReportDeliveryPolicy.Subject(derived, derived));
        Assert.Equal(derived, CaseReportDeliveryPolicy.Subject(" " + derived + " ", derived));
        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Subject(derived + "x", derived));
        Assert.Equal("Re: Claim one", CaseReportDeliveryPolicy.Subject(null, "Re: Claim\r\none"));
    }

    /// <summary>
    /// Operator, 10 November 2026: a staff name keeps to custody's
    /// rule: a character no file name can hold becomes <c>_</c>, and the
    /// whole name, .pdf included, is at most 120 characters.
    /// </summary>
    [Fact]
    public void AStaffNameIsMadeFileSafeAndBoundedAsCustodyNamesAre()
    {
        Assert.Equal("a_b_c_d_e_.pdf", CaseReportDeliveryNaming.StaffName("a/b\\c:d\re\n.pdf"));
        Assert.Equal("Our _report_.pdf", CaseReportDeliveryNaming.StaffName(" Our \"report?.pdf "));
        var longest = new string('n', CaseReportDeliveryNaming.MaximumFileNameLength - 4) + ".pdf";
        Assert.Equal(longest, CaseReportDeliveryNaming.StaffName(longest));
        var refused = Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryNaming.StaffName("n" + longest));
        Assert.Equal("A file name cannot exceed 120 characters.", refused.Message);
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryNaming.StaffName("  "));
    }

    /// <summary>
    /// Operator, 10 November 2026: no two attachments of one send share
    /// a name, case ignored. A later document is numbered before its .pdf;
    /// a filed estimate keeps the name it was filed under, so the
    /// document carrying its name is numbered instead; a number that would
    /// take a name past 120 characters shortens the stem.
    /// </summary>
    [Fact]
    public void ALaterDocumentWhoseNameIsTakenIsNumbered()
    {
        var estimate = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), new string('d', 64), 40, "Report.pdf", "application/pdf");
        var distinct = CaseReportDeliveryNaming.Distinct(
            [
                ReportAttachment with { FileName = "Report.pdf" },
                FeeAttachment with { FileName = "report.PDF" },
                estimate,
                ImageAttachment with { FileName = "Report (2).pdf" },
            ],
            index => index == 2);

        Assert.Equal(
            ["Report (2).pdf", "report (3).PDF", "Report.pdf", "Report (2) (2).pdf"],
            distinct.Select(attachment => attachment.FileName).ToArray());
        Assert.Equal(estimate, distinct[2]);
        Assert.Equal(FeeAttachment.Sha256, distinct[1].Sha256);

        var longest = new string('n', CaseReportDeliveryNaming.MaximumFileNameLength - 4) + ".pdf";
        var bounded = CaseReportDeliveryNaming.Distinct(
            [ReportAttachment with { FileName = longest }, FeeAttachment with { FileName = longest }],
            _ => false);
        Assert.Equal(longest, bounded[0].FileName);
        Assert.Equal(CaseReportDeliveryNaming.MaximumFileNameLength, bounded[1].FileName.Length);
        Assert.EndsWith("n (2).pdf", bounded[1].FileName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Operator, 18 November 2026: a Case file staff rename
    /// for a send keeps its own extension, under custody's rule; a
    /// blank name leaves its filed name; a file filed with no extension is
    /// renamed whole; and a numbered one keeps its extension.
    /// </summary>
    [Fact]
    public void ACaseFileRenamedKeepsItsOwnExtension()
    {
        var photo = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(), new string('d', 64), 40, "IMG_0001.jpg", "image/jpeg");

        Assert.Equal(photo, CaseReportDeliveryNaming.CaseFileNamed(photo, null));
        Assert.Equal(photo, CaseReportDeliveryNaming.CaseFileNamed(photo, "  "));
        Assert.Equal(
            photo with { FileName = "Garage estimate_.jpg" },
            CaseReportDeliveryNaming.CaseFileNamed(photo, " Garage estimate?.jpg "));
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryNaming.CaseFileNamed(photo, "Garage estimate.pdf"));
        Assert.Throws<ArgumentException>(() => CaseReportDeliveryNaming.CaseFileNamed(photo, " .jpg"));
        var longest = new string('n', CaseReportDeliveryNaming.MaximumFileNameLength - 4) + ".jpg";
        Assert.Equal(longest, CaseReportDeliveryNaming.CaseFileNamed(photo, longest).FileName);
        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryNaming.CaseFileNamed(photo, "n" + longest));
        Assert.Equal(
            "Garage estimate",
            CaseReportDeliveryNaming.CaseFileNamed(photo with { FileName = "estimate" }, "Garage estimate").FileName);

        var numbered = CaseReportDeliveryNaming.Distinct(
            [photo with { FileName = "Estimate.jpg" }, photo with { VersionId = Guid.NewGuid(), FileName = "estimate.JPG" }],
            _ => false);
        Assert.Equal(["Estimate.jpg", "estimate (2).JPG"], numbered.Select(attachment => attachment.FileName).ToArray());
    }

    [Fact]
    public void TheAddressBookOffersTheCasesOwnAddressesAndThePrincipals()
    {
        var book = CaseReportDeliveryPolicy.AddressBook(Suggestions(
            PrincipalReportSendingRules.Default with
            {
                EveryCase =
                [
                    new(ReportSendingActionKind.SendTo, ["claims@principal.example"]),
                    new(ReportSendingActionKind.Cc, ["claims@principal.example", "reports@principal.example", "Copy@Insurer.example"])
                ]
            },
            originalInstructionSender: "handler@insurer.example",
            instructionCc: ["copy@insurer.example"]));

        Assert.Equal(
            ["handler@insurer.example", "copy@insurer.example", "claims@principal.example", "reports@principal.example"],
            book.Select(candidate => candidate.Address));
        Assert.Equal(
            ["This case", "This case", "Principal", "Principal"],
            book.Select(candidate => candidate.Source));
    }

    /// <summary>
    /// A Case opened from an uploaded e-mail holds no mailbox instruction,
    /// and its original sender is still offered.
    /// </summary>
    [Fact]
    public void TheAddressBookOffersTheUploadedInstructionsSender()
    {
        var book = CaseReportDeliveryPolicy.AddressBook(
            Suggestions(PrincipalReportSendingRules.Default, originalInstructionSender: null)
                with { OriginalSender = "uploaded@insurer.example" });

        var candidate = Assert.Single(book);
        Assert.Equal("uploaded@insurer.example", candidate.Address);
        Assert.Equal("This case", candidate.Source);
    }

    [Fact]
    public void ADeliveryAttachesTheDocumentsItChose()
    {
        var attachments = CaseReportDeliveryPolicy.Attachments(
            GenerationId,
            [
                Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment),
                Artifact(CaseReportArtifactKind.FeeNote, FeeAttachment),
                Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment),
            ],
            [CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.ImagePack]);

        Assert.Equal([ReportAttachment, ImageAttachment], attachments);
    }

    [Fact]
    public void CompanionSelectionAlwaysIncludesTheAssessmentReport()
    {
        var artifacts = new[]
        {
            Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment),
            Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment),
        };

        Assert.Equal(
            [ReportAttachment, ImageAttachment],
            CaseReportDeliveryPolicy.Attachments(
                GenerationId, artifacts, [CaseReportArtifactKind.ImagePack]));

        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Attachments(
            GenerationId,
            [Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment)],
            [CaseReportArtifactKind.ImagePack]));
        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Attachments(
            GenerationId,
            [Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment),
             Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment)],
            [CaseReportArtifactKind.ImagePack]));
        // A report recorded on its way to Box goes as the stored one does; one
        // never drawn, or recorded without its hash, refuses the delivery.
        Assert.Equal(
            [ReportAttachment, ImageAttachment],
            CaseReportDeliveryPolicy.Attachments(
                GenerationId,
                [Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment,
                    CaseReportArtifactStatus.Pending),
                 Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment)],
                [CaseReportArtifactKind.ImagePack]));
        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Attachments(
            GenerationId,
            [NotDrawn(CaseReportArtifactKind.AssessmentReport),
             Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment)],
            [CaseReportArtifactKind.ImagePack]));
        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Attachments(
            GenerationId,
            [Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment,
                CaseReportArtifactStatus.Pending) with { Sha256 = null },
             Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment)],
            [CaseReportArtifactKind.ImagePack]));
    }

    /// <summary>
    /// A companion recorded on its way to Box goes with a delivery that chose
    /// it, as a stored one does. One that cannot be delivered (never drawn, or
    /// recorded without its hash) never blocks a delivery that did not ask for
    /// it, and never silently drops out of one that did.
    /// </summary>
    [Fact]
    public void AnUndeliverableCompanionOnlyBlocksTheDeliveryThatChoseIt()
    {
        Assert.Equal(
            [ReportAttachment, ImageAttachment],
            CaseReportDeliveryPolicy.Attachments(
                GenerationId,
                [Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment),
                 Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment, CaseReportArtifactStatus.Pending)],
                [CaseReportArtifactKind.ImagePack]));

        foreach (var companion in new[]
        {
            NotDrawn(CaseReportArtifactKind.ImagePack),
            Artifact(CaseReportArtifactKind.ImagePack, ImageAttachment, CaseReportArtifactStatus.Pending) with { Sha256 = null },
        })
        {
            IReadOnlyList<CaseReportArtifactRecord> artifacts =
            [
                Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment),
                companion,
            ];

            Assert.Equal(
                [ReportAttachment],
                CaseReportDeliveryPolicy.Attachments(
                    GenerationId, artifacts, [CaseReportArtifactKind.AssessmentReport]));
            Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Attachments(
                GenerationId, artifacts, [CaseReportArtifactKind.ImagePack]));
        }
    }

    [Fact]
    public void ADeliveryCannotAttachADocumentTheGenerationDoesNotHold() =>
        Assert.Throws<InvalidOperationException>(() => CaseReportDeliveryPolicy.Attachments(
            GenerationId,
            [Artifact(CaseReportArtifactKind.AssessmentReport, ReportAttachment)],
            [CaseReportArtifactKind.AssessmentReport, CaseReportArtifactKind.RepairSpecification]));

    private static readonly PrincipalReportNames PchNames = new(
        "{REG} Initial", "{REG} Supplementary", "{REG}_{CASE REF}_AUDIT", null);

    /// <summary>
    /// The Principal's names: the Inspection report's and the Audit
    /// report's, each its First on a first send and its Re-send on every later
    /// one; a Re-send left empty is the standard name, dots included.
    /// </summary>
    [Fact]
    public void APrincipalsNamesNameEachReportForItsSends()
    {
        Assert.Equal(
            "PK12TMZ Initial",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", 0, PchNames.For(ReportNameGroup.InspectionOnly, resend: false)));
        // A re-send carries its own name, not the dots of the standard name.
        Assert.Equal(
            "PK12TMZ Supplementary",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", 3, PchNames.For(ReportNameGroup.InspectionOnly, resend: true)));
        // The operator's example: a QDOS Audit named {REG}_{CASE REF}_AUDIT.
        Assert.Equal(
            "AB12CDE_a.QDOS26101-p_AUDIT",
            CaseReportDeliveryNaming.ReportName("a.QDOS26101-p", "AB12CDE", "Total loss", 0, PchNames.For(ReportNameGroup.AuditOnly, resend: false)));
        Assert.Equal(
            "a.QDOS26101-p AB12CDE Total loss report.",
            CaseReportDeliveryNaming.ReportName("a.QDOS26101-p", "AB12CDE", "Total loss", 1, PchNames.For(ReportNameGroup.AuditOnly, resend: true)));
    }

    /// <summary>Each of the six Case-type and work groups keeps its own First send and Re-send patterns and never borrows another row's (#2630).</summary>
    [Theory]
    [InlineData(CaseType.Inspection, CaseWorkKind.Primary, false, 0, "PK12TMZ InspectionOnly")]
    [InlineData(CaseType.Inspection, CaseWorkKind.Primary, false, 1, "PK12TMZ InspectionOnly.")]
    [InlineData(CaseType.Audit, CaseWorkKind.Primary, false, 0, "PK12TMZ_QDOS26001_AUDIT_ONLY")]
    [InlineData(CaseType.Audit, CaseWorkKind.Primary, false, 1, "PK12TMZ_QDOS26001_AUDIT_ONLY.")]
    [InlineData(CaseType.Inspection, CaseWorkKind.Primary, true, 0, "PK12TMZ_IA_INSPECTION")]
    [InlineData(CaseType.Inspection, CaseWorkKind.Primary, true, 1, "PK12TMZ_IA_INSPECTION.")]
    [InlineData(CaseType.Inspection, CaseWorkKind.Audit, true, 0, "PK12TMZ_QDOS26001_IA_AUDIT")]
    [InlineData(CaseType.Inspection, CaseWorkKind.Audit, true, 2, "PK12TMZ_QDOS26001_IA_AUDIT.")]
    [InlineData(CaseType.Audit, CaseWorkKind.Primary, true, 0, "PK12TMZ_QDOS26001_PAIRED_AUDIT")]
    [InlineData(CaseType.Audit, CaseWorkKind.Primary, true, 1, "PK12TMZ_QDOS26001_PAIRED_AUDIT.")]
    [InlineData(CaseType.Audit, CaseWorkKind.Audit, true, 0, "PK12TMZ_QDOS26001_SECOND")]
    [InlineData(CaseType.Audit, CaseWorkKind.Audit, true, 1, "PK12TMZ_QDOS26001_SECOND.")]
    public void EachWorksReportTakesItsOwnName(
        CaseType caseType, CaseWorkKind workKind, bool hasAuditWork, int sentCount, string expected)
    {
        var six = new PrincipalReportNames(
            "{REG} InspectionOnly", "{REG} InspectionOnly.",
            "{REG}_{CASE REF}_AUDIT_ONLY", "{REG}_{CASE REF}_AUDIT_ONLY.",
            "{REG}_{CASE REF}_INITIAL",
            "{REG}_{CASE REF}_SECOND", "{REG}_{CASE REF}_SECOND.",
            "{REG}_IA_INSPECTION", "{REG}_IA_INSPECTION.",
            "{REG}_{CASE REF}_IA_AUDIT", "{REG}_{CASE REF}_IA_AUDIT.",
            "{REG}_{CASE REF}_PAIRED_AUDIT", "{REG}_{CASE REF}_PAIRED_AUDIT.");

        Assert.Equal(
            expected,
            CaseReportDeliveryNaming.ReportName(
                "QDOS26001", "PK12TMZ", "Repairable", sentCount,
                six.For(caseType, workKind, sentCount, hasAuditWork: hasAuditWork)));
    }

    /// <summary>
    /// Blank patterns on rows 3–5 take the standard name rather than borrowing
    /// from Inspection only or Audit only (#2630).
    /// </summary>
    [Fact]
    public void PairedAndInspectionAndAuditGroupsNeverBorrowFromStandaloneRows()
    {
        var names = new PrincipalReportNames(
            "{REG} Initial", "{REG} Supplementary",
            "{REG}_{CASE REF}_AUDIT", "{REG}_{CASE REF}_AUDIT.");

        Assert.Null(names.For(CaseType.Inspection, CaseWorkKind.Primary, 0, hasAuditWork: true));
        Assert.Null(names.For(CaseType.Inspection, CaseWorkKind.Audit, 0, hasAuditWork: true));
        Assert.Null(names.For(CaseType.Audit, CaseWorkKind.Primary, 0, hasAuditWork: true));
        Assert.Null(names.For(CaseType.Audit, CaseWorkKind.Audit, 0, hasAuditWork: true));
    }

    /// <summary>
    /// A standalone Audit's second Audit report (its ap. report) takes the
    /// Second Audit names, its First send before the work was sent and its
    /// Re-send after; the first Audit takes Audit only before pairing and
    /// Audit with second Audit once paired, while Inspection + Audit takes its
    /// own Audit group (#2567, #2630).
    /// </summary>
    [Fact]
    public void ASecondAuditsReportTakesTheSecondAuditNames()
    {
        var names = PchNames with
        {
            SecondAuditFirst = "{REG}_{CASE REF}_SECOND",
            SecondAuditResend = "{REG}_{CASE REF}_SECOND.",
            InspectionAndAuditAuditFirst = "{REG}_{CASE REF}_IA_AUDIT",
            AuditWithSecondAuditFirst = "{REG}_{CASE REF}_PAIRED_AUDIT"
        };

        Assert.Equal("{REG}_{CASE REF}_SECOND", names.For(CaseType.Audit, CaseWorkKind.Audit, 0));
        Assert.Equal("{REG}_{CASE REF}_SECOND.", names.For(CaseType.Audit, CaseWorkKind.Audit, 2));
        Assert.Equal("{REG}_{CASE REF}_AUDIT", names.For(CaseType.Audit, CaseWorkKind.Primary, 0));
        Assert.Equal("{REG}_{CASE REF}_PAIRED_AUDIT", names.For(CaseType.Audit, CaseWorkKind.Primary, 0, hasAuditWork: true));
        // An Inspection's Audit is no second Audit.
        Assert.Equal("{REG}_{CASE REF}_IA_AUDIT", names.For(CaseType.Inspection, CaseWorkKind.Audit, 0, hasAuditWork: true));
        Assert.Equal(
            "AB12CDE_ap.QDOS26101-p_SECOND",
            CaseReportDeliveryNaming.ReportName(
                "ap.QDOS26101-p", "AB12CDE", "Total loss", 0, names.For(CaseType.Audit, CaseWorkKind.Audit, 0)));
    }

    /// <summary>
    /// With no Second Audit names, a second Audit's report takes the
    /// standard name, even when the Audit names are set: it never takes them.
    /// </summary>
    [Fact]
    public void ASecondAuditWithoutItsNamesTakesTheStandardName()
    {
        var names = PchNames with { AuditResend = "{REG}_{CASE REF}_AUDIT." };

        Assert.Null(names.For(CaseType.Audit, CaseWorkKind.Audit, 0));
        Assert.Null(names.For(CaseType.Audit, CaseWorkKind.Audit, 1));
        Assert.Equal(
            "ap.QDOS26101-p AB12CDE Total loss report.",
            CaseReportDeliveryNaming.ReportName(
                "ap.QDOS26101-p", "AB12CDE", "Total loss", 1, names.For(CaseType.Audit, CaseWorkKind.Audit, 1)));
    }

    /// <summary>
    /// The two Audit reports of a standalone Audit are named apart: with no
    /// Audit name its a. report keeps the standard name while its ap. report
    /// takes the Second Audit name that is set (operator, 8 December 2026).
    /// </summary>
    [Fact]
    public void ASecondAuditTakesItsSetNameWhileAFirstAuditWithNoNameKeepsTheStandardName()
    {
        var names = new PrincipalReportNames(
            "{REG} Initial", "{REG} Supplementary", null, null, SecondAuditFirst: "{REG}_{CASE REF}_SECOND");

        Assert.Equal(
            "a.PCH26118-p AB12CDE Repairable report",
            CaseReportDeliveryNaming.ReportName(
                "a.PCH26118-p", "AB12CDE", "Repairable", 0, names.For(CaseType.Audit, CaseWorkKind.Primary, 0)));
        Assert.Equal(
            "AB12CDE_ap.PCH26118-p_SECOND",
            CaseReportDeliveryNaming.ReportName(
                "ap.PCH26118-p", "AB12CDE", "Repairable", 0, names.For(CaseType.Audit, CaseWorkKind.Audit, 0)));
    }

    [Fact]
    public void ANameFillsTheReferenceRegistrationAndOutcomeInAnyCaseAndClosesUpAMissingOne()
    {
        const string name = "{case ref} {Reg} {OUTCOME}";

        Assert.Equal(
            "QDOS26001 PK12TMZ Total loss",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Total loss", 0, name));
        Assert.Equal(
            "QDOS26001 Total loss",
            CaseReportDeliveryNaming.ReportName("QDOS26001", " ", "Total loss", 0, name));
        Assert.Equal(
            "QDOS26001 PK12TMZ",
            CaseReportDeliveryNaming.ReportName(" QDOS26001 ", "PK12TMZ", null, 0, name));
    }

    [Fact]
    public void ANameWhoseTokensAreAllEmptyIsTheStandardName() =>
        Assert.Equal(
            "QDOS26001 report",
            CaseReportDeliveryNaming.ReportName("QDOS26001", null, null, 0, "{REG} {OUTCOME}"));

    /// <summary>A character no file name holds becomes _, as custody files it.</summary>
    [Fact]
    public void ANameKeepsOnlyCharactersAFileNameCanHold() =>
        Assert.Equal(
            "PK12TMZ_ QDOS26001_ final_",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", null, 0, "{REG}/ {CASE REF}: final?"));

    /// <summary>
    /// An initial report's standard name reads "initial report" where any
    /// other reads "report", the registration dropped when the reference
    /// holds it, as the standard name drops it.
    /// </summary>
    [Theory]
    [InlineData("QDOS26001", "PK12TMZ", "Repairable", "QDOS26001 PK12TMZ Repairable initial report")]
    [InlineData("AB12CDE-p", "AB12CDE", "Repairable", "AB12CDE-p Repairable initial report")]
    [InlineData("QDOS26001", " ", null, "QDOS26001 initial report")]
    public void AnInitialReportsStandardNameSaysInitial(
        string reference, string? registration, string? outcome, string expected) =>
        Assert.Equal(
            expected,
            CaseReportDeliveryNaming.ReportName(reference, registration, outcome, 0, initial: true));

    /// <summary>
    /// An initial report's standard name carries no dot, however many sends
    /// came before it.
    /// </summary>
    [Fact]
    public void AnInitialReportsStandardNameIsNeverDotted() =>
        Assert.Equal(
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", 0, initial: true),
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", 2, initial: true));

    /// <summary>
    /// An initial report takes the Principal's Initial name when it has one,
    /// with the same tokens; without one, the standard initial name. Its
    /// First send and Re-send names are the real report's.
    /// </summary>
    [Fact]
    public void AnInitialReportTakesThePrincipalsInitialNameOnlyBeforePairing()
    {
        var names = PchNames with { AuditInitial = "{REG}_{CASE REF}_INITIAL" };

        Assert.Equal("{REG}_{CASE REF}_INITIAL", names.For(ReportNameGroup.AuditOnly, resend: false, initial: true));
        Assert.Equal("{REG}_{CASE REF}_INITIAL", names.For(CaseType.Audit, CaseWorkKind.Primary, 1, initial: true));
        Assert.Equal("{REG}_{CASE REF}_AUDIT", names.For(CaseType.Audit, CaseWorkKind.Primary, 0));
        Assert.Equal(
            "AB12CDE_a.QDOS26101-p_INITIAL",
            CaseReportDeliveryNaming.ReportName(
                "a.QDOS26101-p", "AB12CDE", "Repairable", 0,
                names.For(ReportNameGroup.AuditOnly, resend: false, initial: true), initial: true));
        Assert.Equal(
            "a.QDOS26101-p AB12CDE Repairable initial report",
            CaseReportDeliveryNaming.ReportName(
                "a.QDOS26101-p", "AB12CDE", "Repairable", 0,
                PchNames.For(ReportNameGroup.AuditOnly, resend: false, initial: true), initial: true));
        // Once paired, even an initial report on the primary work never borrows row 2's AuditInitial.
        Assert.Null(names.For(CaseType.Audit, CaseWorkKind.Primary, 1, initial: true, hasAuditWork: true));
        Assert.Equal(
            "a.QDOS26101-p AB12CDE Repairable initial report",
            CaseReportDeliveryNaming.ReportName(
                "a.QDOS26101-p", "AB12CDE", "Repairable", 1,
                names.For(CaseType.Audit, CaseWorkKind.Primary, 1, initial: true, hasAuditWork: true), initial: true));
        var withRow5 = names with { AuditWithSecondAuditResend = "{REG}_{CASE REF}_PAIRED." };
        Assert.Equal(
            "{REG}_{CASE REF}_PAIRED.",
            withRow5.For(CaseType.Audit, CaseWorkKind.Primary, 1, initial: true, hasAuditWork: true));
    }

    [Fact]
    public void WithNoNameTheStandardNamingIsUnchanged() =>
        Assert.Equal(
            "QDOS26001 PK12TMZ Repairable report.",
            CaseReportDeliveryNaming.ReportName("QDOS26001", "PK12TMZ", "Repairable", 1, null));

    [Fact]
    public void TheDeliveryFactsSupplyTheGreeting()
    {
        var values = new CaseReportDeliveryFacts(
            "QDOS26001", "PK12TMZ", "Total loss", "Principal Ltd", CaseReportSendHistory.None,
            "afternoon").Values();

        Assert.Equal("afternoon", values[EmailTemplates.Greeting]);
        Assert.Equal(
            "Good afternoon,\n\nPlease see attached report and fee note.\n\nAny issues let us know.\n\nKind Regards",
            EmailTemplates.Render(EmailTemplates.DefaultBody(EmailTemplatePurpose.CaseReportDelivery), values));
    }

    /// <summary>A template body that names the superseded report; the built-in body does not.</summary>
    private const string SupersedesBody =
        "Our reference: {case reference}\nThis report supersedes our report dated {superseded report date}.";

    private static CaseReportDeliveryFacts Facts(CaseReportSendHistory history) => new(
        "QDOS26001", "PK12TMZ", "Total loss", "Principal Ltd", history);

    private static CaseReportArtifactRecord Artifact(
        CaseReportArtifactKind kind,
        StaffMailAttachment attachment,
        CaseReportArtifactStatus status = CaseReportArtifactStatus.Confirmed) => new(
        Guid.NewGuid(), GenerationId, kind, status, "artifact-1",
        attachment.DocumentId, attachment.VersionId, attachment.Sha256,
        attachment.ContentLength, attachment.FileName, attachment.MediaType,
        "box-file", "box-version", null, null);

    /// <summary>A generated document frozen but never drawn: custody gave it no version.</summary>
    private static CaseReportArtifactRecord NotDrawn(CaseReportArtifactKind kind) => new(
        Guid.NewGuid(), GenerationId, kind, CaseReportArtifactStatus.Pending, "artifact-1",
        null, null, null, null, null, null, null, null, null, null);

    private static ReportDispatchFacts Suggestions(
        PrincipalReportSendingRules rules,
        string? originalInstructionSender,
        IReadOnlyList<string>? instructionCc = null) => new(
        "QDOS26001",
        "PK12TMZ",
        "Principal Ltd",
        rules,
        originalInstructionSender is null
            ? null
            : new ReportInstructionMessage(
                Guid.NewGuid(), Guid.NewGuid(), "info@collisionengineers.example", "immutable-1", null, null,
                originalInstructionSender, instructionCc ?? [], "Instruction", SenderAddress: null));
}
