using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The inbox de-clutter policy for a Collision Engineers staff forward: leaked
/// inline-image content-id tokens are removed, and for a staff forward the
/// forwarder's preamble and signature above the quoted original are dropped so
/// the work provider's message is the focus.
/// </summary>
public sealed class StaffForwardBodyCleanerTests
{
    private const string StaffForward =
        "[cid:4931302a-3f0a-4510-af7f-a979337b17ab]\n\n" +
        "Alex Mercer\n" +
        "IT Systems & Automations Developer\n" +
        "Contact: engineers@collisionengineers.co.uk\n\n" +
        "From: Nicholas Duncombe <nduncombe@qdosassist.co.uk>\n" +
        "Sent: 12 August 2026 14:00\n" +
        "To: desk@collisionengineers.co.uk\n" +
        "Subject: (EREF18) RTA on 08/07/2026\n\n" +
        "Please find attached the audit instruction for the vehicle.";

    [Fact]
    public void OneOutsideSenderKeepsTheFirstHeadersRecipients()
    {
        const string body = "From: staff@collisionengineers.co.uk\nSent: today\nTo: first@example.com\nCc: first-copy@example.com\nSubject: Reply\n\n"
            + "From: handler@qdosassist.co.uk\nSent: yesterday\nTo: second@example.com\nCc: second-copy@example.com\nSubject: Request";
        var (to, cc) = StaffForwardBodyCleaner.ForwardedRecipients(body, "handler@qdosassist.co.uk");
        Assert.Equal(["first@example.com"], to);
        Assert.Equal(["first-copy@example.com"], cc);
    }

