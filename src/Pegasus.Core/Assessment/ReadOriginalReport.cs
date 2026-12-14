using System.Diagnostics;
using System.Security.Cryptography;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Assessment;

/// <summary>
/// Reads one filed original report for the Original report cells
/// (<see cref="OriginalReportPrefillPolicy"/>). Both callers read the report
/// file itself — never the whole e-mail it arrived in, whose instruction
/// letter prints dates and references of its own — and a report that cannot be
/// read yields no reading: the Case is still created and the document still
/// marked, and the cells stay hand-entered.
/// </summary>
public interface IReadOriginalReport
{
    /// <summary>
    /// The standalone Audit's original report as retained at intake, before
    /// the Case files it; null when the receipt holds no such evidence or the
    /// report cannot be read.
    /// </summary>
    Task<OriginalReportReading?> ForIntakeAsync(
        Guid receiptId,
        Guid standaloneAuditEvidenceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// A document already filed on the Case, read as the acting staff member,
    /// with how the reading ended.
    /// </summary>
    Task<OriginalReportRead> ForDocumentAsync(
        ActionActor actor,
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        CancellationToken cancellationToken);

    /// <summary>A file not yet filed, read from the bytes it will be filed with.</summary>
    Task<OriginalReportRead> ForContentAsync(
        string fileName,
        string mediaType,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken);

    /// <summary>
    /// A file retained at intake and filed on a Case, read to learn whether it
    /// is a report Pegasus recognises: exactly one catalogued report signature
    /// matches it. A file whose retained bytes are missing or differ is
    /// <see cref="OriginalReportRecognitionOutcome.Unavailable"/>, so a caller
    /// never mistakes an unread file for one that is not a report.
    /// </summary>
    Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
        Guid receiptId,
        IntakeAssetRecord asset,
        CancellationToken cancellationToken);
}

public enum OriginalReportRecognitionOutcome
{
    Recognised,
    NotRecognised,
    Unavailable
}

/// <param name="Reading">The report's reading when it is recognised; otherwise null.</param>
/// <param name="StatedOutcome">
/// For a file read but not recognised, the one outcome it states as an Audit
/// message's attachment would at intake (<c>repairable</c> or <c>total loss</c>);
/// otherwise null.
/// </param>
public sealed record OriginalReportRecognition(
    OriginalReportRecognitionOutcome Outcome,
    OriginalReportReading? Reading = null,
    AuditAssessment? StatedOutcome = null);

