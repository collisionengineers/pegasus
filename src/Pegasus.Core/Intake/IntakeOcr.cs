using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Intake;

public static class IntakeOcrOperations
{
    /// <summary>
    /// Every source that arrives with files is OCR'd: a mailbox message, a
    /// manual upload, a Principal API submission. Automation reads retained
    /// bytes that were already read once; it never originates a scan.
    /// </summary>
    public static bool IsEligibleSource(IntakeReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return IsEligibleChannel(receipt.SourceIdentity.Channel);
    }

    /// <inheritdoc cref="IsEligibleSource"/>
    public static bool IsEligibleChannel(IntakeSourceChannel channel) => channel != IntakeSourceChannel.Automation;

    public static Task<IntakeOcrOperation> BeginAsync(
        IIntakeOcrOperationStore store,
        Guid receiptId,
        IntakeAssetRecord asset,
        IReadOnlyList<int> qualifiedPages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(qualifiedPages);

        var pages = qualifiedPages.Distinct().Order().ToArray();
        var operationId = OperationId(receiptId, asset.Id, asset.ContentHash, pages);
        return store.BeginAsync(
            operationId,
            new(
                receiptId,
                asset.Id,
                asset.ContentHash,
                asset.ContentLength,
                pages,
                $"intake-ocr:{operationId:N}"),
            cancellationToken);
    }

    /// <summary>The operation <see cref="BeginAsync"/> recorded for these pages; null when it has not begun.</summary>
    internal static Task<IntakeOcrOperation?> FindAsync(
        IIntakeOcrOperationStore store,
        Guid receiptId,
        IntakeAssetRecord asset,
        IEnumerable<int> qualifiedPages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(asset);
        return store.FindAsync(
            OperationId(receiptId, asset.Id, asset.ContentHash, [.. qualifiedPages.Distinct().Order()]),
            cancellationToken);
    }

    /// <summary>
    /// The reader's label for a retained document: the one its page fragments
    /// and OCR candidates carry, and the one an OCR reading of it must carry
    /// too. The uploaded file itself is <c>uploaded {name}</c>; an attachment
    /// keeps the label the reader gave it.
    /// </summary>
    public static string DocumentLabel(IntakeReceipt receipt, IntakeAssetRecord asset)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(asset);
        return asset.Kind == IntakeAssetKind.Source && asset.Disposition == IntakeAssetDisposition.Source
            ? UploadedSourceLabel(receipt)
            : asset.SourceLabel;
    }

    /// <summary>What the key of every evaluation a completed operation queued starts with.</summary>
    public const string ReevaluationKeyPrefix = "intake-ocr-completed:";

    /// <summary>The key of the one evaluation a completed operation queues.</summary>
    internal static string ReevaluationKey(Guid operationId) => $"{ReevaluationKeyPrefix}{operationId:N}";

    /// <summary>What the key of every evaluation an operation's end queued starts with.</summary>
    public const string SettlementKeyPrefix = "intake-ocr-ended:";

    /// <summary>
    /// The key of the evaluation an operation's end queues. It names the
    /// recorded outcome by the operation's version. A redelivery of a Failed end
    /// records nothing and asks under the same key; a redelivery of an Unknown
    /// end can record its outcome again, and that one has a key of its own.
    /// </summary>
    internal static string SettlementKey(IntakeOcrOperation ended) =>
        FormattableString.Invariant($"{SettlementKeyPrefix}{ended.Id:N}:{ended.Version}");

    /// <summary>Whether a queued evaluation was asked for by an OCR operation, not by staff.</summary>
    public static bool IsReevaluationKey(string operationKey)
    {
        ArgumentNullException.ThrowIfNull(operationKey);
        return operationKey.StartsWith(ReevaluationKeyPrefix, StringComparison.Ordinal)
            || operationKey.StartsWith(SettlementKeyPrefix, StringComparison.Ordinal);
    }

    private static string UploadedSourceLabel(IntakeReceipt receipt) =>
        $"uploaded {Path.GetFileName(receipt.SourceFileName)}";

    internal static IntakeAssetRecord? ResolveQualifiedAsset(
        IntakeReceipt receipt,
        string sourceLabel)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLabel);
        var isUploadedPdf = string.Equals(sourceLabel, UploadedSourceLabel(receipt), StringComparison.Ordinal);
        return receipt.AssetRecords.SingleOrDefault(asset =>
            isUploadedPdf
                ? asset.Kind == IntakeAssetKind.Source && asset.Disposition == IntakeAssetDisposition.Source
                : string.Equals(asset.SourceLabel, sourceLabel, StringComparison.Ordinal));
    }

    private static Guid OperationId(
        Guid receiptId,
        Guid assetId,
        string sourceSha256,
        IReadOnlyList<int> pages)
    {
        var identity = FormattableString.Invariant(
            $"intake-ocr/v1|{receiptId:D}|{assetId:D}|{sourceSha256.ToUpperInvariant()}|{string.Join(',', pages)}");
        return HashIdentity(identity);
    }

    private static Guid HashIdentity(string identity)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(identity), digest);
        return new Guid(digest[..16]);
    }
}

