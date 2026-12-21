using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// Selection is from the DOCUMENT, never from the route: a signature either
/// matches or it does not, more than one match is Ambiguous rather than a
/// winner, and nothing about the order the policies are injected in can change
/// the answer.
/// </summary>
public sealed class InstructionExtractionPolicySelectorTests
{
    [Fact]
    public void SeparateDocumentsCannotAssembleAProfile()
    {
        var selector = new InstructionExtractionPolicySelector([Profile("QDOS", ["QDOS", "Registration:"])]);
        var read = Readable("QDOS") with { Content =
            [new(IntakeEvidenceSource.DocumentContent, "mail, attachment 1", "QDOS"),
             new(IntakeEvidenceSource.DocumentContent, "mail, attachment 2", "Registration: AB12 CDE")] };
        Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable, Select(selector, read).Outcome);
    }

    [Fact]
    public void ABodyIsRecognisedPerMessageAcrossItsCurrentAndQuotedParts()
    {
        var selector = new InstructionExtractionPolicySelector([Profile("QDOS", ["QDOS", "Registration:"])]);
        var oneMessage = Readable("") with { Content =
            [new(IntakeEvidenceSource.EmailBody, "message, message body", "QDOS"),
             new(IntakeEvidenceSource.EmailBody, "message, quoted history", "Registration: AB12 CDE")] };
        var twoMessages = Readable("") with { Content =
            [new(IntakeEvidenceSource.EmailBody, "message, message body", "QDOS"),
             new(IntakeEvidenceSource.EmailBody, "message, attached email 1, message body", "Registration: AB12 CDE")] };

        Assert.True(selector.RecognisesInstructionInBody(oneMessage));
        Assert.False(selector.RecognisesInstructionInBody(twoMessages));
    }

    [Fact]
    public void ASeparateReportCannotDisqualifyTheInstruction()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QDOS", ["QDOS", "Registration:"], ["Connexus Vehicle Assessors"])]);
        var instruction = new IntakeContentFragment(IntakeEvidenceSource.DocumentContent,
            "mail, attachment 1, page 1", "QDOS\nRegistration: AB12 CDE");
        var read = Readable("") with { Content =
            [instruction, new(IntakeEvidenceSource.PdfContent, "mail, attachment 2, page 1", "Connexus Vehicle Assessors")] };
        var selected = Select(selector, read);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selected.Outcome);
        Assert.Equal(instruction, Assert.Single(selected.InstructionContent));
    }

    [Theory]
    [InlineData(true, InstructionPolicySelectionOutcome.Selected)]
    [InlineData(false, InstructionPolicySelectionOutcome.NotApplicable)]
    public void OnlyAProvedStaffForwardCanUseTheAttachedOriginal(bool staffForward, InstructionPolicySelectionOutcome expected)
    {
        var selector = new InstructionExtractionPolicySelector([Profile("CURRENT", ["Assessment Instruction"])]);
        var read = Readable("") with
        {
            Content = [new(IntakeEvidenceSource.EmailBody, "message, attached email 1, message body", "Assessment Instruction")],
            TransportEvidence =
            [
                new(IntakeEvidenceSource.Sender, staffForward ? "digital@collisionengineers.co.uk" : "kalan@autologistic.co.uk",
                    IntakeSenderIdentityKind.Transport, "message"),
                new(IntakeEvidenceSource.Sender, "kalan@autologistic.co.uk", IntakeSenderIdentityKind.AttachedOriginal, "message, attached email 1")
            ]
        };
        Assert.Equal(expected, Select(selector, read).Outcome);
        var deeper = read with { Content = [read.Content[0] with { SourceLabel = "message, attached email 1, attached email 2, message body" }] };
        Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable, Select(selector, deeper).Outcome);
    }

    [Fact]
    public void ProvedInlineOriginalSurvivesQuotedLocatorWithoutItsOlderThread()
    {
        var selector = new InstructionExtractionPolicySelector([Profile("CURRENT", ["Assessment Instruction"], ["Older Report"])]);
        const string header = "From: kalan@autologistic.co.uk\nSent: 7 September 2026\nTo: digital@collisionengineers.co.uk\nSubject: instruction\n\n";
        var read = Readable("") with
        {
            Content = [new(IntakeEvidenceSource.EmailBody, "message, quoted history",
                header + "Assessment Instruction\n\n" + header + "Older Report",
                IntakeSourceLocator.ForMessagePart(IntakeMessagePart.QuotedHistory))],
            TransportEvidence =
            [
                new(IntakeEvidenceSource.Sender, "digital@collisionengineers.co.uk", IntakeSenderIdentityKind.Transport, "message"),
                new(IntakeEvidenceSource.Sender, "kalan@autologistic.co.uk", IntakeSenderIdentityKind.InlineForwardedOriginal, "message, inline forwarded-message header")
            ]
        };
        var selection = Select(selector, read);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.DoesNotContain("Older Report", Assert.Single(selection.InstructionContent).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentCarryingEveryRequiredSignalSelectsThatProfile()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QDOS", ["QDOS", "Registration:"]), Profile("PCH", ["PCH Assist"])]);

        var selection = Select(selector, Readable("QDOS instruction\nRegistration: AB12 CDE"));

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("QDOS", selection.Policy!.PrincipalCode);
        Assert.Equal("QDOS", Assert.Single(selection.Matches).PrincipalCode);
    }

    [Fact]
    public void AMissingRequiredSignalIsNotApplicableRatherThanAPartialMatch()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QDOS", ["QDOS", "Registration:"])]);

        // The word QDOS alone is not a QDOS instruction. There is no partial
        // credit and no score to fall back on.
        var selection = Select(selector, Readable("Forwarded from QDOS by a broker."));

        Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable, selection.Outcome);
        Assert.Null(selection.Policy);
        Assert.Empty(selection.Matches);
    }

    [Fact]
    public void ANegativeSignalDisqualifiesAnOtherwiseMatchingDocument()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QDOS", ["QDOS", "Registration:"], ["Connexus Vehicle Assessors"])]);

        var selection = Select(selector, Readable(
            "QDOS\nRegistration: AB12 CDE\nPrepared by Connexus Vehicle Assessors"));

        Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable, selection.Outcome);
    }

    [Fact]
    public void TwoMatchingProfilesAreAmbiguousAndBothAreNamed()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QDOS", ["Registration:"]), Profile("PCH", ["Registration:"])]);

        var selection = Select(selector, Readable("Registration: AB12 CDE"));

        Assert.Equal(InstructionPolicySelectionOutcome.Ambiguous, selection.Outcome);
        Assert.Null(selection.Policy);
        Assert.Equal(
            ["PCH", "QDOS"],
            selection.Matches.Select(policy => policy.PrincipalCode));
    }

    [Fact]
    public void TheInjectionOrderOfThePoliciesCannotChangeTheAnswer()
    {
        var qdos = Profile("QDOS", ["Registration:"]);
        var pch = Profile("PCH", ["Registration:"]);
        var document = Readable("Registration: AB12 CDE");

        var forwards = Select(new InstructionExtractionPolicySelector([qdos, pch]), document);
        var backwards = Select(new InstructionExtractionPolicySelector([pch, qdos]), document);

        Assert.Equal(forwards.Outcome, backwards.Outcome);
        Assert.Equal(
            forwards.Matches.Select(policy => policy.PrincipalCode),
            backwards.Matches.Select(policy => policy.PrincipalCode));
    }

    [Fact]
    public void APolicyWithoutADocumentProfileIsNeverSelectedFromContent()
    {
        // A route-only policy stays reachable through an established route and
        // is invisible here; that is the whole distinction the interface makes.
        var selector = new InstructionExtractionPolicySelector([new RouteOnlyPolicy()]);

        Assert.Equal(
            InstructionPolicySelectionOutcome.NotApplicable,
            Select(selector, Readable("anything at all")).Outcome);
    }

    [Fact]
    public void AnUnreadableDocumentSelectsNothing()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QDOS", ["Registration:"])]);

        var unreadable = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Unsupported,
            [new(IntakeEvidenceSource.DocumentContent, "uploaded file", "Registration: AB12 CDE")],
            [],
            [],
            RequiresOcr: false);

        Assert.Equal(
            InstructionPolicySelectionOutcome.NotApplicable,
            Select(selector, unreadable).Outcome);
    }

    [Fact]
    public void ASignatureWithNoRequiredSignalIsRefusedRatherThanMatchingEverything()
    {
        Assert.Throws<ArgumentException>(() =>
            InstructionDocumentSignature.Validate(new("instruction", [], [])));
        Assert.Throws<ArgumentException>(() =>
            InstructionDocumentSignature.Validate(new("instruction", ["  "], [])));
    }

    /// <summary>
    /// The shipped QDOS signature against a real-shaped letter and against a
    /// letter that is emphatically not one: the profile must not claim a
    /// document merely because it mentions a vehicle registration.
    /// </summary>
    [Fact]
    public void TheShippedQdosProfileMatchesAQdosLetterAndNotAnother()
    {
        var selector = new InstructionExtractionPolicySelector(
            [new QdosInstructionExtractionPolicy()]);

        var qdosLetter = Readable(
            "QDOS Assist\nOur Client: Jane Smith\nOur Client’s Vehicle: Ford Focus\n"
            + "Registration: AB12 CDE\nDate of Accident: 01/02/2031");
        Assert.Equal(
            InstructionPolicySelectionOutcome.Selected,
            Select(selector, qdosLetter).Outcome);

        var otherLetter = Readable(
            "Alison Law\nClaimant Name: Jane Smith\nRegistration: AB12 CDE");
        Assert.Equal(
            InstructionPolicySelectionOutcome.NotApplicable,
            Select(selector, otherLetter).Outcome);

        // And the negative signals do their job on a letter that copies the
        // labels wholesale.
        var lookalike = Readable(
            "QDOS style letter\nOur Client’s Vehicle: Ford Focus\nRegistration: AB12 CDE\n"
            + "Exclusive Vehicle Assessors");
        Assert.Equal(
            InstructionPolicySelectionOutcome.NotApplicable,
            Select(selector, lookalike).Outcome);
    }

    /// <summary>
    /// Which apostrophe a letter prints does not decide whether it is
    /// recognised: the shipped signal is written with U+2019 and the typewriter,
    /// left and right quotation marks all select the same profile.
    /// </summary>
    [Theory]
    [InlineData("straight")]
    [InlineData("left")]
    [InlineData("right")]
    public void TheShippedQdosProfileMatchesAQdosLetterWhicheverApostropheItPrints(string form)
    {
        var selector = new InstructionExtractionPolicySelector(
            [new QdosInstructionExtractionPolicy()]);

        var selected = Select(selector, Readable(
            $"QDOS Assist\nOur Client: Jane Smith\nOur Client{Apostrophe(form)}s Vehicle: Ford Focus\n"
            + "Registration: AB12 CDE\nDate of Accident: 01/02/2031"));

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selected.Outcome);
        Assert.Equal("QDOS", selected.Policy!.PrincipalCode);
    }

    [Theory]
    [InlineData("straight")]
    [InlineData("left")]
    [InlineData("right")]
    public void ANegativeSignalStillDisqualifiesAfterTheApostropheFold(string form)
    {
        var selector = new InstructionExtractionPolicySelector(
            [new QdosInstructionExtractionPolicy()]);
        var letter =
            $"QDOS style letter\nOur Client{Apostrophe(form)}s Vehicle: Ford Focus\nRegistration: AB12 CDE";

        Assert.Equal(
            InstructionPolicySelectionOutcome.Selected,
            Select(selector, Readable(letter)).Outcome);
        foreach (var assessor in new[] { "Connexus Vehicle Assessors", "Exclusive Vehicle Assessors" })
        {
            Assert.Equal(
                InstructionPolicySelectionOutcome.NotApplicable,
                Select(selector, Readable($"{letter}\n{assessor}")).Outcome);
        }
    }

    [Fact]
    public void ASignalPrintedStraightMatchesADocumentPrintedCurly()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("X", ["Client's Vehicle"])]);

        Assert.Equal(
            InstructionPolicySelectionOutcome.Selected,
            Select(selector, Readable("Our Client\u2019s Vehicle: Ford Focus")).Outcome);
    }

    [Fact]
    public void TheShippedKbsProfileMatchesAStraightApostropheLetter()
    {
        var selector = new InstructionExtractionPolicySelector(
            [new KbsInstructionExtractionPolicy()]);

        var selected = Select(selector, Readable(
            "KNIGHTSBRIDGE SOLICITORS\nOur Client's Vehicle: Toyota\nRegistration: AB12 CDE"));

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selected.Outcome);
        Assert.Equal("KBS", selected.Policy!.PrincipalCode);
    }

    [Fact]
    public void TheShippedYmlProfileMatchesAStraightApostropheLetter()
    {
        var selector = new InstructionExtractionPolicySelector(
            [new YmlInstructionExtractionPolicy()]);

        var selected = Select(selector, Readable(
            "HD UK NETWORK\nOur Client's Vehicle: Toyota Corolla\nRegistration: AB12 CDE"));

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selected.Outcome);
        Assert.Equal("YML", selected.Policy!.PrincipalCode);
    }

    [Fact]
    public void StructuredFragmentsAreReadForSignalsLikeAnyOtherContent()
    {
        // The reader now reports cells and form fields as their own fragments.
        // A signature signal printed only in a cell is still something the
        // document says, so it must still identify the profile.
        var selector = new InstructionExtractionPolicySelector(
            [Profile("CELL", ["Assessment Instruction", "Claim Number"])]);
        var readResult = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.DocumentContent, "uploaded instruction.docx", "Assessment Instruction"),
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "uploaded instruction.docx, table 1 row 1 column 1",
                    "Claim Number",
                    IntakeSourceLocator.ForCell(1, 1, 1)),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "uploaded instruction.pdf, form field txtClaimRef",
                    "CLM-1",
                    IntakeSourceLocator.ForFormField("txtClaimRef", page: 1))
            ],
            [],
            [],
            RequiresOcr: false);

        var selection = Select(selector, readResult);

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("CELL", selection.Policy!.PrincipalCode);
    }

    [Fact]
    public void QuotedHistoryCannotOverrideTheCurrentInstructionProfile()
    {
        // Current-message identity comes from the reader's existing locator.
        // History remains retained, but cannot turn a current instruction into
        // another principal's report (current-message requirement).
        var selector = new InstructionExtractionPolicySelector(
            [Profile("QUOTED", ["Assessment Instruction"], ["Third Party Engineer"])]);
        var readResult = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message, email body",
                    "Assessment Instruction",
                    IntakeSourceLocator.ForMessagePart(IntakeMessagePart.CurrentBody)),
                new(
                    IntakeEvidenceSource.EmailBody,
                    "message, quoted history",
                    "From: someone " + Environment.NewLine + "Third Party Engineer report attached",
                    IntakeSourceLocator.ForMessagePart(IntakeMessagePart.QuotedHistory))
            ],
            [],
            [],
            RequiresOcr: false);

        var selection = Select(selector, readResult);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("QUOTED", selection.Policy!.PrincipalCode);
        Assert.Equal(IntakeMessagePart.CurrentBody,
            Assert.Single(selection.InstructionContent).Locator!.MessagePart);
    }

    [Fact]
    public void AProfileForAnotherDocumentRoleIsNotSelectedForAnInstruction()
    {
        // The signals match perfectly. The profile describes a third-party
        // report, and this caller is reading an instruction, so it is not a
        // candidate: selection is by signature AND role.
        var selector = new InstructionExtractionPolicySelector(
            [Profile("REPORT", ["Registration:"], documentRole: "third-party-report")]);

        Assert.Equal(
            InstructionPolicySelectionOutcome.NotApplicable,
            Select(selector, Readable("Registration: AB12 CDE")).Outcome);
        Assert.Equal(
            InstructionPolicySelectionOutcome.Selected,
            selector.Select(Readable("Registration: AB12 CDE"), "third-party-report").Outcome);
    }

    [Fact]
    public void AProfileWithVariantsNeedsOneOfThemAndNamesWhichMatched()
    {
        var selector = new InstructionExtractionPolicySelector(
            [Profile("PCH", ["Registration No:"]) with
            {
                Variants =
                [
                    new("pch-performance", new("instruction", ["Performance Car Hire"], [])),
                    new("pch-lawshield", new("instruction", ["Lawshield"], []))
                ]
            }]);

        var performance = Select(selector, Readable(
            "Registration No: AB12CDE\nPerformance Car Hire, Warrington"));

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, performance.Outcome);
        Assert.Equal(["pch-performance"], performance.MatchedVariantKeys);
        Assert.True(performance.MatchedVariantKeys.Count <= 1);
    }

    [Fact]
    public void TwoVariantsOfOneProfileLeaveTheTemplateAmbiguousAndTheProfileSettled()
    {
        // The real PCH footers co-occur: "Performance Car Hire Ltd is an
        // appointed representative of Lawshield UK Ltd". Which template was
        // used is genuinely unknown; WHO the principal is never was, so the
        // profile is selected and the variant is recorded as ambiguous.
        var selector = new InstructionExtractionPolicySelector(
            [Profile("PCH", ["Registration No:"]) with
            {
                Variants =
                [
                    new("pch-performance", new("instruction", ["Performance Car Hire"], [])),
                    new("pch-lawshield", new("instruction", ["Lawshield"], []))
                ]
            }]);

        var selection = Select(selector, Readable(
            "Registration No: AB12CDE\n"
            + "Performance Car Hire Ltd is an appointed representative of Lawshield UK Ltd"));

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal(["pch-lawshield", "pch-performance"], selection.MatchedVariantKeys);
        Assert.True(selection.MatchedVariantKeys.Count > 1);
    }

    [Fact]
    public void AProfileWhoseVariantsAllFailIsNotSelectedOnItsSharedSignalsAlone()
    {
        // An unproved variant matches nothing. The shared labels are not
        // enough on their own, which is the point of recording variants
        // rather than merging them into one broader signature.
        var selector = new InstructionExtractionPolicySelector(
            [Profile("PCH", ["Registration No:"]) with
            {
                Variants =
                [
                    new("pch-performance", new("instruction", ["Performance Car Hire"], []))
                ]
            }]);

        Assert.Equal(
            InstructionPolicySelectionOutcome.NotApplicable,
            Select(selector, Readable("Registration No: AB12CDE\nEverywhen Legal Ltd")).Outcome);
    }

    /// <summary>
    /// The shipped PCH profile against the shapes its own originals carry: the
    /// audit body without a readable footer, one footer, both footers, and the
    /// audit heading whose "Connexus" is not the "Connexus Vehicle Assessors"
    /// negative signal.
    /// </summary>
    [Fact]
    public void TheShippedPchProfileReadsItsOwnAuditBodyAndFooters()
    {
        var selector = new InstructionExtractionPolicySelector(
            [new PchInstructionExtractionPolicy()]);

        var performanceOnly = Select(selector, Readable(
            "URGENT NEW INSTRUCTION (Connexus Audit Report)\nVehicle Make: VOLVO XC90\n"
            + "Registration No: VN20XFC\n"
            + "Performance Car Hire, 1210 Centre Park Square, Warrington, WA1 1RU"));
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, performanceOnly.Outcome);
        Assert.Equal(
            [PchInstructionExtractionPolicy.PerformanceVariantKey],
            performanceOnly.MatchedVariantKeys);
        Assert.True(performanceOnly.MatchedVariantKeys.Count <= 1);

        // The audit body and Performance footer overlap inside PCH, so this
        // stays one selected profile rather than becoming cross-policy
        // ambiguity.
        var auditOnly = Select(selector, Readable(
            "URGENT NEW INSTRUCTION (Connexus Audit Report)\nVehicle Make: MERCEDES-BENZ A 180\n"
            + "Registration No: XS02ANG"));
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, auditOnly.Outcome);
        Assert.Empty(auditOnly.MatchedVariantKeys);
        Assert.True(auditOnly.MatchedVariantKeys.Count <= 1);

        var bothFooters = Select(selector, Readable(
            "URGENT NEW INSTRUCTION (Connexus Audit Report)\nVehicle Make: BMW 220i\n"
            + "Registration No: BD69NJY\n"
            + "Performance Car Hire Limited is an appointed representative of Lawshield UK Ltd"));
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, bothFooters.Outcome);
        Assert.True(bothFooters.MatchedVariantKeys.Count > 1);

        // The assessor firms' own letters share the labels and are not PCH.
        var lookalike = Select(selector, Readable(
            "URGENT NEW INSTRUCTION (Connexus Audit Report)\nVehicle Make: BMW 220i\n"
            + "Registration No: BD69NJY\nPrepared by Connexus Vehicle Assessors"));
        Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable, lookalike.Outcome);
    }

    /// <summary>
    /// The inspection request headed "Total Claims Solutions" names Performance
    /// Car Hire only in its footer, which is a story of its own (#2480): the
    /// body's heading and labels select the profile, and no template variant.
    /// </summary>
    [Fact]
    public void TheShippedPchProfileReadsTheTotalClaimsBodyBesideItsSeparateFooter()
    {
        var selector = new InstructionExtractionPolicySelector(
            [new PchInstructionExtractionPolicy()]);
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.DocumentContent, "pch.DOC",
                    "URGENT NEW INSTRUCTION (Total Claims Solutions)\nVehicle Make: Volkswagen T-roc\n"
                    + "Registration No: CH07TAE"),
                new(IntakeEvidenceSource.DocumentContent, "pch.DOC, header and footer text",
                    "Performance Car Hire, 1210 Centre Park Square, Warrington, WA1 1RU")
            ],
            [],
            [],
            RequiresOcr: false);

        var selection = Select(selector, read);

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("PCH", selection.Policy!.PrincipalCode);
        Assert.Empty(selection.MatchedVariantKeys);
        Assert.Equal("pch.DOC", Assert.Single(selection.InstructionContent).SourceLabel);
    }

    [Fact]
    public void TheShippedQdosAndPchProfilesDoNotClaimEachOthersLetters()
    {
        var selector = new InstructionExtractionPolicySelector(
            [new QdosInstructionExtractionPolicy(), new PchInstructionExtractionPolicy()]);

        var qdosLetter = Select(selector, Readable(
            "QDOS Assist\nOur Client: Jane Smith\nOur Client’s Vehicle: Ford Focus\n"
            + "Registration: AB12 CDE"));
        Assert.Equal("QDOS", qdosLetter.Policy!.PrincipalCode);

        var pchLetter = Select(selector, Readable(
            "Policyholder Name: Jane Smith\nVehicle Make: Ford Focus\n"
            + "Registration No: AB12CDE\nPerformance Car Hire"));
        Assert.Equal("PCH", pchLetter.Policy!.PrincipalCode);
    }

    /// <summary>
    /// Every call the production caller makes names the instruction role;
    /// spelled once here so a test cannot accidentally assert a different one.
    /// </summary>
    private static InstructionPolicySelection Select(
        InstructionExtractionPolicySelector selector,
        IntakeSourceReadResult readResult) =>
        selector.Select(readResult, InstructionDocumentSignature.InstructionRole);

    private static string Apostrophe(string form) => form switch
    {
        "straight" => "'",
        "left" => "\u2018",
        "right" => "\u2019",
        _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
    };

    private static IntakeSourceReadResult Readable(string text) =>
        new(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.DocumentContent, "uploaded instruction.pdf", text)],
            [],
            [],
            RequiresOcr: false);

    internal static StubProfilePolicy Profile(
        string principalCode,
        string[] required,
        string[]? negative = null,
        string documentRole = InstructionDocumentSignature.InstructionRole) =>
        new(principalCode, new(documentRole, required, negative ?? []));

    internal sealed record StubProfilePolicy(
        string PrincipalCode,
        InstructionDocumentSignature Signature)
        : IInstructionExtractionPolicy, IInstructionDocumentProfile
    {
        public string DocumentProfileKey =>
            $"{PrincipalCode.ToLowerInvariant()}_instruction_document";

        public int DocumentProfileVersion => 1;

        public IReadOnlyList<InstructionTemplateVariant> Variants { get; init; } = [];

        public IReadOnlyList<InstructionReviewField> Fields { get; init; } = [];

        /// <summary>
        /// What the command handed the policy as the established principal. The
        /// point of the assertion is that it is the DOCUMENT profile's identity
        /// and never a mail route's.
        /// </summary>
        public EstablishedPrincipalContext? ObservedPrincipalContext { get; private set; }

        public InstructionExtractionResult Extract(
            IntakeSourceReadResult readResult,
            InstructionExtractionTiming timing,
            EstablishedPrincipalContext principalContext)
        {
            ObservedPrincipalContext = principalContext;
            return new(
                InstructionPolicyApplicability.Applicable,
                [],
                Fields,
                // Deliberately no draft: the selector's own tests never assert
                // one, and the analysis command never writes one either.
                null,
                [],
                principalContext.PolicyKey,
                principalContext.PolicyVersion);
        }
    }

    private sealed class RouteOnlyPolicy : IInstructionExtractionPolicy
    {
        public string PrincipalCode => "ROUTE";

        public InstructionExtractionResult Extract(
            IntakeSourceReadResult readResult,
            InstructionExtractionTiming timing,
            EstablishedPrincipalContext principalContext) =>
            throw new NotSupportedException("Not used by these tests.");
    }
}
