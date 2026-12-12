using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The one production command for unresolved retained material. It reads the
/// immutable source, decides which provider's instruction it is FROM THE
/// DOCUMENT, records what the document says — and allocates nothing.
/// </summary>
public sealed class AnalyzeRetainedInstructionTests
{
    private static readonly byte[] SourceBytes = Encoding.UTF8.GetBytes(
        "QDOS\nOur Client’s Vehicle: Ford Focus\nRegistration: AB12 CDE");
    private static readonly string SourceHash = Convert.ToHexString(SHA256.HashData(SourceBytes));
    private const string ResponseHash = "bb112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private static readonly DateTimeOffset Now = new(2031, 8, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AMatchingDocumentIsAnalysedAndItsFieldsRecorded()
    {
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Fields =
                [
                    new("Claimant name", "Jane Smith",
                        [new("Jane Smith", IntakeEvidenceSource.PdfContent, "instruction.pdf, page 2")],
                        IsDefaulted: false, HasConflict: false)
                ]
            });

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, result.Outcome);
        Assert.False(result.IsReplay);
        var analysis = Assert.IsType<RetainedInstructionAnalysis>(result.Analysis);
        Assert.Equal(harness.Receipt.Id, analysis.ReceiptId);
        Assert.Equal(harness.SourceAssetId, analysis.IntakeAssetId);
        Assert.Equal(SourceHash, analysis.SourceSha256);

        // The document PROPOSES a principal - as a candidate, never as an
        // allocation or a draft value.
        var principal = Assert.Single(
            analysis.Candidates,
            candidate => candidate.Field == AnalyzeRetainedInstruction.SuggestedPrincipalField);
        Assert.Equal("QDOS", principal.RawValue);
        Assert.Equal(AnalyzeRetainedInstruction.PrincipalPartyRole, principal.PartyRole);
        Assert.Equal(SourceCandidateDisposition.Usable, principal.Disposition);
        Assert.Equal("instruction", principal.DocumentRole);

        var claimant = Assert.Single(
            analysis.Candidates,
            candidate => candidate.Field == "Claimant name");
        Assert.Equal("Jane Smith", claimant.RawValue);
        Assert.Equal("Jane Smith", claimant.NormalizedValue);
        Assert.Equal(SourceCandidateDisposition.Usable, claimant.Disposition);
        // The page lives only inside the fragment's own source label; it is
        // parsed rather than guessed at.
        Assert.Equal(2, claimant.Page);
        Assert.Equal("instruction.pdf, page 2", claimant.SourceLabel);

        // The policy identity recorded is the DOCUMENT profile's, not a mail
        // route's: nothing downstream may mistake this for a route-established
        // principal.
        Assert.Equal("qdos_instruction_document", claimant.PolicyKey);
        var observed = harness.Policies[0].ObservedPrincipalContext;
        Assert.NotNull(observed);
        Assert.Equal("qdos_instruction_document", observed!.PolicyKey);
        Assert.Equal(1, observed.PolicyVersion);
        Assert.Equal("QDOS", observed.PrincipalCode);
        Assert.Equal(1, harness.SourceReader.Reads);
        Assert.Empty(harness.VehicleLookup.Requests);
    }

    [Fact]
    public async Task AFieldTheDocumentDoesNotStateIsRecordedAsMissing()
    {
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Fields = [new("Claim number", null, [], IsDefaulted: false, HasConflict: false)]
            });

        var result = await harness.ExecuteAsync();

        var missing = Assert.Single(
            result.Analysis!.Candidates,
            candidate => candidate.Field == "Claim number");
        Assert.Equal(SourceCandidateDisposition.Missing, missing.Disposition);
        Assert.Null(missing.RawValue);
    }

    [Fact]
    public async Task EveryCandidateOfAConflictingFieldIsRecorded()
    {
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Fields =
                [
                    new("Vehicle registration", null,
                        [
                            new("AB12CDE", IntakeEvidenceSource.PdfContent, "instruction.pdf, page 1"),
                            new("XY34ZZZ", IntakeEvidenceSource.PdfContent, "instruction.pdf, page 3")
                        ],
                        IsDefaulted: false, HasConflict: true)
                ]
            });

        var result = await harness.ExecuteAsync();

        var conflicting = result.Analysis!.Candidates
            .Where(candidate => candidate.Field == "Vehicle registration")
            .OrderBy(candidate => candidate.Occurrence)
            .ToArray();
        Assert.Equal(2, conflicting.Length);
        // Two readings the document itself supports are Ambiguous. Conflicting
        // is reserved for a candidate that contradicts a confirmed fact (C02).
        Assert.All(conflicting, candidate =>
            Assert.Equal(SourceCandidateDisposition.Ambiguous, candidate.Disposition));
        Assert.Equal(["AB12CDE", "XY34ZZZ"], conflicting.Select(candidate => candidate.RawValue));
        Assert.Equal([0, 1], conflicting.Select(candidate => candidate.Occurrence));
        Assert.Equal([1, 3], conflicting.Select(candidate => candidate.Page));
        // Nothing is canonicalized: a normalized value here would make the
        // conflict look resolved.
        Assert.All(conflicting, candidate => Assert.Null(candidate.NormalizedValue));
    }

    [Fact]
    public async Task ADocumentNoProfileRecognisesRecordsAnAnalysisWithNoCandidates()
    {
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["NOT IN THIS DOCUMENT"]));

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.NoProfile, result.Outcome);
        Assert.Empty(result.Analysis!.Candidates);
        Assert.Empty(result.MatchingPrincipalCodes);
    }

    [Fact]
    public async Task TwoMatchingProfilesAreAmbiguousAndBothAreNamed()
    {
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]),
            InstructionExtractionPolicySelectorTests.Profile("PCH", ["Registration:"]));

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.Ambiguous, result.Outcome);
        Assert.Equal(["PCH", "QDOS"], result.MatchingPrincipalCodes);
        Assert.Empty(result.Analysis!.Candidates);
    }

    [Fact]
    public async Task ASourceThatCannotBeOpenedIsReportedRatherThanRecorded()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.Documents.FailToOpen = true;

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.False(result.AwaitingCustody);
        Assert.Null(result.Analysis);
        // Nothing recorded, so the same key can still analyse later rather than
        // replaying a stored failure for ever.
        Assert.Empty(harness.Store.Records);
    }

    [Fact]
    public async Task ASourceAwaitingCustodyIsUnavailableWithItsCauseKept()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.Documents.AwaitingCustody = true;

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.True(result.AwaitingCustody);
        Assert.Null(result.Analysis);
        Assert.Empty(harness.Store.Records);
    }

    /// <summary>
    /// A source that was read but not read COMPLETELY is unavailable, not
    /// extractable.
    ///
    /// Every extraction policy refuses an incomplete reader result by
    /// throwing, so the alternative to this guard is not a
    /// worse answer - it is an unhandled <see cref="ArgumentException"/> leaving
    /// the command, which is what the /Received re-evaluation of a retained
    /// legacy .doc actually did. The document still matched a profile here: the
    /// point is that the command stops BEFORE selection, on the read, and says
    /// why in the reader's own words.
    ///
    /// Nothing is recorded, exactly as for a source that could not be opened,
    /// so a later attempt under the same key still analyses once the reader can
    /// deliver the whole document rather than replaying a stored failure.
    /// </summary>
    [Fact]
    public async Task AnIncompletelyReadSourceIsUnavailableAndRecordsNothing()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.SourceReader.IsIncomplete = true;

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.Null(result.Analysis);
        Assert.Contains("some content may be missing", result.Reason, StringComparison.Ordinal);
        Assert.Empty(harness.Store.Records);

        // The same key analyses once the source reads completely.
        harness.SourceReader.IsIncomplete = false;
        var retry = await harness.ExecuteAsync();
        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, retry.Outcome);
    }

    [Fact]
    public async Task AReceiptWithNoRetainedSourceIsSourceUnavailable()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.SetReceipt(harness.Receipt with { Assets = [] });

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.Empty(harness.Store.Records);
    }

    [Fact]
    public async Task AStaleReceiptVersionIsAConflictAndWritesNothing()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));

        var result = await harness.ExecuteAsync(expectedVersion: harness.Receipt.Version + 1);

        Assert.Equal(RetainedInstructionAnalysisOutcome.Conflict, result.Outcome);
        Assert.Null(result.Analysis);
        Assert.Empty(harness.Store.Records);
    }

    [Fact]
    public async Task AnOperationKeyReusedForADifferentRequestIsAConflict()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        await harness.ExecuteAsync(operationKey: "analysis-1");

        // Same key, different receipt: the key is consumed for one request and
        // never silently rebound to another.
        var other = harness.Receipt with { Id = Guid.NewGuid() };
        harness.Receipts[other.Id] = other;
        var result = await harness.Command.ExecuteAsync(
            new(harness.Actor, other.Id, other.Version, "analysis-1"));

        Assert.Equal(RetainedInstructionAnalysisOutcome.Conflict, result.Outcome);
        Assert.Single(harness.Store.Records);
    }

    [Fact]
    public async Task AReplayReturnsTheStoredAnalysisAndWritesNoDuplicateCandidates()
    {
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Fields =
                [
                    new("Claimant name", "Jane Smith",
                        [new("Jane Smith", IntakeEvidenceSource.PdfContent, "instruction.pdf, page 2")],
                        IsDefaulted: false, HasConflict: false)
                ]
            });

        var first = await harness.ExecuteAsync(operationKey: "analysis-replay");
        var second = await harness.ExecuteAsync(operationKey: "analysis-replay");

        Assert.False(first.IsReplay);
        Assert.True(second.IsReplay);
        Assert.Equal(first.Analysis!.Id, second.Analysis!.Id);
        Assert.Single(harness.Store.Records);
        Assert.Equal(
            first.Analysis.Candidates.Count,
            harness.Store.Records.Single().Candidates.Count);
        // The replay never reaches the source or the extraction at all.
        Assert.Equal(1, harness.Documents.Opens);
    }

    [Fact]
    public async Task TheAnalysisAllocatesNothingAndWritesNoReceiptDecisionOrDraft()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        var before = harness.Receipt;

        var result = await harness.ExecuteAsync();

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, result.Outcome);
        // The receipt is untouched: same decision, same draft, same version,
        // same case association. The command has no port that could change one.
        var after = harness.Receipts[before.Id];
        Assert.Equal(before, after);
        Assert.Null(after.InstructionDraft);
        Assert.Null(after.AcceptedCaseId);
        Assert.Null(after.ManualLinkedCaseId);
        Assert.Null(after.AllocationState);
    }

    /// <summary>
    /// PerformCasework admits exactly Staff and the Automation Actor. Every
    /// other typed actor fails closed in Core, not at a surface that might
    /// forget to ask.
    /// </summary>
    [Fact]
    public async Task ANonStaffNonAutomationActorIsForbidden()
    {
        ActionActor[] forbidden =
        [
            ActionActor.SystemWorker("intake-processing"),
            ActionActor.Principal(Guid.NewGuid())
        ];

        foreach (var actor in forbidden)
        {
            var harness = new Harness(
                InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));

            await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
                harness.Command.ExecuteAsync(
                    new(actor, harness.Receipt.Id, harness.Receipt.Version, "analysis-forbidden")));
            Assert.Empty(harness.Store.Records);
        }
    }

    [Fact]
    public async Task TheAutomationActorMayAnalyseRetainedMaterial()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));

        var result = await harness.Command.ExecuteAsync(
            new(
                ActionActor.Automation("intake-processing"),
                harness.Receipt.Id,
                harness.Receipt.Version,
                "analysis-automation"));

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, result.Outcome);
    }

    [Fact]
    public async Task CompletedOcrIsHashBoundLocatedAndAlwaysReviewOnly()
    {
        var evidence = OcrEvidence(SourceHash);
        var ocrRead = IntakeOcrText.ReadResult("uploaded instruction.pdf", evidence.SourceSha256, evidence.Result);
        var fragment = Assert.Single(ocrRead.Content);
        // The reader's own label shape, so a page number is a page number
        // whoever read the page; the OCR provenance rides in the locator.
        Assert.Equal("uploaded instruction.pdf, page 2", fragment.SourceLabel);
        Assert.Equal(IntakeOcrText.DocumentRole, fragment.Locator!.DocumentRole);
        Assert.Equal(2, fragment.Locator!.Page);
        Assert.Equal(SourceHash, fragment.Locator.Sha256);
        Assert.Contains(ResponseHash, fragment.Locator.Region, StringComparison.Ordinal);
        Assert.Contains("0.42", fragment.Locator.Region, StringComparison.Ordinal);
        Assert.Contains("0.99", fragment.Locator.Region, StringComparison.Ordinal);
        Assert.Contains("\"Confidence\":null", fragment.Locator.Region, StringComparison.Ordinal);
        Assert.Contains("pixel", fragment.Locator.Region, StringComparison.Ordinal);

        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Variants =
                [
                    new("qdos-ocr", new("instruction", ["QDOS"], []))
                ],
                Fields =
                [
                    new("Claimant name", "Jane Smith",
                        [new("Jane Smith", IntakeEvidenceSource.DocumentContent, fragment.SourceLabel, fragment.Locator)],
                        IsDefaulted: false, HasConflict: false),
                    new("Vehicle registration", "O100IOO",
                        [new("O100IOO", IntakeEvidenceSource.DocumentContent, fragment.SourceLabel, fragment.Locator)],
                        IsDefaulted: false, HasConflict: false)
                ]
            });
        harness.SourceReader.OcrCandidates = [new("uploaded instruction.pdf", 2)];
        var actor = ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId);
        var first = await harness.Command.ExecuteAsync(
            new(actor, harness.Receipt.Id, harness.Receipt.Version, "ocr-analysis", harness.SourceAssetId, evidence));
        var replay = await harness.Command.ExecuteAsync(
            new(actor, harness.Receipt.Id, harness.Receipt.Version, "ocr-analysis", harness.SourceAssetId, evidence));

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, first.Outcome);
        Assert.True(replay.IsReplay);
        Assert.Empty(harness.OcrOperations.Begins);
        Assert.All(first.Analysis!.Candidates, candidate =>
            Assert.Equal(SourceCandidateDisposition.Ambiguous, candidate.Disposition));
        Assert.Single(first.Analysis.Candidates,
            candidate => candidate.Field == AnalyzeRetainedInstruction.MatchedTemplateVariantField);
        var claimant = Assert.Single(first.Analysis.Candidates, candidate => candidate.Field == "Claimant name");
        Assert.Equal(SourceHash, claimant.Locator!.Sha256);
        Assert.Equal($"{IntakeOcrProviderIdentity.Provider}/{IntakeOcrProviderIdentity.ModelId}", claimant.ReaderKey);
        Assert.Equal(IntakeOcrProviderIdentity.ApiVersion, claimant.ReaderVersion);
        Assert.Equal(5, harness.VehicleLookup.Requests.Count);
        var attempts = first.Analysis.Candidates
            .Where(candidate => candidate.Field == AnalyzeRetainedInstruction.VehicleLookupAttemptField)
            .OrderBy(candidate => candidate.Occurrence)
            .ToArray();
        Assert.Equal([0, 1, 2, 3, 4], attempts.Select(candidate => candidate.Occurrence));
        Assert.All(attempts, candidate => Assert.Equal(SourceCandidateDisposition.Ambiguous, candidate.Disposition));
        Assert.All(attempts, candidate => Assert.Contains(SourceHash, candidate.SourceLabel, StringComparison.Ordinal));
        Assert.All(attempts, candidate => Assert.Contains(ResponseHash, candidate.SourceLabel, StringComparison.Ordinal));
        var alternative = Assert.Single(first.Analysis.Candidates,
            candidate => candidate.Field == AnalyzeRetainedInstruction.VehicleLookupAlternativeField);
        Assert.Equal("O100IOO", alternative.RawValue);
        Assert.Equal("OI00IOO", alternative.NormalizedValue);
        Assert.Equal(SourceCandidateDisposition.Ambiguous, alternative.Disposition);
        Assert.Equal(1, harness.Documents.Opens);
        Assert.Single(harness.Store.Records);
        Assert.Equal(5, harness.VehicleLookup.Requests.Count);
    }

    [Fact]
    public async Task QualifiedPagesBeginOneStableDurableOperationBeforeAnalysis()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.SourceReader.RequiresOcr = true;
        harness.SourceReader.OcrCandidates =
        [
            new("uploaded instruction.pdf", 3),
            new("uploaded instruction.pdf", 1),
            new("uploaded instruction.pdf", 3)
        ];

        var first = await harness.ExecuteAsync(operationKey: "ocr-needed-1");
        var replay = await harness.ExecuteAsync(operationKey: "ocr-needed-2");

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, first.Outcome);
        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, replay.Outcome);
        Assert.Equal("The qualified source pages are awaiting OCR.", first.Reason);
        Assert.Empty(harness.Store.Records);
        Assert.Equal(2, harness.OcrOperations.Begins.Count);
        var begun = harness.OcrOperations.Begins[0];
        Assert.Equal(begun.OperationId, harness.OcrOperations.Begins[1].OperationId);
        Assert.Equal(begun.Request.OperationKey, harness.OcrOperations.Begins[1].Request.OperationKey);
        Assert.Equal(harness.Receipt.Id, begun.Request.IntakeReceiptId);
        Assert.Equal(harness.SourceAssetId, begun.Request.IntakeAssetId);
        Assert.Equal(SourceHash, begun.Request.SourceSha256);
        Assert.Equal(SourceBytes.LongLength, begun.Request.SourceContentLength);
        Assert.Equal([1, 3], begun.Request.QualifiedPages);
        Assert.Single(harness.OcrOperations.Operations);
    }

    [Fact]
    public async Task AutomationIntakeDoesNotQueueOcr()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.SetReceipt(harness.Receipt with
        {
            SourceIdentity = new(IntakeSourceChannel.Automation, "automation-scan")
        });
        harness.SourceReader.RequiresOcr = true;
        harness.SourceReader.OcrCandidates = [new("uploaded instruction.pdf", 2)];

        var result = await harness.ExecuteAsync(operationKey: "automation-ocr");

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.Equal("OCR is not run for automation sources.", result.Reason);
        Assert.Empty(harness.OcrOperations.Begins);
    }

    [Fact]
    public async Task AutomationIntakeDoesNotAcceptCompletedOcrEvidence()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        harness.SetReceipt(harness.Receipt with
        {
            SourceIdentity = new(IntakeSourceChannel.Automation, "automation-completed-ocr")
        });

        var result = await harness.Command.ExecuteAsync(new(
            ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
            harness.Receipt.Id,
            harness.Receipt.Version,
            "automation-completed-ocr",
            harness.SourceAssetId,
            OcrEvidence(SourceHash)));

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.Equal("OCR is not run for automation sources.", result.Reason);
        Assert.Empty(harness.Store.Records);
        Assert.Equal(0, harness.Documents.Opens);
    }

    [Fact]
    public async Task ScannedAttachmentOcrBindsTheAttachmentAndReanalysisReadsTheIncomingSource()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        var attachmentId = Guid.NewGuid();
        var attachmentHash = new string('b', 64);
        var attachment = new IntakeAssetRecord(
            attachmentId,
            "mail attachment.pdf",
            "instruction.pdf",
            "application/pdf",
            IntakeAssetKind.Attachment,
            IntakeAssetDisposition.Attachment,
            12,
            attachmentHash,
            "storage/attachment",
            null,
            null,
            null,
            null);
        harness.SetReceipt(harness.Receipt with { Assets = [.. harness.Receipt.AssetRecords, attachment] });
        harness.SourceReader.RequiresOcr = true;
        harness.SourceReader.OcrCandidates = [new(attachment.SourceLabel, 2)];

        var queued = await harness.ExecuteAsync(operationKey: "attachment-ocr-queued");

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, queued.Outcome);
        var begun = Assert.Single(harness.OcrOperations.Begins);
        Assert.Equal(attachmentId, begun.Request.IntakeAssetId);
        Assert.Equal(attachmentHash, begun.Request.SourceSha256);
        Assert.Equal([2], begun.Request.QualifiedPages);

        harness.SourceReader.RequiresOcr = false;
        var completed = await harness.Command.ExecuteAsync(new(
            ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
            harness.Receipt.Id,
            harness.Receipt.Version,
            "attachment-ocr-completed",
            attachmentId,
            OcrEvidence(attachmentHash)));

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, completed.Outcome);
        Assert.Equal(harness.SourceAssetId, harness.Documents.LastRequest?.IntakeAssetId);
        // The source is read from the copy intake retained while Box custody is pending.
        Assert.True(harness.Documents.LastRequest?.BeforeCustody);
    }

    [Fact]
    public async Task MultipleScannedSourcesAreRefusedBeforeAnyOcrOperationStarts()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        var attachment = new IntakeAssetRecord(
            Guid.NewGuid(), "mail attachment.pdf", "instruction.pdf", "application/pdf",
            IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, 12,
            new string('b', 64), "storage/attachment", null, null, null, null);
        harness.SetReceipt(harness.Receipt with { Assets = [.. harness.Receipt.AssetRecords, attachment] });
        harness.SourceReader.RequiresOcr = true;
        harness.SourceReader.OcrCandidates =
        [
            new("uploaded instruction.pdf", 1),
            new(attachment.SourceLabel, 1)
        ];

        var result = await harness.ExecuteAsync(operationKey: "multiple-scans");

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.Equal("Instructions with more than one scanned source require staff review.", result.Reason);
        Assert.Empty(harness.OcrOperations.Begins);
    }

    [Fact]
    public void OcrReanalysisKeepsReadableFragmentsOutsideTheQualifiedAttachmentPages()
    {
        var evidence = OcrEvidence(SourceHash);
        var ordinary = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.EmailBody, "message body", "Please see the instruction."),
                new(IntakeEvidenceSource.PdfContent, "mail attachment.pdf, page 1", "Readable page", IntakeSourceLocator.ForPage(1)),
                new(IntakeEvidenceSource.PdfContent, "mail attachment.pdf, page 2", "Stale embedded text", IntakeSourceLocator.ForPage(2))
            ],
            [], [], true,
            OcrCandidates: [new("mail attachment.pdf", 2)],
            ReaderKey: "mimekit/pdfpig",
            ReaderVersion: "1");

        var merged = IntakeOcrText.Merge(
            ordinary,
            "mail attachment.pdf",
            evidence.SourceSha256,
            evidence.QualifiedPages,
            evidence.Result);

        Assert.Contains(merged.Content, fragment => fragment.Text == "Please see the instruction.");
        Assert.Contains(merged.Content, fragment => fragment.Text == "Readable page");
        Assert.DoesNotContain(merged.Content, fragment => fragment.Text == "Stale embedded text");
        Assert.Contains(merged.Content, fragment => fragment.Text == "QDOS Jane Smith");
        Assert.False(merged.RequiresOcr);
        Assert.Empty(merged.ScannedPdfPages);
    }

    [Fact]
    public async Task MixedOcrEvidenceKeepsOrdinaryReaderProvenanceAndDoesNotLookupItsRegistration()
    {
        var evidence = OcrEvidence(SourceHash);
        var ocrFragment = Assert.Single(
            IntakeOcrText.ReadResult("uploaded instruction.pdf", evidence.SourceSha256, evidence.Result).Content);
        var ordinaryLocator = IntakeSourceLocator.ForPage(1);
        var harness = new Harness(
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Fields =
                [
                    new("Claimant name", "Jane Ordinary",
                    [
                        new("Jane Ordinary", IntakeEvidenceSource.EmailBody, "message body", ordinaryLocator),
                        new("Jane Ocr", IntakeEvidenceSource.DocumentContent, ocrFragment.SourceLabel, ocrFragment.Locator)
                    ],
                    IsDefaulted: false, HasConflict: true),
                    new("Vehicle registration", "AB12CDE",
                        [new("AB12CDE", IntakeEvidenceSource.EmailBody, "message body", ordinaryLocator)],
                        IsDefaulted: false, HasConflict: false)
                ]
            });
        harness.SourceReader.OcrCandidates = [new("uploaded instruction.pdf", 2)];

        var result = await harness.Command.ExecuteAsync(new(
            ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
            harness.Receipt.Id,
            harness.Receipt.Version,
            "mixed-ocr",
            harness.SourceAssetId,
            evidence));

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, result.Outcome);
        var ordinary = Assert.Single(result.Analysis!.Candidates, candidate => candidate.RawValue == "Jane Ordinary");
        Assert.Equal("fake_reader", ordinary.ReaderKey);
        Assert.Equal("9", ordinary.ReaderVersion);
        var ocr = Assert.Single(result.Analysis.Candidates, candidate => candidate.RawValue == "Jane Ocr");
        Assert.Equal($"{IntakeOcrProviderIdentity.Provider}/{IntakeOcrProviderIdentity.ModelId}", ocr.ReaderKey);
        Assert.Equal(IntakeOcrProviderIdentity.ApiVersion, ocr.ReaderVersion);
        Assert.Empty(harness.VehicleLookup.Requests);
    }

    [Fact]
    public async Task OcrFromStaffOrWithUnattributableProvenanceRecordsNothing()
    {
        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        var evidence = OcrEvidence(SourceHash);
        var staff = await harness.Command.ExecuteAsync(
            new(harness.Actor, harness.Receipt.Id, harness.Receipt.Version, "staff-ocr", harness.SourceAssetId, evidence));
        var malformed = await harness.Command.ExecuteAsync(
            new(
                ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
                harness.Receipt.Id,
                harness.Receipt.Version,
                "bad-ocr",
                harness.SourceAssetId,
                evidence with { SourceSha256 = new string('0', 64) }));

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, staff.Outcome);
        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, malformed.Outcome);
        Assert.Empty(harness.Store.Records);
        Assert.Equal(0, harness.Documents.Opens);
    }

    [Fact]
    public async Task MalformedOcrIdentityAndPageSetsContributeNothing()
    {
        var valid = OcrEvidence(SourceHash);
        var invalid = new Func<CompletedOcrEvidence, CompletedOcrEvidence>[]
        {
            evidence => evidence with { Result = evidence.Result with { ResponseSha256 = "abcd" } },
            evidence => evidence with { Result = evidence.Result with { ResponseSha256 = new string('g', 64) } },
            evidence => evidence with { Result = evidence.Result with { Provider = "other" } },
            evidence => evidence with { Result = evidence.Result with { ModelId = "other" } },
            evidence => evidence with { Result = evidence.Result with { ApiVersion = "other" } },
            evidence => evidence with { QualifiedPages = [3] },
            evidence => evidence with { QualifiedPages = [2, 2] },
            evidence => evidence with { QualifiedPages = [0] },
            evidence => evidence with
            {
                Result = evidence.Result with
                {
                    Pages = [evidence.Result.PageResults[0] with { Text = " " }]
                }
            }
        };

        var harness = new Harness(InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));
        var actor = ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId);
        for (var index = 0; index < invalid.Length; index++)
        {
            var result = await harness.Command.ExecuteAsync(new(
                actor,
                harness.Receipt.Id,
                harness.Receipt.Version,
                $"invalid-ocr-{index}",
                harness.SourceAssetId,
                invalid[index](valid)));
            Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        }

        Assert.Empty(harness.Store.Records);
        Assert.Equal(0, harness.Documents.Opens);
        Assert.Equal(0, harness.SourceReader.Reads);
    }

    [Fact]
    public async Task ConflictingOrOrdinaryEmbeddedRegistrationReadingsNeverInvokeAlternatives()
    {
        static InstructionExtractionPolicySelectorTests.StubProfilePolicy Profile(bool conflicting) =>
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]) with
            {
                Fields =
                [
                    new("Vehicle registration", null,
                        conflicting
                            ?
                            [
                                new("O100IOO", IntakeEvidenceSource.DocumentContent, "OCR page 2"),
                                new("AB12CDE", IntakeEvidenceSource.DocumentContent, "OCR page 2")
                            ]
                            : [new("O100IOO", IntakeEvidenceSource.DocumentContent, "embedded document")],
                        IsDefaulted: false,
                        HasConflict: conflicting)
                ]
            };

        var ocr = new Harness(Profile(conflicting: true));
        await ocr.Command.ExecuteAsync(new(
            ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
            ocr.Receipt.Id,
            ocr.Receipt.Version,
            "conflicting-ocr",
            ocr.SourceAssetId,
            OcrEvidence(SourceHash)));
        Assert.Empty(ocr.VehicleLookup.Requests);

        var embedded = new Harness(Profile(conflicting: false));
        await embedded.ExecuteAsync(operationKey: "embedded-registration");
        Assert.Empty(embedded.VehicleLookup.Requests);
    }

    [Fact]
    public async Task OrdinaryAnalysisWorksWithoutVehicleLookupComposition()
    {
        var harness = new Harness(
            composeVehicleLookup: false,
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));

        var result = await harness.ExecuteAsync(operationKey: "web-analysis");

        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, result.Outcome);
        Assert.Single(harness.Store.Records);
        Assert.Equal(1, harness.Documents.Opens);
        Assert.Equal(1, harness.SourceReader.Reads);
    }

    [Fact]
    public async Task OcrAnalysisWithoutVehicleLookupCompositionRefusesBeforeOpeningOrWriting()
    {
        var harness = new Harness(
            composeVehicleLookup: false,
            InstructionExtractionPolicySelectorTests.Profile("QDOS", ["QDOS"]));

        var result = await harness.Command.ExecuteAsync(new(
            ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
            harness.Receipt.Id,
            harness.Receipt.Version,
            "worker-not-composed",
            harness.SourceAssetId,
            OcrEvidence(SourceHash)));

        Assert.Equal(RetainedInstructionAnalysisOutcome.SourceUnavailable, result.Outcome);
        Assert.Empty(harness.Store.Records);
        Assert.Equal(0, harness.Documents.Opens);
        Assert.Equal(0, harness.SourceReader.Reads);
        Assert.Empty(harness.VehicleLookup.Requests);
    }

    private static CompletedOcrEvidence OcrEvidence(string sourceHash) => new(
        sourceHash,
        [2],
        new(
            IntakeOcrState.Completed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-operation",
            ResponseHash,
            [
                new(
                    2,
                    "QDOS Jane Smith",
                    [new("QDOS Jane Smith", new(1, 2, 30, 8, "pixel"),
                        [
                            new("QDOS", 0.42, new(1, 2, 8, 8, "pixel")),
                            new("Jane", 0.99, new(9, 2, 18, 8, "pixel")),
                            new("Smith", null, new(19, 2, 30, 8, "pixel"))
                        ])],
                    [new(1, 1, 1, [new(0, 0, "Jane Smith", new(10, 20, 30, 40, "pixel"))])])
            ]));

    [Theory]
    [InlineData("instruction.pdf, page 4", 4)]
    [InlineData("uploaded instruction.pdf", null)]
    [InlineData("instruction.pdf, page x", null)]
    [InlineData("message body, page ", null)]
    public void ThePageIsReadFromTheFragmentLabelOrLeftUnknown(string label, int? expected) =>
        Assert.Equal(expected, AnalyzeRetainedInstruction.PageFrom(label));

    [Fact]
    public void TheLocatorRoundTripsThroughItsOwnEnvelope()
    {
        var json = AnalyzeRetainedInstruction.LocatorJson("instruction.pdf, page 2", 2);

        var (pageLabel, pageNumber, pageLocator) = AnalyzeRetainedInstruction.ReadLocator(json);
        Assert.Equal("instruction.pdf, page 2", pageLabel);
        Assert.Equal(2, pageNumber);
        Assert.Equal(IntakeSourceLocator.ForPage(2), pageLocator);

        var (bodyLabel, bodyPage, bodyLocator) = AnalyzeRetainedInstruction.ReadLocator(
            AnalyzeRetainedInstruction.LocatorJson("message body", null));
        Assert.Equal("message body", bodyLabel);
        Assert.Null(bodyPage);
        Assert.Null(bodyLocator);

        // A structured locator survives the round trip whole: the cell, the form
        // field, the region and the message part are the provenance, and a store
        // that dropped any of them would leave a candidate unlocatable.
        var cell = IntakeSourceLocator.ForCell(2, 3, 4, page: 5, occurrence: 1);
        var (cellLabel, cellPage, cellLocator) = AnalyzeRetainedInstruction.ReadLocator(
            AnalyzeRetainedInstruction.LocatorJson("instruction.docx, table 2 row 3 column 4", null, cell));
        Assert.Equal("instruction.docx, table 2 row 3 column 4", cellLabel);
        Assert.Equal(5, cellPage);
        Assert.Equal(cell, cellLocator);
        Assert.Equal("T2R3C4", cellLocator!.Cell);

        var formField = IntakeSourceLocator.ForFormField("ClaimNumber", page: 1, region: "10.00,20.00,30.00,40.00");
        var (_, _, formLocator) = AnalyzeRetainedInstruction.ReadLocator(
            AnalyzeRetainedInstruction.LocatorJson("instruction.pdf, form field ClaimNumber", null, formField));
        Assert.Equal(formField, formLocator);

        var quoted = IntakeSourceLocator.ForMessagePart(IntakeMessagePart.QuotedHistory, "chars 120-400");
        var (_, _, quotedLocator) = AnalyzeRetainedInstruction.ReadLocator(
            AnalyzeRetainedInstruction.LocatorJson("message, quoted history", null, quoted));
        Assert.Equal(quoted, quotedLocator);

        var quotedJson = AnalyzeRetainedInstruction.LocatorJson(
            "message, quoted history",
            null,
            quoted);
        Assert.Contains("\"Kind\":\"MessagePart\"", quotedJson, StringComparison.Ordinal);
        Assert.Contains("\"MessagePart\":\"QuotedHistory\"", quotedJson, StringComparison.Ordinal);

        var (_, _, legacyNumericLocator) = AnalyzeRetainedInstruction.ReadLocator(
            "{\"Version\":2,\"SourceLabel\":\"legacy\",\"Page\":null,\"Kind\":5,"
            + "\"MessagePart\":3,\"Occurrence\":0}");
        Assert.Equal(quoted with { Region = null }, legacyNumericLocator);
        Assert.Throws<InvalidDataException>(() => AnalyzeRetainedInstruction.ReadLocator(
            "{\"Version\":4,\"SourceLabel\":\"future\",\"Page\":null}"));
    }

    private sealed class Harness
    {
        public Harness(params InstructionExtractionPolicySelectorTests.StubProfilePolicy[] policies)
            : this(true, policies)
        {
        }

        public Harness(
            bool composeVehicleLookup,
            params InstructionExtractionPolicySelectorTests.StubProfilePolicy[] policies)
        {
            SourceAssetId = Guid.NewGuid();
            Receipt = BuildReceipt(SourceAssetId);
            Receipts[Receipt.Id] = Receipt;
            Policies = policies;
            SourceReader = new FakeSourceReader(this);
            Command = new AnalyzeRetainedInstruction(
                new FakeReceiptQueries(Receipts),
                Documents,
                SourceReader,
                new InstructionExtractionPolicySelector(policies),
                Store,
                OcrOperations,
                new FixedTimeProvider(Now),
                composeVehicleLookup ? new VehicleRegistrationCandidateLookup(VehicleLookup) : null);
        }

        public Guid SourceAssetId { get; }

        public IntakeReceipt Receipt { get; private set; }

        public Dictionary<Guid, IntakeReceipt> Receipts { get; } = [];

        public InstructionExtractionPolicySelectorTests.StubProfilePolicy[] Policies { get; }

        public FakeLogicalDocumentReader Documents { get; } = new();

        public FakeAnalysisStore Store { get; } = new();

        public FakeOcrOperationStore OcrOperations { get; } = new();

        public FakeSourceReader SourceReader { get; }

        public FakeVehicleLookup VehicleLookup { get; } = new();

        public AnalyzeRetainedInstruction Command { get; }

        public ActionActor Actor { get; } =
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        public EstablishedPrincipalContext? ObservedPrincipalContext { get; set; }

        public void SetReceipt(IntakeReceipt receipt)
        {
            Receipt = receipt;
            Receipts[receipt.Id] = receipt;
        }

        public Task<AnalyzeRetainedInstructionResult> ExecuteAsync(
            long? expectedVersion = null,
            string operationKey = "analysis-1") =>
            Command.ExecuteAsync(
                new(Actor, Receipt.Id, expectedVersion ?? Receipt.Version, operationKey));
    }

    private static IntakeReceipt BuildReceipt(Guid sourceAssetId) =>
        new(
            Guid.NewGuid(),
            "instruction.pdf",
            "application/pdf",
            SourceBytes.Length,
            SourceHash,
            new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, Guid.NewGuid().ToString("N")),
            Now,
            Now,
            IntakeDecision.NeedsSorting,
            "Recorded by the pipeline.",
            [],
            [],
            null,
            [],
            null,
            null,
            false,
            "intake_source_reader",
            "1",
            null,
            null,
            [
                new IntakeAssetRecord(
                    sourceAssetId,
                    "uploaded source",
                    "instruction.pdf",
                    "application/pdf",
                    IntakeAssetKind.Source,
                    IntakeAssetDisposition.Source,
                    SourceBytes.Length,
                    SourceHash,
                    "storage/0",
                    null,
                    null,
                    null,
                    null)
            ],
            Version: 3);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// Serves the retained asset by identity and refuses a hash or length that
    /// does not match what the caller expected — the reader contract's own
    /// guarantee, stood up here so the command's dependence on it is real.
    /// </summary>
    private sealed class FakeLogicalDocumentReader : IReadLogicalDocumentVersion
    {
        public bool FailToOpen { get; set; }

        /// <summary>Every open is refused as neither in Box custody nor held by intake.</summary>
        public bool AwaitingCustody { get; set; }

        public int Opens { get; private set; }

        public ReadLogicalDocumentVersionRequest? LastRequest { get; private set; }

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Opens++;
            LastRequest = request;
            if (FailToOpen)
            {
                throw new InvalidOperationException("The retained asset is not available.");
            }
            if (AwaitingCustody)
            {
                throw new IntakeCustodyUnavailableException("Neither in custody nor retained.");
            }

            if (!string.Equals(request.ExpectedSha256, SourceHash, StringComparison.OrdinalIgnoreCase)
                || request.ExpectedContentLength != SourceBytes.Length)
            {
                throw new InvalidOperationException("The expected identity does not match.");
            }

            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(SourceBytes, writable: false),
                null,
                null,
                request.IntakeAssetId,
                SourceHash,
                SourceBytes.Length,
                "instruction.pdf",
                "application/pdf"));
        }
    }

    private sealed class FakeSourceReader(Harness harness) : IIntakeSourceReader
    {
        public int Reads { get; private set; }

        /// <summary>
        /// Readable, but only partly read - what the real reader reports for a
        /// legacy Word original whose binary parser returns Partial, or an
        /// e-mail whose attachment could not be processed. The content it did
        /// recover is still returned, which is precisely why the result looks
        /// usable until a policy is handed it.
        /// </summary>
        public bool IsIncomplete { get; set; }

        public bool RequiresOcr { get; set; }

        public IReadOnlyList<ScannedPdfOcrCandidate> OcrCandidates { get; set; } = [];

        public Task<IntakeSourceReadResult> ReadAsync(
            IntakeSource source,
            CancellationToken cancellationToken)
        {
            Reads++;
            _ = harness;
            return Task.FromResult(new IntakeSourceReadResult(
                IntakeSourceReadStatus.Readable,
                [
                    new(
                        IntakeEvidenceSource.PdfContent,
                        "instruction.pdf, page 1",
                        Encoding.UTF8.GetString(source.Content.Span))
                ],
                [],
                IsIncomplete
                    ?
                    [
                        new(
                            "doc-partial-extraction",
                            "instruction.pdf contains structures outside the supported text "
                            + "extraction, so some content may be missing.",
                            IntakeEvidenceSource.DocumentContent)
                    ]
                    : [],
                RequiresOcr,
                OcrCandidates: OcrCandidates,
                IsIncomplete: IsIncomplete,
                ReaderKey: "fake_reader",
                ReaderVersion: "9"));
        }
    }

    private sealed class FakeOcrOperationStore : IIntakeOcrOperationStore
    {
        public List<(Guid OperationId, IntakeOcrRequest Request)> Begins { get; } = [];

        public Dictionary<string, IntakeOcrOperation> Operations { get; } =
            new(StringComparer.Ordinal);

        public Task<IntakeOcrOperation?> FindAsync(
            Guid operationId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IntakeOcrOperation?>(Operations.Values.SingleOrDefault(item => item.Id == operationId));

        public Task<IntakeOcrOperation?> FindCompletedBySourceAsync(
            string sourceSha256,
            CancellationToken cancellationToken) =>
            Task.FromResult(Operations.Values
                .Where(item => item.State == IntakeOcrState.Completed && item.Result is not null
                    && string.Equals(item.SourceSha256, sourceSha256, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Id)
                .FirstOrDefault());

        public Task<IntakeOcrOperation?> ResumeRequestedRetryAsync(
            Guid operationId,
            long expectedVersion,
            CancellationToken cancellationToken) =>
            Task.FromResult<IntakeOcrOperation?>(null);

        public Task<IntakeOcrOperation> BeginAsync(
            Guid operationId,
            IntakeOcrRequest request,
            CancellationToken cancellationToken)
        {
            IntakeOcrRequest.Validate(request);
            Begins.Add((operationId, request));
            if (Operations.TryGetValue(request.OperationKey, out var existing))
            {
                if (existing.Id != operationId
                    || existing.IntakeReceiptId != request.IntakeReceiptId
                    || existing.IntakeAssetId != request.IntakeAssetId
                    || !string.Equals(existing.SourceSha256, request.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    || !existing.QualifiedPages.SequenceEqual(request.QualifiedPages))
                {
                    throw new IntakeOcrOperationConflictException();
                }

                return Task.FromResult(existing);
            }

            var operation = new IntakeOcrOperation(
                operationId,
                request.IntakeReceiptId,
                request.IntakeAssetId,
                request.SourceSha256,
                request.SourceContentLength,
                request.QualifiedPages,
                request.OperationKey,
                IntakeOcrState.Pending,
                Version: 1);
            Operations.Add(request.OperationKey, operation);
            return Task.FromResult(operation);
        }

        public Task<IntakeOcrOperation> RecordSubmitAttemptAsync(Guid operationId, long expectedVersion, DateTimeOffset attemptedAtUtc, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The analysis producer cannot submit OCR.");

        public Task<IntakeOcrOperation> RecordSubmittedAsync(Guid operationId, long expectedVersion, string providerOperationId, DateTimeOffset submittedAtUtc, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The analysis producer cannot submit OCR.");

        public Task<IntakeOcrOperation> CompleteAsync(Guid operationId, long expectedVersion, IntakeOcrResult result, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The analysis producer cannot complete OCR.");

        public Task<IntakeOcrOperation> CompleteAnalysisAsync(Guid operationId, long expectedVersion, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The analysis producer cannot complete OCR.");

        public Task<IntakeOcrOperation> RecordOutcomeAsync(Guid operationId, long expectedVersion, IntakeOcrState state, IntakeOcrFailure failure, DateTimeOffset? retryAtUtc, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The analysis producer cannot record OCR outcomes.");
    }

    public sealed class FakeVehicleLookup : IVehicleLookupAdapter
    {
        public List<string> Requests { get; } = [];

        public Task<VehicleLookupResult> LookupAsync(
            VehicleLookupRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.Registration);
            var current = request.Registration == "OI00IOO";
            return Task.FromResult(new VehicleLookupResult(
                request.Registration,
                current ? VehicleLookupOutcome.Current : VehicleLookupOutcome.NotFound,
                "vehicle-provider",
                "v1",
                $"response-{request.Registration}",
                Now,
                current ? Now : null,
                current ? Now : null,
                current ? new VehicleDetails("Make", "Model", 2026, 1000, "Petrol") : null,
                [],
                null));
        }
    }

    private sealed class FakeAnalysisStore : IRetainedInstructionAnalysisStore
    {
        public List<RetainedInstructionAnalysis> Records { get; } = [];

        public Task<RetainedInstructionAnalysis?> FindByOperationKeyAsync(
            string operationKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Records.FirstOrDefault(item =>
                string.Equals(item.OperationKey, operationKey.Trim(), StringComparison.Ordinal)));

        public Task<(RetainedInstructionAnalysis Analysis, bool IsReplay)> RecordAsync(
            RetainedInstructionAnalysis analysis,
            CancellationToken cancellationToken = default)
        {
            var existing = Records.FirstOrDefault(item =>
                string.Equals(item.OperationKey, analysis.OperationKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (existing.ReceiptId != analysis.ReceiptId
                    || existing.IntakeAssetId != analysis.IntakeAssetId
                    || existing.ExpectedReceiptVersion != analysis.ExpectedReceiptVersion)
                {
                    throw new RetainedInstructionAnalysisConflictException();
                }

                return Task.FromResult((existing, true));
            }

            Records.Add(analysis);
            return Task.FromResult((analysis, false));
        }
    }

    private sealed class FakeReceiptQueries(Dictionary<Guid, IntakeReceipt> receipts)
        : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(receipts.TryGetValue(id, out var receipt) ? receipt : null);
    }
}