/// <summary>
/// The life of one page-restricted OCR operation.
///
/// <see cref="Unknown"/> is the state that matters. A request that timed out, or
/// whose host restarted between sending and recording, may or may not have
/// reached the provider; saying "failed" would be a guess and re-sending would
/// risk a second charged side effect against the same pages. It stays Unknown
/// until the RECORDED operation is looked up at the provider and the answer is
/// known, and it is never blindly resubmitted.
/// </summary>
public enum IntakeOcrState
{
    Pending,
    Processing,
    Completed,
    RetryScheduled,
    Failed,
    Unknown
}

/// <summary>
/// One page-restricted OCR request, named by the exact immutable source it
/// reads. It names one retained intake asset and never a storage key.
/// </summary>
/// <param name="QualifiedPages">
/// The pages the reader proved need OCR, in ascending order. Never "the whole
/// document": a page whose embedded text was read is not sent, is not charged
/// for and cannot be overwritten by a provider's reading of it.
/// </param>
/// <param name="OperationKey">
/// The caller's idempotency key for this request. One durable operation per
/// key: a replay finds the recorded operation rather than starting a second.
/// </param>
public sealed record IntakeOcrRequest(
    Guid IntakeReceiptId,
    Guid IntakeAssetId,
    string SourceSha256,
    long SourceContentLength,
    IReadOnlyList<int> QualifiedPages,
    string OperationKey)
{
    public static void Validate(IntakeOcrRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IntakeReceiptId == Guid.Empty || request.IntakeAssetId == Guid.Empty)
        {
            throw new ArgumentException(
                "An OCR request names one incoming intake receipt and asset.",
                nameof(request));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceSha256);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.SourceContentLength);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentNullException.ThrowIfNull(request.QualifiedPages);
        if (request.QualifiedPages.Count == 0)
        {
            throw new ArgumentException(
                "An OCR request must name at least one qualified page.",
                nameof(request));
        }

        if (request.QualifiedPages.Any(page => page < 1))
        {
            throw new ArgumentException("Page numbers are one-based.", nameof(request));
        }

        if (request.QualifiedPages.Distinct().Count() != request.QualifiedPages.Count)
        {
            throw new ArgumentException("A page is qualified once.", nameof(request));
        }
    }
}

/// <summary>
/// A bounded region of a page in the provider's own coordinate space, named so
/// that a later reader cannot mistake inches for points.
/// </summary>
public sealed record IntakeOcrBounds(
    double Left,
    double Top,
    double Right,
    double Bottom,
    string Unit);

public sealed record IntakeOcrWord(string Text, double? Confidence, IntakeOcrBounds? Bounds);

public sealed record IntakeOcrLine(
    string Text,
    IntakeOcrBounds? Bounds,
    IReadOnlyList<IntakeOcrWord> Words);

/// <param name="ColumnSpan">How many of the table's columns the cell runs across.</param>
public sealed record IntakeOcrCell(
    int Row,
    int Column,
    string Text,
    IntakeOcrBounds? Bounds,
    int ColumnSpan = 1);

public sealed record IntakeOcrTable(
    int Ordinal,
    int RowCount,
    int ColumnCount,
    IReadOnlyList<IntakeOcrCell> Cells);

/// <summary>
/// One page as the provider read it. The page number is the number in the
/// SOURCE document, not the index within the submitted subset — a page sent
/// alone still comes back as page 7 of its document.
/// </summary>
public sealed record IntakeOcrPage(
    int Number,
    string Text,
    IReadOnlyList<IntakeOcrLine> Lines,
    IReadOnlyList<IntakeOcrTable> Tables);

/// <param name="Retryable">
/// Whether the same request may safely be sent again. A timeout, a throttle and
/// an outage are retryable; a malformed, inconsistent or unusably poor response
/// is not — it fails closed to staff review rather than being asked again in
/// the hope of a different answer.
/// </param>
public sealed record IntakeOcrFailure(
    string Code,
    string Reason,
    bool Retryable,
    TimeSpan? RetryAfter = null);

/// <summary>
/// What the provider returned, with everything needed to say later exactly what
/// was read and by what: the provider's own operation identity, its model and
/// REST API version, the SHA-256 of the response as received, and the page
/// output itself.
/// </summary>
public sealed record IntakeOcrResult(
    IntakeOcrState State,
    string Provider,
    string ModelId,
    string ApiVersion,
    string? ProviderOperationId = null,
    string? ResponseSha256 = null,
    IReadOnlyList<IntakeOcrPage>? Pages = null,
    IntakeOcrFailure? Failure = null)
{
    public IReadOnlyList<IntakeOcrPage> PageResults => Pages ?? [];
}

/// <summary>
/// The provider-neutral OCR boundary. One implementation exists — Azure
/// Document Intelligence <c>prebuilt-layout</c> — and the stream is forbidden a
/// second vendor or runtime; the interface exists so that Core owns what an OCR
/// result MEANS while Infrastructure owns how one is fetched.
/// </summary>
public interface IIntakeOcrProvider
{
    /// <summary>
    /// Submits the qualified pages and waits for the operation within the
    /// caller's bounded attempt. The returned result is Completed, Failed, or
    /// Unknown when the operation was accepted but its outcome could not be
    /// established inside the attempt.
    /// </summary>
    /// <param name="onAccepted">
    /// Invoked with the provider's own identity for the operation the moment
    /// the submission is accepted and BEFORE its result is awaited. This is
    /// what makes an interrupted wait reconcilable: the pages have reached the
    /// provider, and the caller has committed the name to ask about them by.
    /// An implementation that has accepted work must not begin polling without
    /// reporting the identity first.
    /// </param>
    Task<IntakeOcrResult> AnalyzeAsync(
        IntakeOcrRequest request,
        Stream content,
        Func<string, Task> onAccepted,
        CancellationToken cancellationToken);

