using MimeKit;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

public sealed class InlineForwardedMailRouteTests
{
    private static readonly DateTimeOffset ReceivedAtUtc =
        new(2031, 8, 11, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PlainTextOutlookHeaderQuartetProducesAnInlineOriginalRouteIdentity()
    {
        var result = await ReadAsync(
            "desk@collisionengineers.co.uk",
            "From: QDOS Instructions <instructions@qdosassist.co.uk>\r\n"
            + "Sent: 11 August 2031 09:00\r\n"
            + "To: Instructions <instructions@collisionengineers.co.uk>\r\n"
            + "Subject: Engineer notification\r\n\r\n"
            + "Please process the attached instruction.");

        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(
            "instructions@qdosassist.co.uk",
            Assert.Single(result.TransportEvidence, item =>
                item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("desk@collisionengineers.co.uk", Assert.Single(route.TransportIdentities).Address);
        var original = Assert.Single(route.OriginalIdentities);
        Assert.Equal("instructions@qdosassist.co.uk", original.Address);
        Assert.Equal("uploaded forwarded.eml, inline forwarded-message header", original.SourceLabel);
        Assert.Equal("instructions@qdosassist.co.uk", route.EffectiveSender?.Address);
    }

    /// <summary>
    /// MAIL-011. U34, 2026-08-23: a QDOS triage instruction and its photograph
    /// were refused as "requires exactly one consistent original sender" —
    /// because the forwarded header carried a Cc line and the pattern demanded
    /// To: and Subject: be adjacent. It found zero senders, not two.
    /// </summary>
    [Fact]
    public async Task ACopiedRecipientInTheHeaderDoesNotHideTheOriginalSender()
    {
        var result = await ReadAsync(
            "desk@collisionengineers.co.uk",
            "From: Robin Anderson <randerson@qdosassist.co.uk>\r\n"
            + "Sent: 21 August 2026 11:18 PM\r\n"
            + "To: Desk <desk@collisionengineers.co.uk>\r\n"
            + "Cc: Qdos NewClaims <NewClaims@qdosassist.co.uk>\r\n"
            + "Subject: Engineer Triage - Our Claim Reference 47939/1\r\n\r\n"
            + "Can you kindly advise if the vehicle would be considered repairable.");

        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        // The copied recipient is a recipient, never a candidate sender.
        Assert.Equal(
            "randerson@qdosassist.co.uk",
            Assert.Single(route.OriginalIdentities).Address);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("randerson@qdosassist.co.uk", route.EffectiveSender?.Address);
    }

    [Theory]
    [InlineData("From: desk@connexus.co.uk\r\nSent: today\r\nTo: desk@example.com\r\n continuation@example.com\r\nSubject: Forward")]
    [InlineData("Von: desk@connexus.co.uk\r\nGesendet: today\r\nTo: desk@example.com\r\nSubject: Forward")]
    [InlineData("De : desk@connexus.co.uk")]
    [InlineData("*From:* desk@connexus.co.uk")]
    [InlineData("\u00a0From: desk@connexus.co.uk")]
    [InlineData("On 12 Dec 2026, Desk <desk@connexus.co.uk> wrote:")]
    [InlineData("On Sat, 12 Dec 2026 at 10:04, Desk <desk@connexus.co.uk>\r\nwrote:")]
    [InlineData("> From: desk@connexus.co.uk\r\n> Sent: today\r\n> To: desk@example.com\r\n> Subject: Forward")]
    [InlineData("From: desk@connexus.co.uk\r\nDate: today\r\nTo: desk@example.com\r\nSubject: Forward")]
    public async Task UnreadHeaderInSeveralSenderThreadCannotEstablishRoute(string unread)
    {
        var result = await ReadAsync("desk@collisionengineers.co.uk", unread + "\r\n\r\n"
            + "From: garage@example.invalid\r\nSent: today\r\nTo: desk@example.com\r\nSubject: Reply\r\n\r\n"
            + "From: handler@qdosassist.co.uk\r\nSent: yesterday\r\nTo: desk@example.com\r\nSubject: Request\r\n\r\nPlease inspect.");
        Assert.NotEqual(MailRouteDisposition.Accepted, new PrincipalMailRoutePolicy().Evaluate(result).Disposition);
    }

    /// <summary>
    /// Two matching sender addresses remain ambiguous, even on the same Principal.
    /// </summary>
    [Fact]
    public async Task TwoMatchingForwardedSendersRemainAmbiguous()
    {
        var result = await ReadAsync(
            "desk@collisionengineers.co.uk",
            "From: Robin Anderson <randerson@qdosassist.co.uk>\r\n"
            + "Sent: 21 August 2026 11:18 PM\r\n"
            + "To: Desk <desk@collisionengineers.co.uk>\r\n"
            + "Subject: Engineer Triage\r\n\r\n"
            + "Forwarding the below.\r\n\r\n"
            + "From: Alex Bruce <abruce@qdosassist.co.uk>\r\n"
            + "Sent: 20 August 2026 09:00\r\n"
            + "To: Robin Anderson <randerson@qdosassist.co.uk>\r\n"
            + "Cc: Qdos NewClaims <NewClaims@qdosassist.co.uk>\r\n"
            + "Subject: Engineer Triage\r\n\r\n"
            + "Original request.");

        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(2, result.TransportEvidence.Count(
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal));
        Assert.Equal(MailRouteDisposition.NeedsSorting, route.Disposition);
    }

    /// <summary>
    /// #2550: staff forwards of Outlook threads to instructions@ were refused
    /// as needing "exactly one consistent original sender". This synthetic
    /// forward has their structure: the staff signature with its inline
    /// images, then three header blocks, the Principal's reply, the member of
    /// staff's own reply and the Principal's request. Each block names one
    /// address, the Principal's or Collision Engineers' own, so the thread
    /// proves the Principal's (principals.md: the one proved external
    /// original sender).
    /// </summary>
    [Fact]
    public async Task AnOutlookThreadForwardProvesItsOneExternalSender()
    {
        var body = StaffSignature
            + PrincipalReplyBlock
            + StaffReplyBlock
            + PrincipalRequestBlock;

        var result = await ReadAsync(ThreadForward(body));
        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(
            "morgan.claims@qdosassist.co.uk",
            Assert.Single(result.TransportEvidence, item =>
                item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("morgan.claims@qdosassist.co.uk", Assert.Single(route.OriginalIdentities).Address);
        Assert.Equal("morgan.claims@qdosassist.co.uk", route.EffectiveSender?.Address);
    }

    [Fact]
    public async Task AStaffForwardRoutesWhenTheSecondBlockRepeatsTheSameSenderWithAMailtoLink()
    {
        const string sender = "fern.example@pch-ltd.com";
        var result = await ReadAsync(
            "rowan.staff@collisionengineers.co.uk",
            $"From: Fern Example <{sender}>\r\n"
            + "Sent: 11 August 2031 09:12\r\n"
            + "To: Rowan Staff <rowan.staff@collisionengineers.co.uk>\r\n"
            + "Subject: FW: Inspection request\r\n\r\n"
            + "Please see below.\r\n\r\n"
            + $"From: {sender}<mailto:{sender}>\r\n"
            + "Sent: 10 August 2031 16:05\r\n"
            + "To: Claims Team <claims.example@pch-ltd.com>\r\n"
            + "Subject: Inspection request\r\n\r\n"
            + "Please arrange an inspection.");

        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(sender, Assert.Single(route.OriginalIdentities).Address);
        Assert.Equal(sender, route.EffectiveSender?.Address);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal("PCH", route.SelectedRoute?.PrincipalCode);
    }

    [Fact]
    public async Task ANameOnlyLaterHeaderDoesNotDiscardTheOriginalSender()
    {
        const string sender = "sburton@qdosassist.co.uk";
        var body = StaffSignature + AddressedQdosBlock + NameOnlyBlock;
        var result = await ReadAsync(ThreadForward(body));
        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(sender, Assert.Single(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal(sender, Assert.Single(route.OriginalIdentities).Address);
        Assert.Equal(sender, route.EffectiveSender?.Address);
        Assert.Equal("QDOS", route.SelectedRoute?.PrincipalCode);
        var current = PrincipalMailRoutePolicy.CurrentInstructionContent(result).ToArray();
        Assert.Contains(current, fragment => fragment.Text.Contains("ADDRESSED REQUEST", StringComparison.Ordinal));
        Assert.DoesNotContain(current, fragment => fragment.Text.Contains("OLDER MESSAGE", StringComparison.Ordinal));
        var (to, cc) = StaffForwardBodyCleaner.ForwardedRecipients(body, sender);
        Assert.Equal(sender, StaffForwardBodyCleaner.ForwardedSenderAddress(body));
        Assert.Equal("addressed@example.com", Assert.Single(to));
        Assert.Equal("copy@example.com", Assert.Single(cc));
        var quoted = QuotedMailSplitter.Split(body).Quoted;
        Assert.Equal(2, quoted.Count);
        Assert.Equal("ADDRESSED REQUEST", Assert.Single(quoted, item => item.SenderAddress == sender).Text);
        Assert.Equal("OLDER MESSAGE", Assert.Single(quoted, item => item.SenderAddress is null).Text);
    }

    [Fact]
    public async Task ANameOnlyLaterHeaderDoesNotHideTwoDifferentOutsideSenders()
    {
        var result = await ReadAsync(ThreadForward(StaffSignature + AddressedQdosBlock + NameOnlyBlock
            + "From: Alex Bruce <abruce@qdosassist.co.uk>\r\n"
            + "Sent: 10 August 2031 09:00\r\nTo: desk@collisionengineers.co.uk\r\n"
            + "Subject: Request\r\n\r\nOriginal request."));
        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(2, result.TransportEvidence.Count(item =>
            item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal));
        Assert.Equal(MailRouteDisposition.NeedsSorting, route.Disposition);
        Assert.Null(route.EffectiveSender);
    }

    /// <summary>
    /// A colleague's own header proves no outside sender, so a name-only header
    /// before one leaves the body proving nobody (the attached original, when
    /// there is one, decides).
    /// </summary>
    [Fact]
    public async Task ANameOnlyHeaderAfterOnlyAStaffHeaderProvesNoSender()
    {
        var result = await ReadAsync(ThreadForward(
            StaffSignature + StaffReplyBlock + NameOnlyBlock + PrincipalRequestBlock));

        Assert.DoesNotContain(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
        Assert.Equal(MailRouteDisposition.NeedsSorting, new PrincipalMailRoutePolicy().Evaluate(result).Disposition);
    }

    [Fact]
    public async Task ANameOnlyHeaderAfterAnOutsideHeaderBelowAStaffOneIsHistory()
    {
        var result = await ReadAsync(ThreadForward(
            StaffSignature + StaffReplyBlock + PrincipalRequestBlock + NameOnlyBlock));
        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal("morgan.claims@qdosassist.co.uk", Assert.Single(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
    }

    [Theory]
    [InlineData("bad@")]
    [InlineData("one@qdosassist.co.uk; two@qdosassist.co.uk")]
    [InlineData("   ")]
    public async Task AMalformedLaterHeaderStillRefusesTheWholeForward(string sender)
    {
        var body = StaffSignature + AddressedQdosBlock
            + $"From: {sender}\r\nSent: yesterday\r\nTo: desk@example.com\r\nSubject: Previous\r\n\r\nOlder message.";
        var result = await ReadAsync(ThreadForward(body));

        Assert.DoesNotContain(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
        Assert.Equal(MailRouteDisposition.NeedsSorting, new PrincipalMailRoutePolicy().Evaluate(result).Disposition);
    }

    [Fact]
    public async Task OneRecognisedAddressKeepsDevsExistingTreatmentOfAnUnrecognisedToken()
    {
        var body = StaffSignature
            + "From: sburton@qdosassist.co.uk; asburton@qdosassist.co.uk.\r\n"
            + "Sent: today\r\nTo: desk@example.com\r\nSubject: Request\r\n\r\nRequest.\r\n\r\n"
            + NameOnlyBlock;
        var result = await ReadAsync(ThreadForward(body));

        Assert.Equal("sburton@qdosassist.co.uk", Assert.Single(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
        Assert.Equal(MailRouteDisposition.Accepted, new PrincipalMailRoutePolicy().Evaluate(result).Disposition);
    }

    [Theory]
    [InlineData("sburton@qdosassist.co.uk bad@")]
    [InlineData("bad@sburton@qdosassist.co.uk")]
    public async Task ARecognisedAddressWithOtherAtTextKeepsDevsTreatment(string from)
    {
        var body = StaffSignature
            + $"From: {from}\r\nSent: today\r\nTo: desk@example.com\r\nSubject: Request\r\n\r\nRequest.\r\n\r\n"
            + NameOnlyBlock;
        var result = await ReadAsync(ThreadForward(body));

        Assert.Equal("sburton@qdosassist.co.uk", Assert.Single(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
        Assert.Equal(MailRouteDisposition.Accepted, new PrincipalMailRoutePolicy().Evaluate(result).Disposition);
    }

    [Fact]
    public async Task ANameOnlyLaterHeaderDoesNotAllowAnUnreadSenderHeader()
    {
        var body = StaffSignature + AddressedQdosBlock + NameOnlyBlock
            + "From: unknown@example.com\r\nThis header is incomplete.";
        var result = await ReadAsync(ThreadForward(body));

        Assert.DoesNotContain(result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
        Assert.Equal(MailRouteDisposition.NeedsSorting, new PrincipalMailRoutePolicy().Evaluate(result).Disposition);
    }

    /// <summary>
    /// A thread proves no sender when its first block has no address or a block names more than one.
    /// </summary>
    [Theory]
    [InlineData("name-only first block")]
    [InlineData("two addresses on one From line")]
    public async Task AThreadWithAnUnprovedSenderProvesNone(string shape)
    {
        var body = shape switch
        {
            "name-only first block" => StaffSignature
                + "From: Sam Broker\r\n"
                + "Sent: 11 August 2031 09:12\r\n"
                + "To: Rowan Staff <rowan.staff@collisionengineers.co.uk>\r\n"
                + "Subject: FW: (QDOS99) Inspection request\r\n\r\n"
                + "Passing this on.\r\n\r\n"
                + PrincipalRequestBlock,
            "two addresses on one From line" => StaffSignature
                + "From: Rowan Staff <rowan.staff@collisionengineers.co.uk>; Morgan Claims <morgan.claims@qdosassist.co.uk>\r\n"
                + "Sent: 11 August 2031 09:12\r\n"
                + "To: Instructions <instructions@collisionengineers.co.uk>\r\n"
                + "Subject: (QDOS99) Inspection request\r\n\r\n"
                + "Please inspect.",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        var result = await ReadAsync(ThreadForward(body));
        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.DoesNotContain(
            result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
        Assert.Equal(MailRouteDisposition.NeedsSorting, route.Disposition);
        Assert.Null(route.EffectiveSender);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThreadRoutesAndUsesTheOnlyMatchingSendersOwnText(bool matchingFirst)
    {
        const string match = "morgan.claims@qdosassist.co.uk";
        const string other = "broker@example.invalid";
        static string Block(string sender, string text) =>
            $"From: {sender}\r\nSent: 11 August 2031 09:12\r\nTo: desk@collisionengineers.co.uk\r\nSubject: Request\r\n\r\n{text}\r\n\r\n";
        var body = StaffSignature + (matchingFirst
            ? Block(match, "MATCHED REQUEST") + Block(other, "OTHER REQUEST")
            : Block(other, "OTHER REQUEST") + Block(match, "MATCHED REQUEST"));
        var read = await ReadAsync(ThreadForward(body));
        var route = new PrincipalMailRoutePolicy().Evaluate(read);
        Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
        Assert.Equal(match, route.EffectiveSender?.Address);
        Assert.Equal(2, route.OriginalIdentities.Count);
        var current = PrincipalMailRoutePolicy.CurrentInstructionContent(read).ToArray();
        Assert.Contains(current, fragment => fragment.Text.Contains("MATCHED REQUEST", StringComparison.Ordinal));
        Assert.DoesNotContain(current, fragment => fragment.Text.Contains("OTHER REQUEST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HtmlOutlookHeaderQuartetProducesAnInlineOriginalRouteIdentity()
    {
        var message = CreateMessage("desk@collisionengineers.co.uk");
        message.Body = new TextPart("html")
        {
            Text = "<p>From: QDOS Instructions &lt;instructions@qdosassist.co.uk&gt;<br>"
                + "Sent: 11 August 2031 09:00<br>"
                + "To: Instructions &lt;instructions@collisionengineers.co.uk&gt;<br>"
                + "Subject: Engineer notification</p>"
        };

        var result = await ReadAsync(message);

        Assert.Equal(
            "instructions@qdosassist.co.uk",
            Assert.Single(result.TransportEvidence, item =>
                item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal).Value);
    }

    [Theory]
    [InlineData("From: instructions@qdosassist.co.uk\r\nThis is normal prose.")]
    [InlineData("From: instructions@qdosassist.co.uk\r\nTo: inbox@example.invalid\r\nSent: now\r\nSubject: wrong order")]
    [InlineData("-----Original Message-----\r\nFrom: instructions@qdosassist.co.uk")]
    public async Task PartialOrMisorderedBodyHeaderDoesNotProduceOriginalIdentity(string body)
    {
        var result = await ReadAsync("desk@collisionengineers.co.uk", body);

        Assert.DoesNotContain(
            result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
    }

    [Fact]
    public async Task NonStaffTransportDoesNotProduceInlineOriginalIdentity()
    {
        var result = await ReadAsync(
            "outside@example.invalid",
            "From: QDOS Instructions <instructions@qdosassist.co.uk>\r\n"
            + "Sent: 11 August 2031 09:00\r\n"
            + "To: Instructions <instructions@collisionengineers.co.uk>\r\n"
            + "Subject: Engineer notification");

        Assert.DoesNotContain(
            result.TransportEvidence,
            item => item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
    }

    [Theory]
    [InlineData("From: not-an-address\r\nSent: now\r\nTo: inbox@example.invalid\r\nSubject: instruction")]
    [InlineData("From: first@qdosassist.co.uk\r\nSent: now\r\nTo: inbox@example.invalid\r\nSubject: first\r\n\r\nFrom: second@qdosassist.co.uk\r\nSent: now\r\nTo: inbox@example.invalid\r\nSubject: second")]
    public async Task MalformedOrMultipleInlineHeadersRemainNeedsSorting(string body)
    {
        var result = await ReadAsync("desk@collisionengineers.co.uk", body);

        var route = new PrincipalMailRoutePolicy().Evaluate(result);

        Assert.Equal(MailRouteDisposition.NeedsSorting, route.Disposition);
        Assert.Null(route.EffectiveSender);
    }

    private const string StaffSignature =
        "\r\n\r\n[cid:image001.png@01DC0000.00000000]\r\n"
        + "Email: rowan.staff@collisionengineers.co.uk<mailto:rowan.staff@collisionengineers.co.uk>\r\n"
        + "Website: www.signature.example<https://www.signature.example/>\r\n"
        + "This email and any attachments are confidential and intended solely for the addressee.\r\n\r\n";

    private const string AddressedQdosBlock =
        "From: Sophie Burton <sburton@qdosassist.co.uk>\r\n"
        + "Sent: 11 August 2031 09:12\r\nTo: addressed@example.com\r\n"
        + "Cc: copy@example.com\r\nSubject: Request\r\n\r\nADDRESSED REQUEST\r\n\r\n";

    private const string NameOnlyBlock =
        "From: Sophie Burton\r\nSent: 10 August 2031 09:12\r\nTo: name-only@example.com\r\n"
        + "Subject: Earlier\r\n\r\nOLDER MESSAGE\r\n\r\n";

    private const string PrincipalReplyBlock =
        "From: Morgan Claims <morgan.claims@qdosassist.co.uk>\r\n"
        + "Sent: 11 August 2031 09:12\r\n"
        + "To: Rowan Staff <rowan.staff@collisionengineers.co.uk>\r\n"
        + "Cc: Claims Team <claims.team@qdosassist.co.uk>\r\n"
        + "Subject: RE: (QDOS99) Inspection request\r\n\r\n"
        + "Hi, the photographs are attached.\r\n\r\n"
        + "[cid:image002.png@01DC0000.00000000]\r\n"
        + "Morgan Claims\r\n\r\n";

    private const string StaffReplyBlock =
        "From: Rowan Staff <rowan.staff@collisionengineers.co.uk<mailto:rowan.staff@collisionengineers.co.uk>>\r\n"
        + "Sent: Monday, August 11, 2031 8:40 AM\r\n"
        + "To: Morgan Claims <morgan.claims@qdosassist.co.uk<mailto:morgan.claims@qdosassist.co.uk>>\r\n"
        + "Subject: RE: (QDOS99) Inspection request\r\n\r\n"
        + "Could you send the photographs?\r\n\r\n"
        + "Email: rowan.staff@collisionengineers.co.uk<mailto:rowan.staff@collisionengineers.co.uk>\r\n\r\n";

    private const string PrincipalRequestBlock =
        "From: Morgan Claims <morgan.claims@qdosassist.co.uk<mailto:morgan.claims@qdosassist.co.uk>>\r\n"
        + "Sent: 10 August 2031 16:05\r\n"
        + "To: Rowan Staff <rowan.staff@collisionengineers.co.uk<mailto:rowan.staff@collisionengineers.co.uk>>\r\n"
        + "Subject: (QDOS99) Inspection request\r\n\r\n\r\n\r\n"
        + "Morgan Claims\r\n"
        + "Claims Handler\r\n";

    // A 1x1 PNG, standing in for the signature's inline images.
    private static readonly byte[] InlinePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <summary>
    /// A staff forward as Outlook sends it: multipart/related holding the
    /// plain and HTML alternatives and the signature's inline image. The HTML
    /// part writes each header label inside its own bold span, as Outlook does.
    /// </summary>
    private static MimeMessage ThreadForward(string plainBody)
    {
        var message = CreateMessage("rowan.staff@collisionengineers.co.uk");
        message.Subject = "FW: (QDOS99) Inspection request";
        var html = "<html><body><p class=\"MsoNormal\">Signature</p>"
            + "<p class=\"MsoNormal\"><b><span lang=\"EN-US\">From:</span></b><span lang=\"EN-US\">"
            + " Morgan Claims &lt;morgan.claims@qdosassist.co.uk&gt;<br>\r\n"
            + "<b>Sent:</b> 11 August 2031 09:12<br>\r\n"
            + "<b>To:</b> Rowan Staff &lt;rowan.staff@collisionengineers.co.uk&gt;<br>\r\n"
            + "<b>Subject:</b> RE: (QDOS99) Inspection request</span></p></body></html>";
        var alternative = new MultipartAlternative
        {
            new TextPart("plain") { Text = plainBody },
            new TextPart("html") { Text = html },
        };
        var image = new MimePart("image", "png")
        {
            Content = new MimeContent(new MemoryStream(InlinePng)),
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentId = "image001.png@01DC0000.00000000",
            FileName = "image001.png",
        };
        message.Body = new MultipartRelated { alternative, image };
        return message;
    }

    private static async Task<IntakeSourceReadResult> ReadAsync(string sender, string body)
    {
        var message = CreateMessage(sender);
        message.Body = new TextPart("plain") { Text = body };
        return await ReadAsync(message);
    }

    private static async Task<IntakeSourceReadResult> ReadAsync(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return await new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System).ReadAsync(
            new(
                "forwarded.eml",
                "message/rfc822",
                stream.ToArray(),
                ReceivedAtUtc,
                "test",
                new(IntakeSourceChannel.Mailbox, "inline-forward-test")),
            CancellationToken.None);
    }

    private static MimeMessage CreateMessage(string sender)
    {
        var message = new MimeMessage { Subject = "Fw: engineer notification" };
        message.From.Add(MailboxAddress.Parse(sender));
        message.To.Add(MailboxAddress.Parse("instructions@collisionengineers.co.uk"));
        return message;
    }
}
