using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Tests.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Documents;

/// <summary>
/// Recognising the original report among the files a receipt filed on an
/// Audit awaiting it (#901): exactly one recognised file is recorded; none,
/// two or more, or a file that could not be read leave it for staff to mark.
/// </summary>
public sealed class RecogniseFiledOriginalReportTests
{
    private static readonly Guid CaseId = Guid.NewGuid();

    [Fact]
    public async Task TheOneRecognisedFileIsRecordedAsTheOriginalReportByTheSystem()
    {
        var report = Pdf("report.pdf");
        var letter = Pdf("covering-letter.pdf");
        var harness = new Harness(Receipt(Email(), report, letter));
        harness.Reader.Recognise(report);

        var result = await harness.Sut.ExecuteAsync(CaseId, harness.Receipt);

        Assert.Equal(OriginalReportRecognitionResult.Recorded, result);
        var (command, read) = Assert.Single(harness.Store.Recorded);
        Assert.Equal(harness.Store.Filed[report.Id].DocumentOccurrenceId, command.DocumentOccurrenceId);
        Assert.Equal(harness.Store.Filed[report.Id].DocumentVersionId, command.DocumentVersionId);
        Assert.Equal(CaseId, command.CaseId);
        Assert.Equal(harness.Receipt.Id, command.IntakeReceiptId);
        Assert.Equal(ActorKind.SystemWorker, command.Actor.Kind);
        Assert.Equal(OriginalReportRecognitionOperationKey.For(harness.Receipt.Id), command.OperationKey);
        Assert.Equal(OriginalReportReadState.Read, read.State);
        Assert.Equal(harness.Reader.Readings[report.Id], read.Reading);
    }

    [Fact]
    public async Task TheVmgEngineerReportIsRecordedAndTheAuthorityNoteIsNot()
    {
        var report = Pdf("engineer.pdf");
        var estimate = Pdf("estimate.pdf");
        var authority = Pdf("authority.pdf");
        var invoice = Pdf("invoice.pdf");
        var feeInvoice = Pdf("fee-invoice.pdf");
        var photos = Pdf("photos.pdf");
        var harness = new Harness(Receipt(Email(), report, estimate, authority, invoice, feeInvoice, photos));
        foreach (var (asset, text) in new[]
        {
            (report, VmgPack.EngineerReport), (estimate, VmgPack.Estimate), (authority, VmgPack.Authority),
            (invoice, VmgPack.Invoice), (feeInvoice, VmgPack.FeeInvoice), (photos, VmgPack.PhotoReport)
        })
        {
            var input = new IntakeSourceReadResult(IntakeSourceReadStatus.Readable,
                [new(IntakeEvidenceSource.PdfContent, asset.FileName, text)], [], [], RequiresOcr: false);
            if (ThirdPartyReportProfiles.IsRecognisedReport(ThirdPartySourcePage.Read(input)))
            {
                harness.Reader.Recognise(asset);
            }
        }
        var result = await harness.Sut.ExecuteAsync(CaseId, harness.Receipt);
        Assert.Equal(OriginalReportRecognitionResult.Recorded, result);
        Assert.Equal(harness.Store.Filed[report.Id].DocumentOccurrenceId, Assert.Single(harness.Store.Recorded).Command.DocumentOccurrenceId);
        Assert.Equal(6, harness.Reader.Read.Count);
    }

    [Fact]
    public async Task NoRecognisedFileRecordsNothing()
    {
        var harness = new Harness(Receipt(Pdf("report.pdf")));

        Assert.Equal(
            OriginalReportRecognitionResult.NoneRecognised,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);
    }

    [Fact]
    public async Task TwoRecognisedFilesRecordNeitherAndStaffChoose()
    {
        var report = Pdf("report.pdf");
        var supplementary = Pdf("supplementary.pdf");
        var harness = new Harness(Receipt(Email(), report, supplementary));
        harness.Reader.Recognise(report);
        harness.Reader.Recognise(supplementary);

        Assert.Equal(
            OriginalReportRecognitionResult.SeveralRecognised,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);

        // Each is Other for staff to choose between (operator, 11 December 2026).
        var other = Assert.Single(harness.Store.FiledAsOther);
        Assert.Equal(CaseId, other.CaseId);
        Assert.Equal(harness.Receipt.Id, other.IntakeReceiptId);
        Assert.Equal([harness.Store.Filed[report.Id], harness.Store.Filed[supplementary.Id]], other.Reports);
        Assert.Equal(ActorKind.SystemWorker, other.Actor.Kind);
        Assert.Equal(RecogniseFiledOriginalReport.SeveralReportsReason, other.Reason);
    }