    /// <summary>
    /// Looks up an operation already recorded as sent, by the provider's own
    /// identity for it. This is the only way out of <see cref="IntakeOcrState.Unknown"/>:
    /// the operation is asked about, never re-sent.
    /// </summary>
    Task<IntakeOcrResult> ReconcileAsync(
        IntakeOcrRequest request,
        string providerOperationId,
        CancellationToken cancellationToken);
}

/// <summary>
/// The durable record of one OCR operation: its identity, its state and, once
/// it completes, the response hash and page output.
/// </summary>
public sealed record IntakeOcrOperation(
    Guid Id,
    Guid IntakeReceiptId,
    Guid IntakeAssetId,
    string SourceSha256,
    long SourceContentLength,
    IReadOnlyList<int> QualifiedPages,
    string OperationKey,
    IntakeOcrState State,
    long Version,
    string? ProviderOperationId = null,
    string? ResponseSha256 = null,
    string? LastError = null,
    DateTimeOffset? RetryAtUtc = null,
    int AttemptCount = 0,
    IReadOnlyList<IntakeOcrPage>? Pages = null,
    DateTimeOffset? SubmitAttemptedAtUtc = null,
    DateTimeOffset? SubmittedAtUtc = null,
    IntakeOcrResult? Result = null,
    bool AnalysisCompleted = false)
{
    public IReadOnlyList<IntakeOcrPage> PageResults => Pages ?? [];

    /// <summary>
    /// Whether a submission was begun for this operation and no outcome for it
    /// was ever recorded. The pages may already have been read and charged for,
    /// which is why such an operation is looked up, or left to a person, and is
    /// never sent again.
    /// </summary>
    public bool SubmissionUnaccountedFor =>
        SubmitAttemptedAtUtc is not null && SubmittedAtUtc is null;

    /// <summary>Whether the operation ended with no text, and runs again only if a person asks.</summary>
    public bool EndedWithoutText =>
        State is IntakeOcrState.Failed or IntakeOcrState.Unknown && Result is null;
}

/// <summary>
/// Persistence for OCR operations, on the storage the foundation froze for
/// C-F02. Identity is written BEFORE any HTTP call, so a host that dies mid-send
/// leaves a recorded operation to reconcile rather than an invisible one to
/// repeat.
/// </summary>
public interface IIntakeOcrOperationStore
{
    /// <summary>
    /// The operation for one durable work item, or null when the row does not
    /// exist. A missing row is a fail-closed condition, never an invitation to
    /// invent a request.
    /// </summary>
    Task<IntakeOcrOperation?> FindAsync(Guid operationId, CancellationToken cancellationToken);

