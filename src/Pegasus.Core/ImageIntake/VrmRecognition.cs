using Pegasus.Core.Identity;

namespace Pegasus.Core.ImageIntake;

/// <summary>
/// The closed recognition outcome taxonomy the operator surface must
/// distinguish: a suggestion, no readable result, a per-image technical
/// failure, and an unusable engine dependency. An empty value is never
/// rendered as success.
/// </summary>
public enum VrmRecognitionOutcomeKind
{
    Suggested,
    NoReadableResult,
    TechnicalFailure,
    Unavailable
}

public sealed record VrmPlateBounds(
    double Left,
    double Top,
    double Right,
    double Bottom);

public sealed record VrmPlateCandidate(
    string PlateText,
    string NormalizedRegistration,
    double Confidence,
    VrmPlateBounds? Bounds);

public sealed record VrmRecognitionResult(
    VrmRecognitionOutcomeKind Kind,
    IReadOnlyList<VrmPlateCandidate> Candidates,
    string EngineKey,
    string EngineVersion,
    string ModelHashes,
    string? FailureCode = null,
    string? FailureReason = null);

/// <summary>
/// The in-process recognition port: image bytes in, a recognition
/// result out. The engine never mutates anything, never uploads an image
/// anywhere, and fails toward abstention rather than a guessed registration.
/// </summary>
public interface IVrmRecognitionEngine
{
    Task<VrmRecognitionResult> RecognizeAsync(
        ReadOnlyMemory<byte> imageBytes,
        CancellationToken cancellationToken);
}

/// <summary>
/// The operator-accepted automatic-action bar (2026-08-03, closing open
/// decision 1 from the full-cohort evaluation run 20260803-092906). An
/// unsure read needs independent confirmation. A linked Case in the same
/// chat can supply that confirmation for a WhatsApp burst.
/// </summary>
public static class VrmRecognitionProvisionalBar
{
    /// <summary>
    /// Minimum supplied candidate confidence for a read the pipeline may act
    /// on without corroboration. Operator-accepted at 0.80 (2026-08-03): with the
    /// accepted match rules the full cohort measured a 3.2% bounded
    /// genuine-misread rate among suggestions at five times the coverage of
    /// 0.90; third-party reads in multi-vehicle photos account for the rest
    /// and ambiguity always abstains.
    /// </summary>
    public const double MinimumAutomaticConfidence = 0.80;

    /// <summary>
    /// Automatic registration additionally requires exactly one distinct
    /// normalised VRM across every accepted read for the receipt or group.
    /// </summary>
    public const int RequiredDistinctRegistrations = 1;

    /// <summary>
    /// The registration a recognition result offers automation: a suggested
    /// read at or above <see cref="MinimumAutomaticConfidence"/>; otherwise null.
    /// </summary>
    public static string? AcceptedRegistration(
        VrmRecognitionOutcomeKind outcome,
        string? registration,
        double? confidence) =>
        outcome == VrmRecognitionOutcomeKind.Suggested
            && registration is not null
            && confidence >= MinimumAutomaticConfidence
            ? registration
            : null;

    /// <summary>The distinct accepted registrations across a receipt's recorded reads.</summary>
    public static string[] DistinctAcceptedRegistrations(IEnumerable<ImageVrmSuggestion> suggestions) =>
        DistinctAccepted(suggestions.Select(suggestion => AcceptedRegistration(
            suggestion.Outcome,
            suggestion.SuggestedRegistration,
            suggestion.Confidence)));

    /// <summary>
    /// The one registration a set of recorded reads agrees on, or null when
    /// they read none or disagree: what a filed file's photographs offer the
    /// Upload page and mail linking.
    /// </summary>
    public static string? SingleAcceptedRegistration(IEnumerable<ImageVrmSuggestion> suggestions) =>
        DistinctAcceptedRegistrations(suggestions) is { Length: RequiredDistinctRegistrations } registrations
            ? registrations[0]
            : null;

    /// <summary>Only a recorded suggestion below the bar can use the chat's evidence.</summary>
    internal static bool NeedsConfirmation(ImageIntakeGroupMemberRecognition member) =>
        !member.CouldNotBeRead && member.IsTerminal && member.Outcome == VrmRecognitionOutcomeKind.Suggested
        && member.NormalizedRegistration is not null && member.Confidence < MinimumAutomaticConfidence;

