using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>What a message nobody needs to link to a Case is marked as.</summary>
public enum WhatsAppTriageDecision
{
    /// <summary>Chatter that belongs to no Case ("Morning", "Cheers").</summary>
    NoCaseNeeded,

    /// <summary>About a job that was dealt with before Pegasus held Cases.</summary>
    PrePegasusCase
}

/// <summary>What marking one message did.</summary>
public enum WhatsAppMarkOutcome
{
    /// <summary>The message was undecided and is now marked.</summary>
    Marked,

    /// <summary>The message was already marked the same way; nothing changed.</summary>
    AlreadyMarked,

    /// <summary>The message already carries another decision, which is never overwritten.</summary>
    AlreadyDecided,

    /// <summary>The message stands linked to a Case, so it is not chatter.</summary>
    StandsLinked,

    /// <summary>A link of the message to a Case was ended, so it is never decided by a caller acting only on what it read (EligibleOnly only).</summary>
    WasUnlinked,

    /// <summary>The message was revoked (EligibleOnly only).</summary>
    Revoked,

    /// <summary>The message is not at the version the caller read (EligibleOnly only).</summary>
    Changed,

    /// <summary>The message's chat is one the chat list hides by default (EligibleOnly only).</summary>
    HiddenChat,

    /// <summary>The automatic association's evidence names a Case, which it will link (EligibleOnly only).</summary>
    RulePointsElsewhere,

    /// <summary>
    /// The message is a photograph whose burst has not settled and been filed,
    /// or whose intake record may still merge into a Case (EligibleOnly only).
    /// </summary>
    BurstPending,

    /// <summary>The message is of a type that carries nothing a Case can be about (EligibleOnly only).</summary>
    IneligibleType,

    NotFound
}

/// <summary>Staff marking undecided messages as needing no Case.</summary>
/// <param name="EligibleOnly">
/// True for a caller that acts only on what it read: a message is marked only
/// while it is still undecided, not revoked, has no link in any state, sits in
/// a chat the chat list shows by default, is at the version the caller read,
/// and the automatic association's own evidence names no Case; every other
/// message is left and reported.
/// </param>
/// <param name="ExpectedVersions">With EligibleOnly, the version each message read at; one per message.</param>
public sealed record WhatsAppMarkNoCase(
    ActionActor Actor,
    IReadOnlyList<Guid> MessageIds,
    WhatsAppTriageDecision Decision,
    string? Reason,
    string OperationKey,
    bool EligibleOnly = false,
    IReadOnlyDictionary<Guid, long>? ExpectedVersions = null);

public sealed record WhatsAppMarkedMessage(Guid MessageId, WhatsAppMarkOutcome Outcome);

/// <summary>The decision a message of the WhatsApp page carries, kept on the message.</summary>
public interface IWhatsAppTriageStore
{
    /// <summary>
    /// Marks each message that is undecided and has no Case link in any state
    /// when the request acts only on what was read, no standing Case link
    /// otherwise; every other message is reported as it stands and left alone.
    /// The outcomes are in the order the messages were given. The read of the
    /// messages is the one a link takes, so a mark and a link on one message
    /// stand in order.
    /// </summary>
    Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkAsync(
        WhatsAppMarkNoCase request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// Staff mark undecided WhatsApp messages as needing no Case, or as about a
/// job from before Pegasus. A decision already on a message, and a message
/// linked to a Case, are never changed.
/// </summary>
public sealed class MarkWhatsAppMessagesNoCase(IWhatsAppTriageStore store, TimeProvider timeProvider)
{
    public const int MaximumMessages = 100;
    public const int MaximumOperationKeyLength = 100;

    public async Task<IReadOnlyList<WhatsAppMarkedMessage>> ExecuteAsync(
        WhatsAppMarkNoCase request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        var messageIds = (request.MessageIds ?? []).Distinct().ToList();
        if (messageIds.Count is 0 or > MaximumMessages
            || messageIds.Contains(Guid.Empty)
            || !Enum.IsDefined(request.Decision)
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > MaximumOperationKeyLength)
        {
            throw new ArgumentException("Marking needs 1 to 100 messages, a decision and an operation key of at most 100 characters.");
        }

        var versions = request.ExpectedVersions ?? new Dictionary<Guid, long>();
        if (request.EligibleOnly
            ? messageIds.Any(id => !versions.ContainsKey(id))
            : versions.Count > 0)
        {
            throw new ArgumentException(
                request.EligibleOnly
                    ? "Marking that acts only on what was read needs the version each message read at."
                    : "Expected versions belong with marking that acts only on what was read.");
        }

        return await store.MarkAsync(
            request with
            {
                MessageIds = messageIds,
                Reason = WhatsAppIngestPolicy.Clip(request.Reason?.Trim(), 1000),
                OperationKey = request.OperationKey.Trim(),
                ExpectedVersions = request.EligibleOnly ? versions : null
            },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