    /// <summary>
    /// An operation whose source has this SHA-256 and whose page output is
    /// retained, whatever state the operation is in now; null when no reading
    /// of those bytes exists. This is how a reader of a filed document finds
    /// the OCR text intake already paid for, by the bytes alone: the Case
    /// document carries the hash even when it no longer names the intake
    /// asset, and the operation may be retrying the work that follows its
    /// reading while the reader asks.
    /// </summary>
    Task<IntakeOcrOperation?> FindCompletedBySourceAsync(
        string sourceSha256,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether an OCR operation that completed, or ended without text, had the
    /// receipt evaluated, and nothing has settled or changed the receipt since. A
    /// Retry OCR and a Re-evaluate change nothing by themselves.
    /// </summary>
    Task<bool> IsReleasedAsync(Guid receiptId, CancellationToken cancellationToken);

    /// <summary>
    /// A person's Retry OCR, carried out by the Worker. Web only re-queues the
    /// paired work item (<see cref="RetryIntakeOcr"/>); Web never changes the
    /// operation. When the Worker then runs a Failed operation whose work item is
    /// no longer Failed, that re-queue is the request. The operation returns to
    /// Pending with a fresh attempt budget, and the resumed operation is returned.
    /// Returns null when no retry was requested (the operation stays terminal).
    /// </summary>
    Task<IntakeOcrOperation?> ResumeRequestedRetryAsync(
        Guid operationId,
        long expectedVersion,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records the operation's identity and its Pending state. Idempotent on the
    /// operation key: a replay returns the recorded operation and starts no
    /// second one.
    /// </summary>
    Task<IntakeOcrOperation> BeginAsync(
        Guid operationId,
        IntakeOcrRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records that a submission is about to be made, and moves the operation
    /// to Processing. Committed BEFORE the request leaves the host and never on
    /// the caller's cancellable token, because its whole purpose is to outlive
    /// the attempt: a host that dies between here and
    /// <see cref="RecordSubmittedAsync"/> leaves a row saying "a submission was
    /// begun and its outcome is unaccounted for", which is what stops the next
    /// delivery sending the same pages again.
    /// </summary>
    Task<IntakeOcrOperation> RecordSubmitAttemptAsync(
        Guid operationId,
        long expectedVersion,
        DateTimeOffset attemptedAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records the provider's own identity for the accepted operation, and when
    /// it accepted it. Its own committed write, made the moment the provider
    /// answers the submission and before the result is polled, so an
    /// interrupted wait leaves something to look the operation up by.
    /// </summary>
    Task<IntakeOcrOperation> RecordSubmittedAsync(
        Guid operationId,
        long expectedVersion,
        string providerOperationId,
        DateTimeOffset submittedAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Stores the response hash, the provider identity and the page output and
    /// makes the operation Completed IN ONE TRANSACTION, so re-analysis never
    /// sees a completed operation whose output is not there yet.
    /// </summary>
    Task<IntakeOcrOperation> CompleteAsync(
        Guid operationId,
        long expectedVersion,
        IntakeOcrResult result,
        CancellationToken cancellationToken);

    Task<IntakeOcrOperation> CompleteAnalysisAsync(
        Guid operationId,
        long expectedVersion,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a non-completing outcome: RetryScheduled with a due time,
    /// Failed, or Unknown.
    ///
    /// A RetryScheduled outcome also clears the unaccounted-for submission,
    /// because Core only ever schedules a safe retry where the pages were NOT
    /// read - the provider refused the submission, the source could not be
    /// opened, or it is the LOOKUP of a named operation being retried. An
    /// uncertain send with nothing to look up becomes Unknown and keeps the
    /// mark.
    /// </summary>
    Task<IntakeOcrOperation> RecordOutcomeAsync(
        Guid operationId,
        long expectedVersion,
        IntakeOcrState state,
        IntakeOcrFailure failure,
        DateTimeOffset? retryAtUtc,
        CancellationToken cancellationToken);
}

public sealed class IntakeOcrOperationConflictException()
    : Exception("The OCR operation changed after it was read.");

/// <summary>
/// The one owner of what an OCR outcome is worth: how long to wait before a
/// safe retry, how many attempts are allowed, and which provider answers are
/// good enough to accept.
/// </summary>
public static class IntakeOcrPolicy
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2)
    ];

    public static int MaximumAttempts => RetryDelays.Length + 1;

    public static TimeSpan? NextAttemptDelay(int attemptCount, IntakeOcrFailure? failure)
    {
        if (attemptCount < 1 || attemptCount >= MaximumAttempts || failure?.Retryable != true)
        {
            return null;
        }

        var delay = RetryDelays[attemptCount - 1];
        return failure.RetryAfter is { } after && after > delay ? after : delay;
    }

    /// <summary>
    /// Whether a completed provider response may be accepted at all.
    ///
    /// A response is refused when it names a page nobody asked for, omits a page
    /// that was asked for, or carries no response hash — each of those means the
    /// output cannot be attributed to the pages it claims to describe. Nothing
    /// here judges a value BY ITS CONFIDENCE: a field is never accepted because
    /// a number was high, and a page is never discarded because a number was
    /// low.
    /// </summary>
    public static IntakeOcrFailure? Validate(IntakeOcrRequest request, IntakeOcrResult result)
    {
        IntakeOcrRequest.Validate(request);
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(result.ResponseSha256))
        {
            return new(
                "ocr_response_unattributable",
                "The provider response carries no content hash, so what was read cannot be evidenced.",
                Retryable: false);
        }

        if (!string.Equals(result.ApiVersion, IntakeOcrProviderIdentity.ApiVersion, StringComparison.Ordinal))
        {
            return new(
                "ocr_api_version_unexpected",
                $"The response was produced by API version '{result.ApiVersion}', not {IntakeOcrProviderIdentity.ApiVersion}.",
                Retryable: false);
        }

        var returned = result.PageResults.Select(page => page.Number).ToArray();
        if (returned.Length != returned.Distinct().Count())
        {
            return new(
                "ocr_pages_inconsistent",
                "The provider returned the same page more than once.",
                Retryable: false);
        }

        var missing = request.QualifiedPages.Except(returned).ToArray();
        if (missing.Length > 0)
        {
            return new(
                "ocr_pages_missing",
                $"The provider returned no output for page(s) {string.Join(", ", missing)}.",
                Retryable: false);
        }

        var unexpected = returned.Except(request.QualifiedPages).ToArray();
        return unexpected.Length > 0
            ? new(
                "ocr_pages_unexpected",
                $"The provider returned page(s) {string.Join(", ", unexpected)} that were not submitted.",
                Retryable: false)
            : null;
    }
}

/// <summary>
/// The one approved OCR boundary, named once. The REST API version is pinned:
/// a response produced by any other version is refused rather than mapped on
/// the assumption that the shape did not change.
/// </summary>
public static class IntakeOcrProviderIdentity
{
    public const string Provider = "azure-document-intelligence";
    public const string ModelId = "prebuilt-layout";
    public const string ApiVersion = "2024-11-30";
}

/// <summary>
/// The typed handler the durable external-work router invokes for an intake OCR
/// work item.
/// </summary>
public interface IProcessIntakeOcr
{
    Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken);
}

/// <summary>
/// One durable attempt at one OCR operation, and the single owner of the order
/// those steps happen in.
///
/// Identity is recorded before the HTTP call; the provider's own operation id is
/// recorded as soon as the provider accepts the work and before its result is
/// awaited; the response hash and the page output are stored atomically with the
/// completion; and only then is the receipt queued to be evaluated again, exactly
/// once, with the OCR text in the place of the scan. A
/// timeout, a throttle or an outage schedules a safe retry. Anything malformed,
/// inconsistent or unattributable fails closed to staff review, and only a
/// receipt whose route waited for the text, or that has another scan OCR read,
/// is evaluated again, without it (<see cref="SettleReceiptAwaitingOcr"/>). An operation whose side effect is uncertain becomes Unknown and is
/// reconciled by asking the provider about the recorded operation — never by
/// sending the pages again.
/// </summary>
public sealed class ProcessIntakeOcr(
    IIntakeOcrOperationStore store,
    IIntakeOcrProvider provider,
    IReadLogicalDocumentVersion documentReader,
    IIntakeMutationStore mutationStore,
    RecordThirdPartyReportReading reportReading,
    IIntakeReceiptQueries receiptQueries,
    TimeProvider timeProvider,
    RecogniseFiledOriginalReport? recogniseOriginalReport = null) : IProcessIntakeOcr
{
    /// <summary>
    /// The automation identity this work runs as. The same one intake
    /// reconciliation uses, read from its owner rather than repeated.
    /// </summary>
    private static readonly ActionActor OcrActor =
        ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId);