public sealed class ReadOriginalReport(
    IIntakeSourceReader sourceReader,
    IStandaloneAuditEvidenceQueries evidence,
    IIntakeReceiptQueries receipts,
    IIntakeArtifactStore artifacts,
    IGetCaseDocumentMetadata metadata,
    IReadLogicalDocumentVersion documents,
    IIntakeOcrOperationStore ocrOperations,
    TimeProvider timeProvider) : IReadOriginalReport
{
    /// <summary>A report beyond this size is not read; the estimate import's cap.</summary>
    public const int MaximumDocumentBytes = ImportRawEstimate.MaximumDocumentBytes;

    private const string OutcomeTag = "original_report.prefill";

    private const string RecognitionTag = "original_report.recognition";

    public async Task<OriginalReportReading?> ForIntakeAsync(
        Guid receiptId,
        Guid standaloneAuditEvidenceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var recorded = await evidence.GetForReceiptAsync(receiptId, cancellationToken);
            if (recorded is null || recorded.Id != standaloneAuditEvidenceId)
            {
                return Outcome(null, "no_evidence");
            }

            var asset = await receipts.GetAssetAsync(receiptId, recorded.OriginalReportAssetId, cancellationToken);
            if (asset is null || asset.ContentLength is <= 0 or > MaximumDocumentBytes)
            {
                return Outcome(null, "unavailable");
            }

            // The retained intake bytes, not the Case document: at acceptance
            // the Case's custody of the report has not happened yet.
            var content = await artifacts.ReadAsync(asset.StorageKey, cancellationToken);
            return content is { } bytes
                ? await ReadAsync(bytes, asset.FileName, asset.MediaType, asset.ContentHash, receiptId, cancellationToken)
                : Outcome(null, "unavailable");
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return Failed(exception);
        }
    }

    public async Task<OriginalReportRead> ForDocumentAsync(
        ActionActor actor,
        Guid caseId,
        Guid occurrenceId,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var retained = await metadata.ExecuteAsync(new(caseId, occurrenceId, versionId, actor), cancellationToken);
            if (retained is null || retained.VersionId != versionId)
            {
                Outcome(null, "unavailable");
                return OriginalReportRead.FailedForNow;
            }

            if (retained.ContentLength is <= 0 or > MaximumDocumentBytes)
            {
                Outcome(null, "too_large");
                return new(OriginalReportReadState.Unreadable);
            }

            await using var document = await documents.OpenAsync(
                new(actor, retained.DocumentId, retained.VersionId, IntakeAssetId: null,
                    caseId, IntakeReceiptId: null, retained.Sha256, retained.ContentLength),
                cancellationToken);
            // Sized to the length the version states (already bounded above), so the
            // bytes land in one buffer that is read in place; the hash check in
            // ReadAsync still decides whether they are the document.
            using var buffer = new MemoryStream((int)retained.ContentLength);
            await document.Content.CopyToAsync(buffer, cancellationToken);
            return await ReadFiledAsync(
                buffer.GetBuffer().AsMemory(0, (int)buffer.Length), retained.FileName, retained.MediaType, retained.Sha256,
                cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            Failed(exception);
            return OriginalReportRead.FailedForNow;
        }
    }

    public async Task<OriginalReportRead> ForContentAsync(
        string fileName,
        string mediaType,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        if (content.Length is 0 or > MaximumDocumentBytes)
        {
            Outcome(null, "too_large");
            return new(OriginalReportReadState.Unreadable);
        }

        try
        {
            return await ReadFiledAsync(
                content, fileName, mediaType, Convert.ToHexStringLower(SHA256.HashData(content.Span)),
                cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            Failed(exception);
            return OriginalReportRead.FailedForNow;
        }
    }

    /// <summary>One document's reading and how it ended: bytes that are not the document's are read again later.</summary>
    private async Task<OriginalReportRead> ReadFiledAsync(
        ReadOnlyMemory<byte> content,
        string fileName,
        string mediaType,
        string sha256,
        CancellationToken cancellationToken)
    {
        var extracted = await ExtractAsync(content, fileName, mediaType, sha256, Guid.Empty, cancellationToken);
        Outcome(null, extracted.Status);
        return extracted switch
        {
            { Extraction: { } extraction } =>
                new(OriginalReportReadState.Read, OriginalReportPrefillPolicy.Read(extraction, sha256)),
            { Status: StatusNoSignature } => new(OriginalReportReadState.NotRecognised),
            { Status: StatusAwaitingOcr } => new(OriginalReportReadState.AwaitingOcr),
            { Status: StatusNotReadable } => new(OriginalReportReadState.Unreadable),
            _ => OriginalReportRead.FailedForNow
        };
    }

    public async Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
        Guid receiptId,
        IntakeAssetRecord asset,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.ContentLength > MaximumDocumentBytes)
        {
            return Recognition(OriginalReportRecognitionOutcome.NotRecognised, null, "too_large");
        }

        // A fault reading the retained bytes is the caller's to retry: it is
        // not taken here for a file that is not a report.
        var content = await artifacts.ReadAsync(asset.StorageKey, cancellationToken);
        if (content is not { } bytes)
        {
            return Recognition(OriginalReportRecognitionOutcome.Unavailable, null, "unavailable");
        }

        ReadOriginalReportExtraction extracted;
        try
        {
            extracted = await ExtractAsync(
                bytes, asset.FileName, asset.MediaType, asset.ContentHash, receiptId, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            Activity.Current?.SetTag(RecognitionTag + ".failure_type", exception.GetType().Name);
            return Recognition(OriginalReportRecognitionOutcome.NotRecognised, null, "failed");
        }

        return extracted switch
        {
            // Bytes that could not be matched, or a scan whose text has not
            // arrived yet, may still be the report: nothing is decided on them.
            { Status: StatusHashMismatch or StatusAwaitingOcr } =>
                Recognition(OriginalReportRecognitionOutcome.Unavailable, null, extracted.Status),
            { Extraction: { } extraction } => Recognition(
                OriginalReportRecognitionOutcome.Recognised,
                OriginalReportPrefillPolicy.Read(extraction, asset.ContentHash.ToLowerInvariant()),
                extracted.Status),
            _ => Recognition(OriginalReportRecognitionOutcome.NotRecognised, null, extracted.Status)
                with { StatedOutcome = extracted.StatedOutcome }
        };
    }

    private async Task<OriginalReportReading?> ReadAsync(
        ReadOnlyMemory<byte> content,
        string fileName,
        string mediaType,
        string sha256,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var extracted = await ExtractAsync(content, fileName, mediaType, sha256, receiptId, cancellationToken);
        return Outcome(
            extracted switch
            {
                { Extraction: { } extraction } => OriginalReportPrefillPolicy.Read(extraction, sha256),
                // A document no report signature names printed nothing the cells hold.
                { Status: StatusNoSignature } => OriginalReportPrefillPolicy.Read(candidate: null, sha256),
                _ => null
            },
            extracted.Status);
    }

    private const string StatusHashMismatch = "hash_mismatch";
    private const string StatusAwaitingOcr = "awaiting_ocr";
    private const string StatusNotReadable = "not_readable";
    private const string StatusNoSignature = "no_signature";
    private const string StatusRead = "read";

    /// <summary>
    /// The report file alone, read and matched against the report catalogue:
    /// its extraction when exactly one report signature matches, and how the
    /// reading ended.
    /// </summary>
    private async Task<ReadOriginalReportExtraction> ExtractAsync(
        ReadOnlyMemory<byte> content,
        string fileName,
        string mediaType,
        string sha256,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        if (content.Length > MaximumDocumentBytes
            || !string.Equals(
                Convert.ToHexStringLower(SHA256.HashData(content.Span)), sha256, StringComparison.OrdinalIgnoreCase))
        {
            return new(null, StatusHashMismatch);
        }

        // Read as automation, never as the Principal API channel: that reader
        // takes its source for a Principal's JSON request, not a report file.
        var read = await sourceReader.ReadAsync(
            new(fileName, mediaType, content, timeProvider.GetUtcNow(), OriginalReportPrefillPolicy.RecorderId,
                new(IntakeSourceChannel.Automation, $"{OriginalReportPrefillPolicy.RecorderId}:{sha256}")),
            cancellationToken);
        if (read.Status != IntakeSourceReadStatus.Readable)
        {
            return new(null, StatusNotReadable);
        }

        if (read.ScannedPdfPages.Count > 0)
        {
            // A scanned page has no text of its own. Intake OCR'd these very
            // bytes, so the completed reading is found by their hash and merged
            // in. Until it exists the report cannot be read, which is a different
            // fact from "this is not a report".
            var ocr = await ocrOperations.FindCompletedBySourceAsync(sha256, cancellationToken);
            if (ocr?.Result is not { } ocrResult)
            {
                return new(null, StatusAwaitingOcr);
            }

            read = IntakeOcrText.Merge(read, read.ScannedPdfPages[0].SourceLabel, sha256, ocr.QualifiedPages, ocrResult);
        }

        var extraction = ThirdPartyReportExtraction.Extract(
            read,
            new(receiptId, sha256, Occurrence: 0, ReaderVersion: read.ReaderVersion, SourceLabel: fileName));
        return extraction.Candidate is null
            ? new(null, StatusNoSignature, PrincipalMailClassificationPolicy.FileStatedOutcome(read.Content))
            : new(extraction, StatusRead);
    }

    private static OriginalReportReading? Outcome(OriginalReportReading? reading, string outcome)
    {
        Activity.Current?.SetTag(OutcomeTag, outcome);
        return reading;
    }

    private static OriginalReportRecognition Recognition(
        OriginalReportRecognitionOutcome outcome,
        OriginalReportReading? reading,
        string status)
    {
        Activity.Current?.SetTag(RecognitionTag, status);
        return new(outcome, reading);
    }

    private sealed record ReadOriginalReportExtraction(
        ThirdPartyReportExtractionResult? Extraction,
        string Status,
        AuditAssessment? StatedOutcome = null);

    private static OriginalReportReading? Failed(Exception exception)
    {
        Activity.Current?.SetTag(OutcomeTag, "failed");
        Activity.Current?.SetTag(OutcomeTag + ".failure_type", exception.GetType().Name);
        return null;
    }
}