    /// <summary>
    /// An unsure read in a WhatsApp burst can take the confirmed registration
    /// shared by all matching Cases linked to its chat. The stored suggestion
    /// and score stay as read. Every other group uses the ordinary bar alone.
    /// </summary>
    public static string[] DistinctAcceptedRegistrations(
        IEnumerable<ImageIntakeGroupMemberRecognition> members, IReadOnlyList<string>? linkedRegistrations = null) =>
        DistinctAccepted(members.Select(member =>
        {
            if (linkedRegistrations is { Count: > 0 } && NeedsConfirmation(member))
            {
                var matches = linkedRegistrations
                    .Where(confirmed => VrmRegistrationMatching.IsMatch(member.NormalizedRegistration!, confirmed))
                    .Distinct(StringComparer.Ordinal).Take(2).ToArray();
                return matches is [var only] ? only : null;
            }

            return AcceptedRegistration(member.Outcome, member.NormalizedRegistration, member.Confidence);
        }));

    /// <summary>
    /// The largest usable plate read speaks for the picture before the
    /// confidence bar is applied. Confidence breaks an area tie, including
    /// when no plate has bounds. A picture with no usable read offers none.
    /// </summary>
    public static VrmPlateCandidate? OfferedCandidate(IReadOnlyList<VrmPlateCandidate> candidates) =>
        candidates.MaxBy(candidate => (PlateArea(candidate), candidate.Confidence));

    private static double PlateArea(VrmPlateCandidate candidate) =>
        candidate.Bounds is { } bounds
            ? (bounds.Right - bounds.Left) * (bounds.Bottom - bounds.Top)
            : 0;

    /// <summary>
    /// The accepted reads without exact duplicates, less any read contained in
    /// a longer accepted read: a truncated read (<c>AK24</c> beside
    /// <c>AK24UYD</c>) is not a distinct registration (operator decision,
    /// 12 October 2026).
    /// </summary>
    private static string[] DistinctAccepted(IEnumerable<string?> accepted)
    {
        var distinct = accepted
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return distinct
            .Where(read => !distinct.Any(longer =>
                longer.Length > read.Length && longer.Contains(read, StringComparison.Ordinal)))
            .ToArray();
    }
}

/// <summary>
/// The operator-directed match rule (2026-08-03): a read matches a confirmed
/// registration exactly; with exactly one character missing (a truncated read
/// such as `BX69YL` for `BX69YLM` — the confirmed value supplies the missing
/// character); or when a read one character longer than the standard
/// seven-character registration carries a `1` in the fifth position and
/// matches once that character is dropped (`PK201YHR` for `PK20YHR` — plate
/// furniture such as a screw or divider is commonly read as an inserted `1`).
/// A substituted character is never a match: only the confirmed registration
/// can complete or de-noise a read, not correct one.
/// </summary>
public static class VrmRegistrationMatching
{
    private const int StandardRegistrationLength = 7;
    private const int InsertedMarkIndex = 4;
    private const char InsertedMarkCharacter = '1';