    [Fact]
    public void StripsContentIdTokens()
    {
        var cleaned = StaffForwardBodyCleaner.Clean(
            "See the logo [cid:image001.png@01D] and <cid:image002.png> here.",
            isStaffForward: false);

        Assert.DoesNotContain("cid:", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("See the logo", cleaned, StringComparison.Ordinal);
        Assert.Contains("here.", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void StripsADescribedContentIdTokenWhole()
    {
        var cleaned = StaffForwardBodyCleaner.Clean(
            "Regards\n[Description: cid:image001.png@01CFFE99.1B78B2A0]\nClaims team",
            isStaffForward: false);

        Assert.DoesNotContain("Description", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("[", cleaned, StringComparison.Ordinal);
        Assert.Contains("Claims team", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void ImagePlaceholderLinesAreDroppedAndBracketsInProseKept()
    {
        const string body =
            "Please inspect the vehicle [urgent] today.\n"
            + "[http://apps.abi.org.uk/tphire/Images/page_main/main_logo_16.gif]\n"
            + "  [Company Logo]  \n"
            + "[TEN Legal email banner FINAL]\n"
            + "Kind regards";

        var shown = StaffForwardBodyCleaner.WithoutImagePlaceholderLines(body);

        Assert.Equal("Please inspect the vehicle [urgent] today.\nKind regards", shown);
    }

    [Fact]
    public void StaffForwardFocusesThePrincipalOriginalAndDropsTheForwarderSignature()
    {
        var cleaned = StaffForwardBodyCleaner.Clean(StaffForward, isStaffForward: true);

        Assert.StartsWith("From: Nicholas Duncombe", cleaned, StringComparison.Ordinal);
        Assert.Contains("Please find attached the audit instruction", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("Alex Mercer", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("IT Systems & Automations Developer", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("cid:", cleaned, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NonStaffForwardKeepsTheBodyButStillStripsContentIds()
    {
        var cleaned = StaffForwardBodyCleaner.Clean(StaffForward, isStaffForward: false);

        // Not a staff forward: no forwarded original is assumed, so the body is
        // preserved (only the content-id token is removed).
        Assert.Contains("Alex Mercer", cleaned, StringComparison.Ordinal);
        Assert.Contains("Please find attached the audit instruction", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("cid:", cleaned, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StaffForwardWithoutAForwardedHeaderKeepsTheBody()
    {
        // A staff forward whose body carries no From/Sent/To/Subject boundary
        // (e.g. an attached-original forward whose provider body is already the
        // focus) is left intact apart from content-id removal.
        const string body = "Please review the attached QDOS audit instruction. [cid:x@y]";

        var cleaned = StaffForwardBodyCleaner.Clean(body, isStaffForward: true);

        Assert.Contains("Please review the attached QDOS audit instruction.", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("cid:", cleaned, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SplitForwardedHeaderSeparatesTheLeadingBlock()
    {
        const string body = """
            From: Neil Duncombe <n@qdosassist.co.uk>
            Sent: 12 August 2026
            To: Desk <desk@ce.co.uk>
            Subject: (EREF9) RTA

            Neil Duncombe
            Senior Claims Handler
            """;

        var (header, rest) = StaffForwardBodyCleaner.SplitForwardedHeader(body);

        Assert.Equal(4, header.Count);
        Assert.StartsWith("From: Neil Duncombe", header[0], StringComparison.Ordinal);
        Assert.StartsWith("Subject: (EREF9) RTA", header[3], StringComparison.Ordinal);
        Assert.StartsWith("Neil Duncombe", rest, StringComparison.Ordinal);
    }

    [Fact]
    public void SplitForwardedHeaderLeavesABodyWithoutTheLeadingBlockIntact()
    {
        const string body = """
            Good morning

            From: someone quoted later
            Sent: x
            To: y
            Subject: z
            """;

        var (header, rest) = StaffForwardBodyCleaner.SplitForwardedHeader(body);

        Assert.Empty(header);
        Assert.Equal(body, rest);
    }

    [Fact]
    public void FreshBodyOfAReplyIsTheTextAboveTheQuotedHeader()
    {
        const string body = "Please assess AB12 CDE.\n\n"
            + "From: Desk <desk@ce.co.uk>\nSent: 1 November 2026\nTo: Sender <s@example.test>\nSubject: RE: An older job\n\n"
            + "The older vehicle was ZZ99 ZZZ.";

        var fresh = StaffForwardBodyCleaner.FreshBody(body, isStaffForward: false);

        Assert.Equal("Please assess AB12 CDE.\n", fresh);
    }

    [Fact]
    public void FreshBodyOfAStaffForwardIsTheForwardedOriginalWithoutOlderHistory()
    {
        const string cleaned = "From: Principal <p@principal.test>\nSent: 2 November 2026\nTo: Desk <desk@ce.co.uk>\nSubject: New job\n\n"
            + "Please assess AB12 CDE.\n\n"
            + "From: Desk <desk@ce.co.uk>\nSent: 1 November 2026\nTo: Principal <p@principal.test>\nSubject: An older job\n\n"
            + "The older vehicle was ZZ99 ZZZ.";

        var fresh = StaffForwardBodyCleaner.FreshBody(cleaned, isStaffForward: true);

        Assert.Equal("Please assess AB12 CDE.\n", fresh);
    }

    [Fact]
    public void FreshBodyWithNoQuotedHistoryIsTheWholeBody()
    {
        const string plain = "Please assess AB12 CDE.";
        const string forwardOnly = "From: Principal <p@principal.test>\nSent: 2 November 2026\nTo: Desk <desk@ce.co.uk>\nSubject: New job\n\n"
            + "Please assess AB12 CDE.";

        Assert.Equal(plain, StaffForwardBodyCleaner.FreshBody(plain, isStaffForward: false));
        Assert.Equal(forwardOnly, StaffForwardBodyCleaner.FreshBody(forwardOnly, isStaffForward: false));
        Assert.Equal("Please assess AB12 CDE.", StaffForwardBodyCleaner.FreshBody(forwardOnly, isStaffForward: true));
    }

    [Fact]
    public void PrincipalFooterIsTrimmedAtTheEarliestMarkerKeepingTheSignOff()
    {
        // The letter-with-signature shape measured in the corpus: the
        // provider's message and sign-off, then the signature block opening
        // with an image placeholder and running through decorated contact
        // links, membership, registration and the disclaimer.
        const string body = """
            Our Client: Mr Cheddae Singh
            Registration: J16DET

            Please let us have your report as soon as possible.

            Yours faithfully
            Neil Duncombe
            [https://www.qdosassist.co.uk/ASSIST-EMAIL-SIGNATURES/QAA%20Logo%2050.png]
            0800 093 0982<tel:0800%20093%200982>
            nduncombe@qdosassist.co.uk<mailto:nduncombe@qdosassist.co.uk>
            Proud members of:
            You are dealing with QDOS Accident Assistance Limited, registration number 5179995.
            The registered office is C/O Higsons Chartered Accountants.
            This email and any attachments are for the exclusive use of the intended recipient.
            """;

        var trimmed = StaffForwardBodyCleaner.TrimPrincipalFooter(body);

        Assert.Contains("Our Client: Mr Cheddae Singh", trimmed, StringComparison.Ordinal);
        Assert.Contains("Please let us have your report as soon as possible.", trimmed, StringComparison.Ordinal);
        Assert.EndsWith("Neil Duncombe", trimmed.TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain("You are dealing with", trimmed, StringComparison.Ordinal);
        Assert.DoesNotContain("[https://", trimmed, StringComparison.Ordinal);
        Assert.DoesNotContain("<tel:", trimmed, StringComparison.Ordinal);
    }

    [Fact]
    public void ASignatureOnlyBodyIsShownWhole()
    {
        // Nine corpus bodies are footer from the first line — the live
        // signature-only QDOS instructions. Trimming would leave nothing, so
        // nothing is trimmed.
        const string body = """
            [https://www.qdosassist.co.uk/ASSIST-EMAIL-SIGNATURES/QAA%20Logo%2050.png]
            0800 093 0982<tel:0800%20093%200982>
            You are dealing with QDOS Accident Assistance Limited.
            """;

        Assert.Equal(body, StaffForwardBodyCleaner.TrimPrincipalFooter(body));
    }

    [Fact]
    public void AMarkerlessBodyIsShownWhole()
    {
        const string body = """
            Please cancel this inspection for vehicle AB12 CDE.

            Thanks,
            Dawn
            """;

        Assert.Equal(body, StaffForwardBodyCleaner.TrimPrincipalFooter(body));
    }

    /// <summary>
    /// MAIL-011. U34: a QDOS triage instruction and its photograph went
    /// unidentified, and the inbox rendered the message as from the
    /// forwarding desk, because the header block carried a Cc line and the
    /// pattern demanded To: and Subject: be adjacent. This is that block,
    /// as retained.
    /// </summary>
    private const string CopiedForward =
        "Contact: engineers@collisionengineers.co.uk\n\n" +
        "________________________________\n" +
        "From: Robin Anderson <randerson@qdosassist.co.uk>\n" +
        "Sent: 21 August 2026 11:18 PM\n" +
        "To: Desk <desk@collisionengineers.co.uk>\n" +
        "Cc: Qdos NewClaims <NewClaims@qdosassist.co.uk>\n" +
        "Subject: Engineer Triage - Our Claim Reference 47939/1\n\n" +
        "Can you kindly advise if the vehicle would be considered repairable.";

    [Fact]
    public void ReadsTheSenderThroughACopiedRecipientLine()
    {
        Assert.Equal(
            "randerson@qdosassist.co.uk",
            StaffForwardBodyCleaner.ForwardedSenderAddress(CopiedForward));
    }

    [Fact]
    public void ReadsTheOriginalsRecipientsFromItsForwardedHeader()
    {
        var (to, cc) = StaffForwardBodyCleaner.ForwardedRecipients(CopiedForward);

        Assert.Equal(["desk@collisionengineers.co.uk"], to);
        Assert.Equal(["NewClaims@qdosassist.co.uk"], cc);
    }

    [Fact]
    public void ReadsEveryCopiedAddressWhetherNamedOrBare()
    {
        var body =
            "From: Robin Anderson <randerson@qdosassist.co.uk>\n" +
            "Sent: 21 August 2026 11:18 PM\n" +
            "To: desk@collisionengineers.co.uk\n" +
            "Cc: Anderson, Robin <robin@qdosassist.co.uk>; claims@qdosassist.co.uk, team@qdosassist.co.uk\n" +
            "Bcc: hidden@qdosassist.co.uk\n" +
            "Subject: Claim\n\nBody";

        var (to, cc) = StaffForwardBodyCleaner.ForwardedRecipients(body);

        Assert.Equal(["desk@collisionengineers.co.uk"], to);
        Assert.Equal(["robin@qdosassist.co.uk", "claims@qdosassist.co.uk", "team@qdosassist.co.uk"], cc);
    }

    /// <summary>
    /// Outlook's text/plain forward writes a recipient as
    /// "Name &lt;addr&lt;mailto:addr&gt;&gt;"; each address is read once, as
    /// itself, never as "mailto:addr". Expected addresses are "|"-separated.
    /// </summary>
    [Theory]
    [InlineData("a",
        "To: Engineers <engineers@collisionengineers.co.uk<mailto:engineers@collisionengineers.co.uk>>", "",
        "engineers@collisionengineers.co.uk", "")]
    [InlineData("b",
        "To: desk@collisionengineers.co.uk", "Cc: Qdos NewClaims <NewClaims@qdosassist.co.uk<mailto:NewClaims@qdosassist.co.uk>>",
        "desk@collisionengineers.co.uk", "NewClaims@qdosassist.co.uk")]
    [InlineData("c",
        "To: a@qdosassist.co.uk; Claims Team <c@qdosassist.co.uk>, e@qdosassist.co.uk", "",
        "a@qdosassist.co.uk|c@qdosassist.co.uk|e@qdosassist.co.uk", "")]
    [InlineData("d",
        "To: desk@collisionengineers.co.uk; Desk <DESK@collisionengineers.co.uk>", "Cc: claims@qdosassist.co.uk",
        "desk@collisionengineers.co.uk", "claims@qdosassist.co.uk")]
    public void ReadsEachRecipientAddressOnceWhateverItsForm(
        string row, string toLine, string ccLine, string expectedTo, string expectedCc)
    {
        Assert.NotEmpty(row);
        var body =
            "From: Robin Anderson <randerson@qdosassist.co.uk>\n" +
            "Sent: 21 August 2026 11:18 PM\n" +
            toLine + "\n" +
            (ccLine.Length == 0 ? string.Empty : ccLine + "\n") +
            "Subject: Claim\n\nBody";

        var (to, cc) = StaffForwardBodyCleaner.ForwardedRecipients(body);

        Assert.Equal(expectedTo.Split('|', StringSplitOptions.RemoveEmptyEntries), to);
        Assert.Equal(expectedCc.Split('|', StringSplitOptions.RemoveEmptyEntries), cc);
    }

    [Fact]
    public void ReadsTheSenderFromOutlooksMailtoForm()
    {
        var body =
            "From: Robin Anderson <randerson@qdosassist.co.uk<mailto:randerson@qdosassist.co.uk>>\n" +
            "Sent: 21 August 2026 11:18 PM\n" +
            "To: desk@collisionengineers.co.uk\n" +
            "Subject: Claim\n\nBody";

        Assert.Equal(
            "randerson@qdosassist.co.uk",
            StaffForwardBodyCleaner.ForwardedSenderAddress(body));
    }

    [Fact]
    public void ABodyWithNoForwardedHeaderHasNoOriginalRecipients()
    {
        var (to, cc) = StaffForwardBodyCleaner.ForwardedRecipients("Please find attached.");

        Assert.Empty(to);
        Assert.Empty(cc);
    }

    [Fact]
    public void ReadsTheSenderThroughBothCopiedRecipientLines()
    {
        var body = CopiedForward.Replace(
            "Subject: Engineer",
            "Bcc: Audit <audit@qdosassist.co.uk>\nSubject: Engineer",
            StringComparison.Ordinal);

        Assert.Equal(
            "randerson@qdosassist.co.uk",
            StaffForwardBodyCleaner.ForwardedSenderAddress(body));
    }

    [Fact]
    public void ACopiedRecipientBelongsToTheHeaderNotTheMessage()
    {
        var (headerLines, body) = StaffForwardBodyCleaner.SplitForwardedHeader(
            StaffForwardBodyCleaner.Clean(CopiedForward, isStaffForward: true));

        Assert.Contains(headerLines, line => line.StartsWith("Cc:", StringComparison.Ordinal));
        Assert.StartsWith("Can you kindly advise", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// The shape is widened, not loosened: the block must still be an address
    /// header that ends in Subject:.
    /// </summary>
    [Fact]
    public void AHeaderWithoutASubjectIsStillNotAForwardedHeader()
    {
        var truncated = CopiedForward[..CopiedForward.IndexOf(
            "Subject:", StringComparison.Ordinal)];

        Assert.Null(StaffForwardBodyCleaner.ForwardedSenderAddress(truncated));
        Assert.Empty(StaffForwardBodyCleaner.SplitForwardedHeader(truncated).HeaderLines);
    }

    [Fact]
    public void EmptyBodyIsReturnedEmpty()
    {
        Assert.Equal(string.Empty, StaffForwardBodyCleaner.Clean(string.Empty, isStaffForward: true));
        Assert.Equal(string.Empty, StaffForwardBodyCleaner.Clean("   \r\n  ", isStaffForward: false));
    }

    [Theory]
    [InlineData("a", "FW: Engineer Triage AB12CDE", "Engineer Triage AB12CDE")]
    [InlineData("b", "Fw: Engineer Triage", "Engineer Triage")]
    [InlineData("c", "Fwd: FW:  Engineer Triage", "Engineer Triage")]
    [InlineData("d", "FW: RE: Engineer Triage", "RE: Engineer Triage")]
    [InlineData("e", "RE: FW: Engineer Triage", "RE: FW: Engineer Triage")]
    [InlineData("f", "Forward planning", "Forward planning")]
    [InlineData("g", "FW:", "")]
    public void AStaffForwardsSubjectLosesItsLeadingForwardPrefixes(string row, string subject, string expected)
    {
        Assert.NotEmpty(row);
        Assert.Equal(expected, StaffForwardBodyCleaner.WithoutForwardPrefixes(subject));
    }

    [Fact]
    public void AMissingSubjectIsEmpty()
    {
        Assert.Equal(string.Empty, StaffForwardBodyCleaner.WithoutForwardPrefixes(null));
    }
}