    [Fact]
    public async Task EveryRecognisedFileIsReadAndFiledAsOther()
    {
        var first = Pdf("first.pdf");
        var second = Pdf("second.pdf");
        var third = Pdf("third.pdf");
        var letter = Pdf("covering-letter.pdf");
        var harness = new Harness(Receipt(Email(), first, second, third, letter));
        harness.Reader.Recognise(first);
        harness.Reader.Recognise(second);
        harness.Reader.Recognise(third);

        Assert.Equal(
            OriginalReportRecognitionResult.SeveralRecognised,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Equal(4, harness.Reader.Read.Count);
        Assert.Empty(harness.Store.Recorded);
        Assert.Equal(
            [first.Id, second.Id, third.Id],
            Assert.Single(harness.Store.FiledAsOther).Reports.Select(report => report.IntakeAssetId));
    }

    [Fact]
    public async Task SeveralReportsWaitForACaseEditorBeforeTheyAreFiledAsOther()
    {
        var report = Pdf("report.pdf");
        var supplementary = Pdf("supplementary.pdf");
        var harness = new Harness(Receipt(report, supplementary), deferred: true);
        harness.Reader.Recognise(report);
        harness.Reader.Recognise(supplementary);
        harness.Store.Failure = new IntakeDependencyUnavailableException("The Case is being edited.");

        Assert.Equal(
            OriginalReportRecognitionResult.WaitingForEditor,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.FiledAsOther);
        Assert.Equal([new OriginalReportRecognitionDeferral(CaseId, harness.Receipt.Id)], harness.Deferrals.Waiting);
    }

    [Fact]
    public async Task AFileThatCouldNotBeReadRecordsNothingBecauseItMayBeASecondReport()
    {
        var report = Pdf("report.pdf");
        var unread = Pdf("unread.pdf");
        var harness = new Harness(Receipt(Email(), report, unread));
        harness.Reader.Recognise(report);
        harness.Reader.Unavailable(unread);

        Assert.Equal(
            OriginalReportRecognitionResult.Unreadable,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);
    }

    /// <summary>
    /// Intake names an Audit's one outcome-stating attachment as its original
    /// report, but not while a scan waits for OCR; once the scan is read and
    /// is no report, the same rule names it, with its outcome.
    /// </summary>
    [Fact]
    public async Task TheOneOutcomeStatingAttachmentIsTheOriginalOnceTheScanIsRead()
    {
        var (harness, report, _) = AuditWaitingForAScan(scanStates: null);

        Assert.Equal(
            OriginalReportRecognitionResult.Recorded,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        var (command, read) = Assert.Single(harness.Store.Recorded);
        Assert.Equal(harness.Store.Filed[report.Id].DocumentOccurrenceId, command.DocumentOccurrenceId);
        Assert.Equal(OriginalReportReadState.NotRecognised, read.State);
        Assert.NotNull(read.Reading);
        Assert.Equal(AuditAssessmentCode.ToCode(AuditAssessment.TotalLoss), read.Reading.Outcome);
        Assert.Null(read.Reading.Assessor);
        Assert.Equal(report.ContentHash.ToLowerInvariant(), read.Reading.Sha256);
    }

    [Fact]
    public async Task AScanThatAlsoStatesAnOutcomeLeavesTheOriginalToStaff()
    {
        var (harness, _, _) = AuditWaitingForAScan(scanStates: AuditAssessment.Repairable);

        Assert.Equal(
            OriginalReportRecognitionResult.NoneRecognised,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);
    }

    [Fact]
    public async Task AnInspectionFromAnEarlierAuditClassificationNeedsARecognisedReportEvenAfterOcr()
    {
        var (harness, _, _) = AuditWaitingForAScan(scanStates: null);
        harness.Store.IsStandaloneAudit = false;

        Assert.Equal(
            OriginalReportRecognitionResult.NoneRecognised,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);
    }

    [Fact]
    public async Task AnOutcomeStatingAttachmentIsNotNamedWhereIntakeWaitedForNoScan()
    {
        var (waiting, _, _) = AuditWaitingForAScan(scanStates: null);
        var harness = new Harness(waiting.Receipt with { OcrCandidates = [] });
        foreach (var (assetId, outcome) in waiting.Reader.Stated)
        {
            harness.Reader.Stated[assetId] = outcome;
        }

        Assert.Equal(
            OriginalReportRecognitionResult.NoneRecognised,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);
    }

    /// <summary>
    /// The receipt that created an Audit, its message's instruction, one
    /// attachment stating Total loss and a scan intake waited for, none of
    /// them a known report. The report also gave intake the Case's mileage,
    /// as a QDOS companion report does, which does not make it an instruction.
    /// </summary>
    private static (Harness Harness, IntakeAssetRecord Report, IntakeAssetRecord Scan) AuditWaitingForAScan(
        AuditAssessment? scanStates)
    {
        var instruction = Pdf("instruction.pdf");
        var report = Pdf("report.pdf");
        var scan = Pdf("scan.pdf");
        var receipt = Receipt(Email(), instruction, report, scan) with
        {
            AcceptedCaseId = CaseId,
            ManualLinkedCaseId = null,
            ManualAssociationVersion = null,
            MailClassificationDecision = MailClassificationResult.Classified(
                MailCategory.NewInstruction, [], "An Audit request.", "principal_mail_classification", 13,
                CaseType.Audit),
            OcrCandidates = [new("scan.pdf", 1)],
            Fields =
            [
                new(
                    "Vehicle registration",
                    "AB12CDE",
                    [new("AB12CDE", IntakeEvidenceSource.PdfContent, "instruction.pdf, page 1")],
                    false,
                    false),
                new(
                    "Vehicle mileage",
                    "72850",
                    [new("72850", IntakeEvidenceSource.PdfContent, "report.pdf, page 1")],
                    false,
                    false)
            ]
        };
        var harness = new Harness(receipt);
        harness.Reader.Stated[report.Id] = AuditAssessment.TotalLoss;
        if (scanStates is { } outcome)
        {
            harness.Reader.Stated[scan.Id] = outcome;
        }

        return (harness, report, scan);
    }

    [Fact]
    public async Task TheMessageAndItsPhotographsAreNeverRead()
    {
        var email = Email();
        var photograph = new IntakeAssetRecord(
            Guid.NewGuid(), "photo.jpg", "photo.jpg", "image/jpeg",
            IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment,
            10, new string('b', 64), "photo-key", null, null, 1600, 1200);
        var report = Pdf("report.pdf");
        var harness = new Harness(Receipt(email, photograph, report));
        harness.Reader.Recognise(report);

        await harness.Sut.ExecuteAsync(CaseId, harness.Receipt);

        Assert.Equal([report.Id], harness.Store.AskedFor);
        Assert.Equal([report.Id], harness.Reader.Read);
    }

    [Fact]
    public async Task NothingIsReadWhenTheCaseDoesNotAwaitItsReport()
    {
        var report = Pdf("report.pdf");
        var harness = new Harness(Receipt(report), awaiting: false);
        harness.Reader.Recognise(report);

        Assert.Equal(
            OriginalReportRecognitionResult.NotApplicable,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Reader.Read);
        Assert.Empty(harness.Store.Recorded);
    }

    [Fact]
    public async Task AReceiptWithOnlyAMessageAsksNothingOfTheCase()
    {
        var harness = new Harness(Receipt(Email()));

        Assert.Equal(
            OriginalReportRecognitionResult.NotApplicable,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Null(harness.Store.AskedFor);
    }

    [Fact]
    public async Task ACaseEditorDefersTheRecordingForARetry()
    {
        var report = Pdf("report.pdf");
        var harness = new Harness(Receipt(report));
        harness.Reader.Recognise(report);
        harness.Store.Failure = new IntakeDependencyUnavailableException("The Case is being edited.");

        await Assert.ThrowsAsync<IntakeDependencyUnavailableException>(
            () => harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
    }

    [Fact]
    public async Task ACaseEditorLeavesTheRecordingWaitingInsteadOfFailingTheFiling()
    {
        // #1981: the filing that found the report neither fails nor waits.
        var report = Pdf("report.pdf");
        var harness = new Harness(Receipt(report), deferred: true);
        harness.Reader.Recognise(report);
        harness.Store.Failure = new IntakeDependencyUnavailableException("The Case is being edited.");

        Assert.Equal(
            OriginalReportRecognitionResult.WaitingForEditor,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Store.Recorded);
        Assert.Equal([new OriginalReportRecognitionDeferral(CaseId, harness.Receipt.Id)], harness.Deferrals.Waiting);
    }

    [Fact]
    public async Task AWaitingRecordingIsRecordedOnceTheEditorLetsGo()
    {
        var report = Pdf("report.pdf");
        var harness = new Harness(Receipt(report), deferred: true);
        harness.Reader.Recognise(report);
        harness.Store.Failure = new IntakeDependencyUnavailableException("The Case is being edited.");
        await harness.Sut.ExecuteAsync(CaseId, harness.Receipt);
        var retry = new RetryDeferredOriginalReportRecognition(
            harness.Deferrals, new SingleReceipt(harness.Receipt), harness.Sut);

        Assert.Equal(new RetryDeferredOriginalReportRecognitionResult(1, 0, 1, 0), await retry.ExecuteAsync(50));
        Assert.Single(harness.Deferrals.Waiting);

        harness.Store.Failure = null;
        Assert.Equal(new RetryDeferredOriginalReportRecognitionResult(1, 1, 0, 0), await retry.ExecuteAsync(50));
        Assert.Single(harness.Store.Recorded);
        Assert.Empty(harness.Deferrals.Waiting);
        Assert.Equal(new RetryDeferredOriginalReportRecognitionResult(0, 0, 0, 0), await retry.ExecuteAsync(50));
    }

    [Fact]
    public async Task AWaitingRecordingEndsWhenItsReceiptIsGoneOrTheCaseNoLongerAwaitsIt()
    {
        var report = Pdf("report.pdf");
        var gone = new Harness(Receipt(report), deferred: true);
        await gone.Deferrals.RecordAsync(CaseId, gone.Receipt.Id, 0, CancellationToken.None);
        var notAwaiting = new Harness(Receipt(report), awaiting: false, deferred: true);
        await notAwaiting.Deferrals.RecordAsync(CaseId, notAwaiting.Receipt.Id, 0, CancellationToken.None);

        Assert.Equal(
            new RetryDeferredOriginalReportRecognitionResult(1, 1, 0, 0),
            await new RetryDeferredOriginalReportRecognition(gone.Deferrals, new SingleReceipt(null), gone.Sut)
                .ExecuteAsync(50));
        Assert.Equal(
            new RetryDeferredOriginalReportRecognitionResult(1, 1, 0, 0),
            await new RetryDeferredOriginalReportRecognition(
                    notAwaiting.Deferrals, new SingleReceipt(notAwaiting.Receipt), notAwaiting.Sut)
                .ExecuteAsync(50));
        Assert.Empty(gone.Deferrals.Waiting);
        Assert.Empty(notAwaiting.Deferrals.Waiting);
    }

    [Fact]
    public async Task AnUnfiledCandidateOnACaseThatAwaitsItsReportIsAwaitingFiling()
    {
        var report = Pdf("report.pdf");
        var harness = new Harness(Receipt(report));
        harness.Store.AnythingFiled = false;
        harness.Reader.Recognise(report);

        Assert.Equal(
            OriginalReportRecognitionResult.AwaitingFiling,
            await harness.Sut.ExecuteAsync(CaseId, harness.Receipt));
        Assert.Empty(harness.Reader.Read);
        Assert.Empty(harness.Store.Recorded);
    }

    private static IntakeAssetRecord Email() => new(
        Guid.NewGuid(), "source", "message.eml", "message/rfc822",
        IntakeAssetKind.Source, IntakeAssetDisposition.Source,
        10, new string('c', 64), "message-key", null, null, null, null);

    private static IntakeAssetRecord Pdf(string fileName) => new(
        Guid.NewGuid(), fileName, fileName, "application/pdf",
        IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment,
        10, new string('d', 64), $"{fileName}-key", null, null, null, null);

    private static IntakeReceipt Receipt(params IntakeAssetRecord[] assets)
    {
        var id = Guid.NewGuid();
        var source = assets[0];
        return new(
            id,
            source.FileName,
            source.MediaType,
            source.ContentLength,
            source.ContentHash,
            new IntakeSourceIdentity(IntakeSourceChannel.Mailbox, id.ToString("N")),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            IntakeDecision.NeedsSorting,
            "Associated with the Case.",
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
            assets,
            ManualLinkedCaseId: CaseId,
            ManualAssociationVersion: 0,
            ManualAssociationActorKind: ActorKind.SystemWorker);
    }

    private sealed class Harness
    {
        public Harness(IntakeReceipt receipt, bool awaiting = true, bool deferred = false)
        {
            Receipt = receipt;
            Store = new(awaiting);
            Sut = new RecogniseFiledOriginalReport(Store, Reader, deferred ? Deferrals : null);
        }

        public IntakeReceipt Receipt { get; }
        public RecordingDeferrals Deferrals { get; } = new();
        public RecordingStore Store { get; }
        public RecordingReader Reader { get; } = new();
        public RecogniseFiledOriginalReport Sut { get; }
    }

    private sealed class RecordingDeferrals : IOriginalReportRecognitionDeferrals
    {
        public List<OriginalReportRecognitionDeferral> Waiting { get; } = [];

        public Task RecordAsync(Guid caseId, Guid receiptId, long intakeVersion, CancellationToken cancellationToken)
        {
            var deferral = new OriginalReportRecognitionDeferral(caseId, receiptId);
            if (!Waiting.Contains(deferral))
            {
                Waiting.Add(deferral);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OriginalReportRecognitionDeferral>> ListAsync(
            int maximumItems, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OriginalReportRecognitionDeferral>>([.. Waiting.Take(maximumItems)]);

        public Task SettleAsync(OriginalReportRecognitionDeferral deferral, CancellationToken cancellationToken)
        {
            Waiting.Remove(deferral);
            return Task.CompletedTask;
        }
    }

    private sealed class SingleReceipt(IntakeReceipt? receipt) : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(receipt?.Id == id ? receipt : null);
    }

    private sealed class RecordingStore(bool awaiting) : IRecogniseOriginalReportStore
    {
        public Dictionary<Guid, FiledOriginalReportCandidate> Filed { get; } = [];
        public IReadOnlyCollection<Guid>? AskedFor { get; private set; }
        public List<(RecordRecognisedOriginalReport Command, OriginalReportRead Read)> Recorded { get; } = [];
        public Exception? Failure { get; set; }

        /// <summary>Whether the asked-for files are on the Case yet; false models custody still in flight.</summary>
        public bool AnythingFiled { get; set; } = true;
        public bool IsStandaloneAudit { get; set; } = true;

        public Task<FiledOriginalReportCandidates> FindAwaitingCandidatesAsync(
            Guid caseId, Guid receiptId, IReadOnlyCollection<FiledOriginalReportLookup> assets,
            CancellationToken cancellationToken = default)
        {
            AskedFor = assets.Select(asset => asset.IntakeAssetId).ToArray();
            if (!awaiting)
            {
                return Task.FromResult(new FiledOriginalReportCandidates(false, [], IsStandaloneAudit));
            }

            if (!AnythingFiled)
            {
                return Task.FromResult(new FiledOriginalReportCandidates(true, [], IsStandaloneAudit));
            }

            foreach (var asset in assets)
            {
                Filed[asset.IntakeAssetId] = new(asset.IntakeAssetId, Guid.NewGuid(), Guid.NewGuid());
            }

            return Task.FromResult(new FiledOriginalReportCandidates(
                true,
                assets.Select(asset => Filed[asset.IntakeAssetId]).ToArray(), IsStandaloneAudit));
        }

        public Task<OriginalReportRecorded?> RecordRecognisedAsync(
            RecordRecognisedOriginalReport command, OriginalReportRead read,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Recorded.Add((command, read));
            return Task.FromResult<OriginalReportRecorded?>(
                new(command.CaseId, command.DocumentOccurrenceId, "report.pdf", 5));
        }

        public List<FileRecognisedReportsAsOther> FiledAsOther { get; } = [];

        public Task FileRecognisedReportsAsOtherAsync(
            FileRecognisedReportsAsOther command,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            FiledAsOther.Add(command);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingReader : IReadOriginalReport
    {
        private readonly HashSet<Guid> _recognised = [];
        private readonly HashSet<Guid> _unavailable = [];

        public List<Guid> Read { get; } = [];
        public Dictionary<Guid, OriginalReportReading> Readings { get; } = [];

        public void Recognise(IntakeAssetRecord asset)
        {
            _recognised.Add(asset.Id);
            Readings[asset.Id] = new(
                asset.ContentHash, "Connexus Vehicle Assessors", "2026-03-09", "unroadworthy", "repairable", false);
        }

        public void Unavailable(IntakeAssetRecord asset) => _unavailable.Add(asset.Id);

        public Dictionary<Guid, AuditAssessment> Stated { get; } = [];

        public Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
            Guid receiptId, IntakeAssetRecord asset, CancellationToken cancellationToken)
        {
            Read.Add(asset.Id);
            return Task.FromResult(
                _unavailable.Contains(asset.Id) ? new OriginalReportRecognition(OriginalReportRecognitionOutcome.Unavailable)
                : _recognised.Contains(asset.Id)
                    ? new OriginalReportRecognition(OriginalReportRecognitionOutcome.Recognised, Readings[asset.Id])
                    : new OriginalReportRecognition(
                        OriginalReportRecognitionOutcome.NotRecognised,
                        StatedOutcome: Stated.TryGetValue(asset.Id, out var stated) ? stated : null));
        }

        public Task<OriginalReportReading?> ForIntakeAsync(
            Guid receiptId, Guid standaloneAuditEvidenceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRead> ForDocumentAsync(
            ActionActor actor, Guid caseId, Guid occurrenceId, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRead> ForContentAsync(
            string fileName, string mediaType, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