    public static bool IsMatch(string read, string confirmedRegistration)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(confirmedRegistration);
        return string.Equals(read, confirmedRegistration, StringComparison.Ordinal)
            || IsOneCharacterMissing(read, confirmedRegistration)
            || IsFifthCharacterInsertionMatch(read, confirmedRegistration);
    }

    /// <summary>
    /// The shapes a confirmed registration can have when <see cref="IsMatch"/>
    /// accepts <paramref name="read"/>: one of these forms, or one of them with
    /// one character added anywhere. The forms are the read and, for a read
    /// that may carry an inserted fifth-character mark, the read without it.
    /// A store uses them to leave out Cases that cannot match before it reads
    /// them; <see cref="IsMatch"/> still decides each one it reads.
    /// </summary>
    public static IReadOnlyList<string> CandidateForms(string read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return read.Length == StandardRegistrationLength + 1 && read[InsertedMarkIndex] == InsertedMarkCharacter
            ? [read, read.Remove(InsertedMarkIndex, 1)]
            : [read];
    }

    /// <summary>
    /// A read one character longer than a standard registration whose fifth
    /// character is a `1` is retried without that character; if the result
    /// matches (exactly or with one character missing), the confirmed
    /// registration is assumed correct.
    /// </summary>
    public static bool IsFifthCharacterInsertionMatch(string read, string confirmedRegistration)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(confirmedRegistration);
        if (read.Length != StandardRegistrationLength + 1
            || read[InsertedMarkIndex] != InsertedMarkCharacter)
        {
            return false;
        }

        var withoutInsertedMark = read.Remove(InsertedMarkIndex, 1);
        return string.Equals(withoutInsertedMark, confirmedRegistration, StringComparison.Ordinal)
            || IsOneCharacterMissing(withoutInsertedMark, confirmedRegistration);
    }

    public static bool IsOneCharacterMissing(string read, string confirmedRegistration)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(confirmedRegistration);
        if (read.Length != confirmedRegistration.Length - 1 || read.Length == 0)
        {
            return false;
        }

        var readIndex = 0;
        var skipped = false;
        for (var confirmedIndex = 0; confirmedIndex < confirmedRegistration.Length; confirmedIndex++)
        {
            if (readIndex < read.Length
                && read[readIndex] == confirmedRegistration[confirmedIndex])
            {
                readIndex++;
                continue;
            }

            if (skipped)
            {
                return false;
            }

            skipped = true;
        }

        return readIndex == read.Length;
    }
}

public enum ImageVrmSuggestionDisposition
{
    Pending,
    Confirmed,
    Dismissed
}

public sealed record ImageVrmSuggestion(
    Guid Id,
    Guid IntakeReceiptId,
    Guid IntakeAssetId,
    string StorageKey,
    string ContentHash,
    string EngineKey,
    string EngineVersion,
    string ModelHashes,
    VrmRecognitionOutcomeKind Outcome,
    string? SuggestedRegistration,
    double? Confidence,
    string? FailureCode,
    string? FailureReason,
    DateTimeOffset OccurredAtUtc,
    ImageVrmSuggestionDisposition Disposition,
    string? DispositionActor,
    string? DispositionReason,
    DateTimeOffset? DisposedAtUtc);

public sealed record ImageVrmSuggestionDraft(
    Guid IntakeReceiptId,
    Guid IntakeAssetId,
    string StorageKey,
    string ContentHash,
    string EngineKey,
    string EngineVersion,
    string ModelHashes,
    VrmRecognitionOutcomeKind Outcome,
    string? SuggestedRegistration,
    double? Confidence,
    string? FailureCode,
    string? FailureReason,
    string OperationKey);

public sealed record ImageVrmSuggestionDispositionRequest(
    Guid SuggestionId,
    ImageVrmSuggestionDisposition Disposition,
    ActionActor Actor,
    string Reason,
    string OperationKey)
{
    /// <summary>
    /// The fingerprint of a connector's original request; null for a staff decision. With one, a key
    /// that decided another reading of the same receipt is refused.
    /// </summary>
    public string? CallerRequestHash { get; init; }
}

/// <summary>
/// Persists every recognition run's outcome bound to its retained source
/// image, separately from confirmed case data. Recording is idempotent by
/// operation key; abstention and failure are first-class recorded outcomes.
/// </summary>
public interface IVrmSuggestionStore
{
    Task<ImageVrmSuggestion> RecordAsync(
        ImageVrmSuggestionDraft draft,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImageVrmSuggestion>> ListForReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ListForReceiptAsync"/> for several receipts in one read: one
    /// entry for every distinct requested id, an empty list when that receipt
    /// has no suggestions.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>> ListForReceiptsAsync(
        IReadOnlyCollection<Guid> intakeReceiptIds,
        CancellationToken cancellationToken);

    Task<ImageVrmSuggestion> SetDispositionAsync(
        ImageVrmSuggestionDispositionRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// The reading as the connector call with this fingerprint decided it, or
    /// null when that key decided none of <paramref name="itemSuggestionIds"/>,
    /// the item's readings, or recorded no fingerprint; a different request
    /// under the key, another of the item's readings included, is refused.
    /// </summary>
    Task<ImageVrmSuggestion?> FindDispositionReplayAsync(
        Guid suggestionId,
        IReadOnlyCollection<Guid> itemSuggestionIds,
        string operationKey,
        string callerRequestHash,
        CancellationToken cancellationToken) =>
        Task.FromResult<ImageVrmSuggestion?>(null);
}