    /// <summary>The reason the receipt's history records for the evaluation OCR completion queues.</summary>
    internal const string ReevaluationReason = "OCR completed.";

    /// <summary>The source was neither in Box custody nor held by intake when OCR asked for it.</summary>
    public const string SourceAwaitingCustodyCode = "ocr_source_awaiting_custody";

    /// <summary>The source could not be opened or did not match its recorded hash and length.</summary>
    public const string SourceUnreadableCode = "ocr_source_unreadable";

    public async Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException("An OCR work item identifier is required.", nameof(workItemId));
        }

        var operation = await store.FindAsync(workItemId, cancellationToken)
            ?? throw new InvalidOperationException("The intake OCR operation is unavailable.");

        // Provider completion is not terminal until its analysis is applied.
        if (operation.AnalysisCompleted)
        {
            return;
        }

        // Failed is terminal unless a person re-queued it (Retry OCR).
        if (operation.State == IntakeOcrState.Failed)
        {
            var resumed = await store.ResumeRequestedRetryAsync(operation.Id, operation.Version, cancellationToken);
            if (resumed is null)
            {
                // An earlier delivery may have stopped between recording the
                // end and queueing the evaluation it calls for.
                await SettleAsync(operation, cancellationToken);
                return;
            }

            operation = resumed;
        }

        var receipt = await receiptQueries.GetAsync(operation.IntakeReceiptId, cancellationToken);
        if (receipt is not null && !IntakeOcrOperations.IsEligibleSource(receipt))
        {
            await EndAsync(
                operation,
                IntakeOcrState.Failed,
                new(
                    "ocr_source_ineligible",
                    "OCR is not run for automation sources.",
                    Retryable: false),
                cancellationToken);
            return;
        }

        var asset = receipt?.AssetRecords.SingleOrDefault(record => record.Id == operation.IntakeAssetId);
        var sourceHash = asset?.ContentHash;
        var sourceLength = asset?.ContentLength;
        if (sourceLength != operation.SourceContentLength
            || !string.Equals(sourceHash, operation.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            await EndAsync(
                operation,
                IntakeOcrState.Failed,
                new(
                    "ocr_source_unavailable",
                    "The retained source named by the operation is not available under the hash it was recorded with.",
                    Retryable: false),
                cancellationToken);
            return;
        }

        var request = new IntakeOcrRequest(
            operation.IntakeReceiptId,
            operation.IntakeAssetId,
            operation.SourceSha256,
            operation.SourceContentLength,
            operation.QualifiedPages,
            operation.OperationKey);
        IntakeOcrRequest.Validate(request);

        if (operation.Result is { } retainedResult)
        {
            await ApplyCompletedOutputAsync(operation, receipt, retainedResult, cancellationToken);
            return;
        }

        // An operation already sent is never sent again. It is asked about.
        // Which STATE it is in does not change that: a retry scheduled after a
        // failed wait is still a retry of the LOOKUP, because the pages have
        // already reached the provider and reading them again would be a second
        // charged side effect against the same source.
        if (operation.ProviderOperationId is { } recorded)
        {
            await ApplyAsync(
                operation,
                receipt,
                request,
                await ReconcileAsync(request, recorded, cancellationToken),
                cancellationToken);
            return;
        }

        // A submission was begun for this operation and no outcome for it was
        // ever recorded, and the provider named nothing to ask about. The pages
        // may already have been read and charged for, so it is neither looked
        // up nor repeated: it waits for a person. The mark is committed before
        // the request leaves the host, which is what makes a host that DIED
        // mid-send indistinguishable from one that recorded this itself.
        if (operation.SubmissionUnaccountedFor
            || operation.State is IntakeOcrState.Unknown or IntakeOcrState.Processing)
        {
            await EndAsync(
                operation,
                IntakeOcrState.Unknown,
                new(
                    "ocr_operation_unidentified",
                    "A submission was begun for this operation and the provider returned no identity for it, so it can be neither looked up nor safely repeated.",
                    Retryable: false),
                CancellationToken.None);
            return;
        }

        // The submission advances the recorded operation as it goes - the
        // attempt, then the provider's identity for it - and what it advanced
        // to is what the outcome is written against.
        var attempt = new Attempt(operation);
        var result = await SubmitAsync(attempt, request, cancellationToken);
        await ApplyAsync(attempt.Current, receipt, request, result, cancellationToken);
    }

    /// <summary>
    /// One submission in flight, and the recorded operation as it stands after
    /// the writes that submission has already committed. The provider reports
    /// the accepted identity from inside its own call, so the version the next
    /// write must be optimistic on changes underneath the caller; this is where
    /// that is held rather than guessed.
    /// </summary>
    private sealed class Attempt(IntakeOcrOperation operation)
    {
        public IntakeOcrOperation Current { get; set; } = operation;
    }

    /// <summary>
    /// Opens the exact immutable source through A04 and submits only the
    /// qualified pages. The provider's identity for the operation is recorded as
    /// soon as it is known, so an attempt interrupted after this point is
    /// reconcilable rather than lost.
    /// </summary>
    private async Task<IntakeOcrResult> SubmitAsync(
        Attempt attempt,
        IntakeOcrRequest request,
        CancellationToken cancellationToken)
    {
        LogicalDocumentContent content;
        try
        {
            content = await documentReader.OpenAsync(
                new(
                    OcrActor,
                    DocumentId: null,
                    VersionId: null,
                    IntakeAssetId: request.IntakeAssetId,
                    CaseId: null,
                    IntakeReceiptId: request.IntakeReceiptId,
                    ExpectedSha256: request.SourceSha256,
                    ExpectedContentLength: request.SourceContentLength,
                    BeforeCustody: true),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IntakeCustodyUnavailableException)
        {
            // Neither confirmed Box custody nor the copy intake retained: a
            // cause of its own, so the operation's codes show it apart from a
            // source that could not be read or did not match. Nothing was
            // sent; the same request may safely be made again.
            return Failure(
                SourceAwaitingCustodyCode,
                "The retained source is neither in Box custody nor held by intake yet.",
                retryable: true);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            // Nothing was sent, so nothing is uncertain: the source could not be
            // opened this time and the same request may safely be made again.
            return Failure(
                SourceUnreadableCode,
                "The retained source could not be opened: " + exception.GetType().Name,
                retryable: true);
        }

        // Nothing has been sent yet, and this is the last moment at which that
        // is still true. The attempt is committed, uncancellably, before the
        // request goes out, so the row can always answer the only question that
        // matters after a crash: might these pages already have been read?
        attempt.Current = await store.RecordSubmitAttemptAsync(
            attempt.Current.Id,
            attempt.Current.Version,
            timeProvider.GetUtcNow(),
            CancellationToken.None);

        // The provider's own name for the operation, the moment it accepts the
        // work. Recorded here even if the write that follows fails, so a
        // failure to persist it does not also lose it.
        string? accepted = null;
        async Task OnAcceptedAsync(string providerOperationId)
        {
            accepted = providerOperationId;
            attempt.Current = await store.RecordSubmittedAsync(
                attempt.Current.Id,
                attempt.Current.Version,
                providerOperationId,
                timeProvider.GetUtcNow(),
                CancellationToken.None);
        }

        await using (content)
        {
            try
            {
                return await provider.AnalyzeAsync(
                    request,
                    content.Content,
                    OnAcceptedAsync,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                // The send did not complete, and nothing here knows whether the
                // provider saw it. That is the definition of Unknown, and it is
                // why the request is not simply made again.
                return new(
                    IntakeOcrState.Unknown,
                    IntakeOcrProviderIdentity.Provider,
                    IntakeOcrProviderIdentity.ModelId,
                    IntakeOcrProviderIdentity.ApiVersion,
                    accepted ?? attempt.Current.ProviderOperationId,
                    Failure: new(
                        "ocr_dependency_failure",
                        "The OCR request did not complete: " + exception.GetType().Name,
                        Retryable: true));
            }
        }
    }

    private static IntakeOcrResult Failure(string code, string reason, bool retryable) =>
        new(
            IntakeOcrState.Failed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            Failure: new(code, reason, retryable));

    private async Task<IntakeOcrResult> ReconcileAsync(
        IntakeOcrRequest request,
        string providerOperationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await provider.ReconcileAsync(request, providerOperationId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return new(
                IntakeOcrState.Unknown,
                IntakeOcrProviderIdentity.Provider,
                IntakeOcrProviderIdentity.ModelId,
                IntakeOcrProviderIdentity.ApiVersion,
                providerOperationId,
                Failure: new(
                    "ocr_reconciliation_failure",
                    "The recorded operation could not be looked up: " + exception.GetType().Name,
                    Retryable: true));
        }
    }

    private async Task ApplyAsync(
        IntakeOcrOperation operation,
        IntakeReceipt? receipt,
        IntakeOcrRequest request,
        IntakeOcrResult result,
        CancellationToken cancellationToken)
    {
        var current = operation;

        // Whatever else happens, the provider's identity for the operation is
        // recorded the moment it is known. On the submission path the provider
        // reported it from inside its own call and this has already happened; a
        // reconciliation, and a submission whose identity write did not land,
        // arrive here. Every write below is made on an uncancellable token: an
        // outcome that HAS happened is recorded even as the host shuts down,
        // because the alternative is a row that says nothing about pages that
        // were read.
        if (result.ProviderOperationId is { } providerOperationId
            && !string.Equals(current.ProviderOperationId, providerOperationId, StringComparison.Ordinal))
        {
            current = await store.RecordSubmittedAsync(
                current.Id,
                current.Version,
                providerOperationId,
                timeProvider.GetUtcNow(),
                CancellationToken.None);
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (result.State == IntakeOcrState.Completed)
        {
            var refusal = IntakeOcrPolicy.Validate(request, result);
            if (refusal is not null)
            {
                // Fail closed. A response that cannot be attributed to the pages
                // it claims is not partially accepted: no page output is stored,
                // no candidate is created and staff see the refusal.
                await EndAsync(current, IntakeOcrState.Failed, refusal, CancellationToken.None);
                return;
            }

            current = await store.CompleteAsync(current.Id, current.Version, result, CancellationToken.None);
            await ApplyCompletedOutputAsync(current, receipt, result, cancellationToken);
            return;
        }

        var failure = result.Failure ?? new(
            "ocr_unspecified_failure",
            "The provider returned no usable result and no reason.",
            Retryable: false);
        // An uncertain side effect with no provider identity to look up is the
        // one thing that is never scheduled for another attempt: repeating it
        // would risk reading — and being charged for — the same pages twice,
        // and nothing here can tell whether that has already happened. It waits
        // for a person.
        if (result.State == IntakeOcrState.Unknown && current.ProviderOperationId is null)
        {
            await EndAsync(current, IntakeOcrState.Unknown, failure, CancellationToken.None);
            return;
        }

        // A safe retry is only ever scheduled where the pages were NOT read:
        // the provider refused the submission outright, the source could not be
        // opened, or the operation is named and it is the LOOKUP being retried.
        // Recording it is what clears the unaccounted-for submission, and so
        // what allows the next delivery to send.
        var delay = IntakeOcrPolicy.NextAttemptDelay(current.AttemptCount + 1, failure);
        if (delay is { } retryIn)
        {
            await store.RecordOutcomeAsync(
                current.Id,
                current.Version,
                IntakeOcrState.RetryScheduled,
                failure,
                nowUtc.Add(retryIn),
                CancellationToken.None);
            return;
        }

        // Out of attempts, or not retryable. An uncertain side effect stays
        // Unknown — a person decides what happened to it — while a definite
        // refusal is Failed.
        await EndAsync(
            current,
            result.State == IntakeOcrState.Unknown ? IntakeOcrState.Unknown : IntakeOcrState.Failed,
            failure,
            CancellationToken.None);
    }

    /// <summary>Records an outcome nothing retries, then settles a receipt that waited only for this text.</summary>
    private async Task EndAsync(
        IntakeOcrOperation operation,
        IntakeOcrState state,
        IntakeOcrFailure failure,
        CancellationToken cancellationToken) =>
        await SettleAsync(
            await store.RecordOutcomeAsync(
                operation.Id, operation.Version, state, failure, retryAtUtc: null, cancellationToken),
            cancellationToken);

    private Task SettleAsync(IntakeOcrOperation ended, CancellationToken cancellationToken) =>
        new SettleReceiptAwaitingOcr(store, receiptQueries, mutationStore, timeProvider)
            .ExecuteAsync(ended, cancellationToken);

    /// <summary>
    /// Applies retained output idempotently to the current receipt version.
    ///
    /// The report reader always reads the text: the OCR'd document may be a
    /// third-party engineer report whatever the receipt decided from the
    /// message around it. A receipt still waiting for OCR is then evaluated
    /// again (<see cref="QueueReevaluationAsync"/>); one whose Case was created
    /// or filed from the message has nothing left to identify. Incomplete work
    /// keeps its external work retryable without resubmission.
    /// </summary>
    private async Task ApplyCompletedOutputAsync(
        IntakeOcrOperation operation,
        IntakeReceipt? receipt,
        IntakeOcrResult ocrResult,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        IntakeOcrFailure? failure = null;
        try
        {
            var asset = receipt.AssetRecords.Single(record => record.Id == operation.IntakeAssetId);
            var reading = await reportReading.ExecuteAsync(
                receipt,
                asset,
                IntakeOcrText.ReadResult(
                    IntakeOcrOperations.DocumentLabel(receipt, asset),
                    operation.SourceSha256,
                    ocrResult),
                RecordThirdPartyReportReading.OcrOperationKey(asset, operation.Id),
                Activity.Current,
                cancellationToken);
            if (reading == RecordThirdPartyReportReading.NotRecorded)
            {
                failure = new("ocr_report_reading_incomplete", "The OCR text could not be recorded as a report reading.", Retryable: true);
            }
            else if (!await QueueReevaluationAsync(operation, cancellationToken))
            {
                failure = new("ocr_analysis_incomplete", "The retained OCR result could not be applied to the current receipt.", Retryable: true);
            }

            // The Case already exists when OCR completes: it was created from the
            // message. If it is an Audit still awaiting its original report, the
            // OCR'd document is read for it through the same recognition that
            // fills an Audit from a readable report. A document not yet filed on
            // the Case is asked about again on the retry schedule, without any
            // resubmission.
            if (failure is null && recogniseOriginalReport is not null && receipt.CurrentCaseId is { } caseId)
            {
                var recognition = await recogniseOriginalReport.ExecuteAsync(caseId, receipt, cancellationToken);
                if (recognition == OriginalReportRecognitionResult.AwaitingFiling)
                {
                    failure = new("ocr_recognition_deferred", "The OCR'd document is not yet filed on its Case; recognition runs again.", Retryable: true);
                }
            }
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            failure = new("ocr_analysis_failure", "The retained OCR result could not be analysed: " + exception.GetType().Name, Retryable: true);
        }

        if (failure is null)
        {
            await store.CompleteAnalysisAsync(operation.Id, operation.Version, CancellationToken.None);
            return;
        }

        if (IntakeOcrPolicy.NextAttemptDelay(operation.AttemptCount + 1, failure) is not { } retryIn)
        {
            await EndAsync(operation, IntakeOcrState.Failed, failure, CancellationToken.None);
            return;
        }

        await store.RecordOutcomeAsync(operation.Id, operation.Version, IntakeOcrState.RetryScheduled,
            failure, timeProvider.GetUtcNow().Add(retryIn), CancellationToken.None);
    }

    /// <summary>
    /// Queues the receipt's ordinary re-evaluation, whose decision reads the
    /// OCR text (<see cref="ProcessIntake"/>), when the receipt as it stands now
    /// still waits for OCR, or was left for sorting by an evaluation OCR queued
    /// and is unchanged since, and staff never linked it to a Case: one they linked
    /// and unlinked is theirs to sort. Its Case, once it has one, is never
    /// touched. The store asks again when the evaluation runs
    /// (<see cref="IntakeOcrEvaluationSupersededException"/>). The
    /// operation is the re-evaluation's key, so a retry or a redelivery of the
    /// completion queues nothing more. False when the receipt is being evaluated
    /// or changed at this moment: the completion is applied again on its retry
    /// schedule.
    /// </summary>
    private async Task<bool> QueueReevaluationAsync(
        IntakeOcrOperation operation,
        CancellationToken cancellationToken)
    {
        var receipt = await receiptQueries.GetAsync(operation.IntakeReceiptId, cancellationToken);
        if (receipt is not { CurrentCaseId: null, ManualAssociationVersion: null }
            || receipt.Decision != IntakeDecision.OcrRequired
                && !(receipt is
                    {
                        Decision: IntakeDecision.NeedsSorting,
                        MailRouteDecision.Disposition: MailRouteDisposition.NoMatch
                    }
                    && await store.IsReleasedAsync(receipt.Id, cancellationToken)))
        {
            return true;
        }

        try
        {
            await mutationStore.ScheduleReevaluationAsync(
                new(receipt.Id, receipt.Version, OcrActor, IntakeOcrOperations.ReevaluationKey(operation.Id), ReevaluationReason),
                timeProvider.GetUtcNow(),
                cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IntakeAlreadyEvaluatingException or IntakeVersionConflictException)
        {
            return false;
        }
        catch (Exception exception) when (exception
            is IntakeOperationConflictException
            or IntakeReceiptBecameCaseException
            or IntakeUnidentifiedClosedException)
        {
            // Already queued by an earlier delivery, or settled by staff since.
            return true;
        }
    }
}

/// <summary>
/// Settles a receipt whose OCR ended without text, when its route waited for
/// that text or OCR has read another of its scans: its ordinary evaluation is
/// queued, and decides from what OCR did read once none of the scans can still
/// be read (<see cref="ProcessIntake"/>). Any other receipt stays as its
/// evaluation left it, and so does one staff have linked, now or before.
/// </summary>
public sealed class SettleReceiptAwaitingOcr(
    IIntakeOcrOperationStore operations,
    IIntakeReceiptQueries receiptQueries,
    IIntakeMutationStore mutationStore,
    TimeProvider timeProvider)
{
    private static readonly ActionActor OcrActor =
        ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId);

    /// <summary>For external work the queue gave up on; work that is not OCR has no operation and is left alone.</summary>
    public async Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken)
    {
        if (await operations.FindAsync(workItemId, cancellationToken) is { AnalysisCompleted: false } ended)
        {
            await ExecuteAsync(ended, cancellationToken);
        }
    }

    /// <summary>
    /// A receipt being evaluated or changed at this moment throws, so the queue
    /// delivers the ended operation again.
    /// </summary>
    internal async Task ExecuteAsync(IntakeOcrOperation ended, CancellationToken cancellationToken)
    {
        var receipt = await receiptQueries.GetAsync(ended.IntakeReceiptId, cancellationToken);
        if (receipt is not
            {
                Decision: IntakeDecision.OcrRequired,
                CurrentCaseId: null,
                ManualAssociationVersion: null
            }
            || receipt.MailRouteDecision?.Disposition != MailRouteDisposition.NoMatch
                && !await AnotherScanWasReadAsync(ended, receipt, cancellationToken))
        {
            return;
        }

        try
        {
            await mutationStore.ScheduleReevaluationAsync(
                new(
                    receipt.Id,
                    receipt.Version,
                    OcrActor,
                    IntakeOcrOperations.SettlementKey(ended),
                    // The recorded failure's code is the reason.
                    ended.LastError?.Split(':', 2)[0] ?? ended.State.ToString()),
                timeProvider.GetUtcNow(),
                cancellationToken);
        }
        catch (Exception exception) when (exception
            is IntakeOperationConflictException
            or IntakeReceiptBecameCaseException
            or IntakeUnidentifiedClosedException)
        {
            // Already queued by an earlier delivery, or settled by staff since.
        }
    }

    private async Task<bool> AnotherScanWasReadAsync(
        IntakeOcrOperation ended,
        IntakeReceipt receipt,
        CancellationToken cancellationToken)
    {
        foreach (var label in receipt.ScannedPdfPages
            .Select(candidate => candidate.SourceLabel)
            .Distinct(StringComparer.Ordinal))
        {
            if (IntakeOcrOperations.ResolveQualifiedAsset(receipt, label) is { } scan
                && scan.Id != ended.IntakeAssetId
                && await operations.FindCompletedBySourceAsync(scan.ContentHash, cancellationToken) is not null)
            {
                return true;
            }
        }

        return false;
    }
}
