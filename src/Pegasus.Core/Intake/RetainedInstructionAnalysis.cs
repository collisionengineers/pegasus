using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pegasus.Core.Intake;

public enum RetainedInstructionAnalysisOutcome
{
    /// <summary>One profile matched and its candidates were recorded.</summary>
    Analyzed,

    /// <summary>No profile's signature matched the document.</summary>
    NoProfile,

    /// <summary>More than one profile matched; every match is named.</summary>
    Ambiguous,

    /// <summary>The immutable logical source could not be opened or read.</summary>
    SourceUnavailable,

    /// <summary>
    /// The receipt moved under the request, or the operation key was already
    /// used for a different request.
    /// </summary>
    Conflict
}

/// <summary>
/// One field the document states, exactly as recorded: the raw value as
/// printed, the normalized value where the extraction engine canonicalizes one,
/// and the locator that says where it was read. A conflicting field records
/// EVERY competing candidate — the point of the record is to show staff what
/// the document actually says, not to pick for them.
/// </summary>
public sealed record RetainedInstructionCandidate(
    Guid Id,
    string DocumentRole,
    string Field,
    string? PartyRole,
    string? ReferenceRole,
    string? RawValue,
    string? NormalizedValue,
    string? Unit,
    string? Currency,
    string SourceLabel,
    int? Page,
    int Occurrence,
    string ReaderKey,
    string ReaderVersion,
    string PolicyKey,
    string PolicyVersion,
    SourceCandidateDisposition Disposition,
    IntakeSourceLocator? Locator = null);

public sealed record RetainedInstructionAnalysis(
    Guid Id,
    Guid ReceiptId,
    Guid IntakeAssetId,
    string SourceSha256,
    string OperationKey,
    RetainedInstructionAnalysisOutcome Outcome,
    long ExpectedReceiptVersion,
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<RetainedInstructionCandidate> Candidates);

/// <summary>
/// Persistence for the analysis record and its candidates. One analysis row per
/// (receipt, asset, operation key), unique in the database, so a replay can
/// never write a second set of candidates.
/// </summary>
public interface IRetainedInstructionAnalysisStore
{
    /// <summary>
    /// Writes the analysis and its candidates in one serializable transaction,
    /// after probing for an existing row under the same operation key. A row
    /// found under the key for a DIFFERENT receipt, asset or expected receipt
    /// version is a <see cref="RetainedInstructionAnalysisConflictException"/>;
    /// the same request replays and returns the stored analysis unchanged.
    /// </summary>
    Task<(RetainedInstructionAnalysis Analysis, bool IsReplay)> RecordAsync(
        RetainedInstructionAnalysis analysis,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored analysis for an operation key, or null. Read before any
    /// source is opened, so a replay costs no storage read and no extraction.
    /// </summary>
    Task<RetainedInstructionAnalysis?> FindByOperationKeyAsync(
        string operationKey,
        CancellationToken cancellationToken = default);
}

public sealed class RetainedInstructionAnalysisConflictException()
    : Exception("The analysis operation key was already used for a different request.");

/// <summary>
/// Where a recorded candidate was read, as the analysis store keeps it.
/// </summary>
public static class RetainedInstructionLocator
{
    private static readonly JsonSerializerOptions LocatorJsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// The reader records a page only inside the fragment's own source label,
    /// as the trailing <c>", page n"</c>. Parsed here rather than guessed at,
    /// and left null when the label carries no page (an e-mail body, a DOCX,
    /// a synthesized fragment).
    /// </summary>
    public static int? PageFrom(string sourceLabel)
    {
        ArgumentNullException.ThrowIfNull(sourceLabel);
        const string marker = ", page ";
        var index = sourceLabel.LastIndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        var tail = sourceLabel[(index + marker.Length)..];
        return int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var page)
            ? page
            : null;
    }

    /// <summary>
    /// The locator recorded with each candidate. One JSON shape, written here
    /// once, so persistence never invents a second.
    ///
    /// Version 2 carries the structured locator the reader produced — page,
    /// table cell, PDF form field, bounded region, message part and occurrence —
    /// beside the source label version 1 recorded. A version 1 envelope still
    /// reads: its structured half is simply absent, which is the truth about a
    /// candidate recorded before the reader reported structure.
    /// </summary>
    public static string LocatorJson(string sourceLabel, int? page, IntakeSourceLocator? locator = null) =>
        JsonSerializer.Serialize(new LocatorEnvelope(
            locator?.Sha256 is not null || locator?.DocumentRole is not null ? 3 : locator is null ? 1 : 2,
            sourceLabel,
            page ?? locator?.Page,
            locator?.Kind,
            locator?.Table,
            locator?.Row,
            locator?.Column,
            locator?.FormField,
            locator?.Region,
            locator?.MessagePart,
            locator?.Occurrence,
            locator?.Sha256,
            locator?.DocumentRole), LocatorJsonOptions);

    public static (string SourceLabel, int? Page, IntakeSourceLocator? Locator) ReadLocator(string locatorJson)
    {
        var envelope = JsonSerializer.Deserialize<LocatorEnvelope>(locatorJson, LocatorJsonOptions)
            ?? throw new InvalidDataException("The source locator envelope is unreadable.");
        if (envelope.Version is not (1 or 2 or 3))
        {
            throw new InvalidDataException("The source locator envelope version is unsupported.");
        }

        return (envelope.SourceLabel, envelope.Page, ReadLocator(envelope));
    }

    /// <summary>
    /// The stored envelope back as the reader's own locator, or null when the
    /// row carries none. Nothing is invented: a version 1 envelope that recorded
    /// only a page comes back as a page locator, and one that recorded nothing
    /// comes back null.
    /// </summary>
    private static IntakeSourceLocator? ReadLocator(LocatorEnvelope envelope) =>
        envelope.Kind is not { } kind
            ? envelope.Page is { } onlyPage ? IntakeSourceLocator.ForPage(onlyPage) : null
            : new(
                kind,
                envelope.Page,
                envelope.Table,
                envelope.Row,
                envelope.Column,
                envelope.FormField,
                envelope.Region,
                envelope.MessagePart ?? IntakeMessagePart.None,
                envelope.Occurrence ?? 0,
                envelope.Sha256,
                envelope.DocumentRole);

    public sealed record LocatorEnvelope(
        int Version,
        string SourceLabel,
        int? Page,
        IntakeLocatorKind? Kind = null,
        int? Table = null,
        int? Row = null,
        int? Column = null,
        string? FormField = null,
        string? Region = null,
        IntakeMessagePart? MessagePart = null,
        int? Occurrence = null,
        string? Sha256 = null,
        string? DocumentRole = null);
}
