using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>What points a WhatsApp message at a Case.</summary>
public enum WhatsAppAssociationSignal
{
    /// <summary>The message quotes one that is linked to a Case.</summary>
    QuotedReply,

    /// <summary>The message's text names a Case's reference or a claim reference.</summary>
    CaseOrClaimReference,

    /// <summary>The message's own text names one vehicle registration that exactly one Case carries.</summary>
    VehicleRegistration,

    /// <summary>
    /// The message's photograph is on a Case: a Vehicle images record whose
    /// completed merge put it there was made from this message's image. Only
    /// the completed merge counts, never a receipt association a pairing wrote
    /// before a merge that then failed or gave way.
    /// </summary>
    ImageOnCase,

    /// <summary>
    /// A message that is not a picture, within the chat the merged record
    /// shows. Another picture there reaches a Case only through its own set,
    /// its own evidence or staff.
    /// </summary>
    ImageCorrespondence
}

/// <summary>
/// Ordinary signals offer linkable Cases only. Completed merges retain
/// their destinations for overlap checks whatever the Case's state.
/// A signal with nothing to offer is empty and takes no part.
/// </summary>
public sealed record WhatsAppAssociationEvidence(
    Guid MessageId,
    IReadOnlyList<Guid> QuotedReplyCaseIds,
    IReadOnlyList<Guid> ReferenceCaseIds,
    IReadOnlyList<Guid> RegistrationCaseIds,
    IReadOnlyList<Guid> ImageOnCaseCaseIds)
{
    public IReadOnlyList<Guid> ImageCorrespondenceCaseIds { get; init; } = [];
}

/// <summary>The one Case every signal that offered anything agrees on.</summary>
public sealed record WhatsAppAssociationTarget(Guid CaseId, IReadOnlyList<WhatsAppAssociationSignal> Signals)
{
    /// <summary>The signals as the link records them, in a fixed order.</summary>
    public string Reason => string.Join(',', Signals.Select(signal => signal switch
    {
        WhatsAppAssociationSignal.QuotedReply => "quoted_reply",
        WhatsAppAssociationSignal.CaseOrClaimReference => "case_or_claim_reference",
        WhatsAppAssociationSignal.VehicleRegistration => "vehicle_registration",
        WhatsAppAssociationSignal.ImageOnCase => WhatsAppCaseAssociationPolicy.ImageOnCaseReason,
        WhatsAppAssociationSignal.ImageCorrespondence => WhatsAppCaseAssociationPolicy.ImageCorrespondenceReason,
        _ => throw new InvalidOperationException($"Unknown association signal '{(int)signal}'.")
    }));
}

/// <summary>
/// A completed merge carries its correspondence. Otherwise the ordinary
/// signals are intersected as for mail. Conflicting destinations wait for
/// staff. A chat's contact never narrows a registration two Cases share.
/// </summary>
public static class WhatsAppCaseAssociationPolicy
{
    public const string SystemActorId = "whatsapp-association";

    // An old link based on a neighbour alone needs staff confirmation
    // before it can move a settled record.
    public const string BurstOrAlbumSiblingReason = "burst_or_album_sibling";

    public const string ImageOnCaseReason = "image_on_case";
    public const string ImageCorrespondenceReason = "image_correspondence";

    public const string PolicyKey = "whatsapp_case_association";
    public const int PolicyVersion = 5;

    /// <summary>The gap Image Intake uses to group one sender's photographs.</summary>
    public const int BurstSeconds = 75;

    /// <summary>
    /// How far back before <see cref="WhatsAppAssociationSweepCursor.LastRunUtc"/>
    /// the recent pass looks, covering Web-to-Worker clock skew and batches
    /// that commit after a run starts.
    /// </summary>
    public static readonly TimeSpan RecentWindowOverlap = TimeSpan.FromMinutes(3);

    public static WhatsAppAssociationTarget? SelectTarget(WhatsAppAssociationEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.ImageOnCaseCaseIds.Count > 0 || evidence.ImageCorrespondenceCaseIds.Count > 0)
        {
            // A photograph belongs to the Case it was filed on. For surrounding
            // chat shared by several records the destination must still be unique.
            var member = evidence.ImageOnCaseCaseIds.Count > 0;
            var cases = member ? evidence.ImageOnCaseCaseIds : evidence.ImageCorrespondenceCaseIds;
            return cases.Distinct().Take(2).ToArray() is [var destination]
                ? new(destination, [member ? WhatsAppAssociationSignal.ImageOnCase : WhatsAppAssociationSignal.ImageCorrespondence])
                : null;
        }

        var offered = new List<(WhatsAppAssociationSignal Signal, HashSet<Guid> Cases)>();
        void Offer(WhatsAppAssociationSignal signal, IReadOnlyList<Guid> cases)
        {
            if (cases.Count > 0)
            {
                offered.Add((signal, new HashSet<Guid>(cases)));
            }
        }

        Offer(WhatsAppAssociationSignal.QuotedReply, evidence.QuotedReplyCaseIds);
        Offer(WhatsAppAssociationSignal.CaseOrClaimReference, evidence.ReferenceCaseIds);
        Offer(WhatsAppAssociationSignal.VehicleRegistration, evidence.RegistrationCaseIds);
        if (offered.Count == 0)
        {
            return null;
        }

        var agreed = new HashSet<Guid>(offered[0].Cases);
        foreach (var item in offered.Skip(1))
        {
            agreed.IntersectWith(item.Cases);
        }

        return agreed.Count == 1
            ? new(agreed.Single(), [.. offered.Select(item => item.Signal)])
            : null;
    }
}

/// <summary>Where the association sweep reads from next: the last message it read.</summary>
public sealed record WhatsAppAssociationPosition(
    DateTimeOffset TimestampUtc, Guid MessageId, bool Marked = false, Guid ChatId = default);

/// <summary>
/// Where the Worker's association sweep resumes: <see cref="After"/> walks
/// never-linked messages oldest first so messages that never link cannot keep the
/// front of the queue and a Case made after a message is still found, and
/// <see cref="LastRunUtc"/> marks when the sweep last started so up to the
/// batch limit of messages retained in the recent window are tried within a
/// minute. A singleton, because the Worker builds the timer's function afresh
/// for every tick; after a restart, <see cref="LastRunUtc"/> is null so the
/// first tick reads the newest never-linked messages retained overall and starts
/// <see cref="After"/> at the oldest.
/// </summary>
public sealed class WhatsAppAssociationSweepCursor
{
    public WhatsAppAssociationPosition? After { get; set; }

    public DateTimeOffset? LastRunUtc { get; set; }
}

/// <param name="Read">Distinct unrevoked, never-linked messages read across the two pages,
/// including marks checked for completed merges.</param>
/// <param name="Linked">New standing links made on this pass.</param>
public sealed record WhatsAppAssociationSummary(int Read, int Linked);

/// <summary>Messages settled by the batch, including marks and unresolved overlaps that cannot use ordinary signals.</summary>
public sealed record WhatsAppMergePass(IReadOnlySet<Guid> Handled, int Linked);

/// <summary>
/// Links retained WhatsApp messages through completed Vehicle images
/// merges or the message's own text or quotation. It reads only unrevoked
/// messages with no link in any state. An ended link stays as a row.
/// Each tick tries up to <c>maximumMessages</c> newest messages retained
/// since <see cref="WhatsAppCaseAssociationPolicy.RecentWindowOverlap"/>
/// before <see cref="WhatsAppAssociationSweepCursor.LastRunUtc"/> (or the
/// newest <c>maximumMessages</c> overall on the first tick after a restart),
/// then reads up to <c>maximumMessages</c> oldest first and resumes where it
/// stopped so larger batches and Cases made after a message are still found.
/// </summary>
public sealed class AssociateRetainedWhatsAppWithCase(
    IWhatsAppCaseAssociationStore store,
    WhatsAppAssociationSweepCursor cursor,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppAssociationSummary> ExecuteAsync(int maximumMessages, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumMessages);
        var startedAt = timeProvider.GetUtcNow();
        var seen = new HashSet<Guid>();
        var linked = 0;

        var sinceUtc = cursor.LastRunUtc is { } lastRun
            ? lastRun - WhatsAppCaseAssociationPolicy.RecentWindowOverlap
            : (DateTimeOffset?)null;
        var recent = await store.ListRetainedSinceAsync(sinceUtc, maximumMessages, cancellationToken);
        // Try a quoted message before the replies that follow it.
        linked += await LinkPageAsync(recent.OrderBy(item => item.TimestampUtc).ThenBy(item => item.MessageId));

        var page = await store.ListUnlinkedAsync(cursor.After, maximumMessages, cancellationToken);
        linked += await LinkPageAsync(page);

        async Task<int> LinkPageAsync(IEnumerable<WhatsAppAssociationPosition> positions)
        {
            var batch = positions.Where(position => seen.Add(position.MessageId)).ToArray();
            if (batch.Length == 0)
            {
                return 0;
            }
            var merged = await store.LinkMergedCorrespondenceAsync(batch, startedAt, cancellationToken);
            var added = merged.Linked;
            foreach (var position in batch)
            {
                if (!position.Marked && !merged.Handled.Contains(position.MessageId)
                    && await TryLinkAsync(position.MessageId, cancellationToken))
                {
                    added++;
                }
            }
            return added;
        }

        // A short page is the end of the queue: the next tick starts again.
        cursor.After = page.Count < maximumMessages ? null : page[^1];
        cursor.LastRunUtc = startedAt;
        return new(seen.Count, linked);
    }

    private async Task<bool> TryLinkAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var evidence = await store.ReadEvidenceAsync(messageId, cancellationToken);
        var target = evidence is null ? null : WhatsAppCaseAssociationPolicy.SelectTarget(evidence);
        return target is not null
            && await store.LinkAutomaticallyAsync(messageId, target, timeProvider.GetUtcNow(), cancellationToken);
    }
}

/// <summary>Staff linking messages to a Case: every message goes on it or none does, unless the request acts only on what it read.</summary>
/// <param name="EligibleOnly">
/// True for a caller that acts only on what it read: each message is linked
/// only while it is still undecided, not revoked, has no link in any state,
/// sits in a chat the chat list shows by default, is at the version the caller
/// read, and the automatic association's own evidence does not name another
/// Case; every other message is left and reported. Nothing else in the request
/// is acted on.
/// </param>
/// <param name="ExpectedVersions">With EligibleOnly, the version each message read at; one per message.</param>
public sealed record WhatsAppManualCaseLink(
    ActionActor Actor,
    Guid CaseId,
    IReadOnlyList<Guid> MessageIds,
    string? Reason,
    string OperationKey,
    bool EligibleOnly = false,
    IReadOnlyDictionary<Guid, long>? ExpectedVersions = null)
{
    /// <summary>The connector request, including its follow-on, before the link is made.</summary>
    public string? CallerRequestHash { get; init; }

    /// <summary>Filing and chasing require the Case's edit authority at the point the link is accepted.</summary>
    public (long ExpectedVersion, string Token)? FollowOnLease { get; init; }
}

public sealed record WhatsAppCaseLinkCompletion(bool ImageAlreadyHeld)
{
    /// <summary>The query the call opened; null when it opened none.</summary>
    public Guid? QueryId { get; init; }

    /// <summary>The Case file the message's file became; null when the call filed none.</summary>
    public Guid? DocumentOccurrenceId { get; init; }

    /// <summary>The reasons an eligible-only batch left messages without a link.</summary>
    public IReadOnlyDictionary<Guid, WhatsAppLinkMessageOutcome>? Skipped { get; init; }
}
public sealed record WhatsAppCaseLinkReplay(WhatsAppCaseLinkCompletion? Completion)
{
    public bool Complete => Completion is not null;
}

/// <summary>What a link did with one message of its request.</summary>
public enum WhatsAppLinkMessageOutcome
{
    /// <summary>The message was linked to the Case.</summary>
    Linked,

    /// <summary>The message already stood on this Case, or this key linked it before; nothing changed.</summary>
    AlreadyLinked,

    /// <summary>The message stands linked to another Case (EligibleOnly only).</summary>
    StandsLinked,

    /// <summary>A link of the message to a Case was ended, so it is never linked again (EligibleOnly only).</summary>
    WasUnlinked,

    /// <summary>The message carries a decision already (EligibleOnly only).</summary>
    Decided,

    /// <summary>The message was revoked.</summary>
    Revoked,

    /// <summary>The message is not at the version the caller read (EligibleOnly only).</summary>
    Changed,

    /// <summary>The message's chat is one the chat list hides by default (EligibleOnly only).</summary>
    HiddenChat,

    /// <summary>The automatic association's evidence names another Case, which it will link (EligibleOnly only).</summary>
    RulePointsElsewhere,

    /// <summary>
    /// The message is a photograph whose burst has not settled and been filed,
    /// or whose intake record may still merge into a Case: the rule may yet
    /// link it through that Case, so it waits (EligibleOnly only).
    /// </summary>
    BurstPending,

    /// <summary>The message is of a type that carries nothing a Case can be about (EligibleOnly only).</summary>
    IneligibleType,

    NotFound
}

/// <summary>What one message's link came to.</summary>
public sealed record WhatsAppLinkMessageResult(Guid MessageId, WhatsAppLinkMessageOutcome Outcome);

/// <summary>
/// A link request's result: how many messages went on the Case, how many were
/// already on it, how many were left as ineligible, and each message's outcome
/// in the order the messages were given.
/// </summary>
public sealed record WhatsAppLinkMessagesResult(
    int Linked,
    int AlreadyLinked,
    IReadOnlyList<WhatsAppLinkMessageResult> Messages)
{
    public bool IsReplay { get; init; }
}

/// <summary>Staff ending one message's link to a Case.</summary>
public sealed record WhatsAppManualCaseUnlink(
    ActionActor Actor,
    Guid CaseId,
    Guid MessageId,
    string? Reason,
    string OperationKey);

public sealed record WhatsAppUnlinkResult(bool Replayed);

public enum WhatsAppCaseLinkError
{
    /// <summary>No Case has this id.</summary>
    CaseNotFound,

    /// <summary>The Case cannot take the link: it has no workflow and is not a Triage Case, or the link needs an open Case and it is not one.</summary>
    CaseNotLinkable,
    MessageNotFound,

    /// <summary>The message is not linked to this Case.</summary>
    LinkNotFound,

    /// <summary>The message has no file Pegasus holds, or it was revoked.</summary>
    NoFileToFile,

    /// <summary>The file is filed as an image but is not one.</summary>
    NotAnImage,

    /// <summary>The message's link already records one chase, or one query.</summary>
    AlreadyRecorded,

    /// <summary>The action does not apply to this message.</summary>
    ActionNotApplicable
}

public sealed class WhatsAppCaseLinkException(WhatsAppCaseLinkError error)
    : Exception("The message's link to the Case could not be changed.")
{
    public WhatsAppCaseLinkError Error { get; } = error;
}

/// <summary>
/// The WhatsApp links to Cases as the sweep and staff use them. A link that
/// ends is kept with who ended it and why; the same message may be linked to
/// the same Case again by staff, as a new link.
/// </summary>
public interface IWhatsAppCaseAssociationStore
{
    Task<WhatsAppCaseLinkReplay?> FindLinkReplayAsync(Guid caseId, string operationKey, string requestHash, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    Task CompleteLinkReplayAsync(Guid caseId, string operationKey, string requestHash, WhatsAppCaseLinkCompletion completion, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    /// <summary>
    /// The next messages after <paramref name="after"/>, oldest first, that
    /// have no Case link in any state and are not revoked, regardless of mark.
    /// </summary>
    Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
        WhatsAppAssociationPosition? after,
        int maximum,
        CancellationToken cancellationToken);

    /// <summary>
    /// Up to <paramref name="maximum"/> messages retained at or after
    /// <paramref name="sinceUtc"/> (or the newest ones when it is null),
    /// newest first, that have no Case link in any state and are not revoked,
    /// regardless of mark.
    /// </summary>
    Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
        DateTimeOffset? sinceUtc,
        int maximum,
        CancellationToken cancellationToken);

    /// <summary>Apply completed merges to this page before trying ordinary signals on undecided messages.</summary>
    Task<WhatsAppMergePass> LinkMergedCorrespondenceAsync(
        IReadOnlyList<WhatsAppAssociationPosition> positions, DateTimeOffset nowUtc, CancellationToken cancellationToken);

    /// <summary>The ordinary signals for a remaining undecided message.</summary>
    Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Links the message unless it has a link row by now. Returns whether it did.</summary>
    Task<bool> LinkAutomaticallyAsync(
        Guid messageId,
        WhatsAppAssociationTarget target,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<WhatsAppLinkMessagesResult> LinkAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>Staff end one message's link to a Case.</summary>
    Task<WhatsAppUnlinkResult> UnlinkAsync(
        WhatsAppManualCaseUnlink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>Staff link one or more messages to a Case, with one history entry for the request.</summary>
public sealed class LinkWhatsAppMessagesToCase(IWhatsAppCaseAssociationStore store, TimeProvider timeProvider)
{
    public Task<WhatsAppCaseLinkReplay?> FindReplayAsync(Guid caseId, string operationKey, ActionActor actor, string requestHash, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return store.FindLinkReplayAsync(caseId, operationKey, requestHash, cancellationToken);
    }

    public Task CompleteReplayAsync(Guid caseId, string operationKey, ActionActor actor, string requestHash, WhatsAppCaseLinkCompletion completion, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return store.CompleteLinkReplayAsync(caseId, operationKey, requestHash, completion, cancellationToken);
    }

    public const int MaximumMessages = 100;

    /// <summary>
    /// Each message's own key is this key and the message's id, and a Case's
    /// links are unique by key.
    /// </summary>
    public const int MaximumOperationKeyLength = 60;

    public Task<WhatsAppLinkMessagesResult> ExecuteAsync(
        WhatsAppManualCaseLink request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        var messageIds = (request.MessageIds ?? []).Distinct().ToList();
        if (request.CaseId == Guid.Empty
            || messageIds.Count is 0 or > MaximumMessages
            || messageIds.Contains(Guid.Empty)
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > MaximumOperationKeyLength)
        {
            throw new ArgumentException("A link needs a Case, 1 to 100 messages and an operation key of at most 60 characters.");
        }

        var versions = request.ExpectedVersions ?? new Dictionary<Guid, long>();
        if (request.EligibleOnly
            ? messageIds.Any(id => !versions.ContainsKey(id))
            : versions.Count > 0)
        {
            throw new ArgumentException(
                request.EligibleOnly
                    ? "A link acting only on what was read needs the version each message read at."
                    : "Expected versions belong with a link that acts only on what was read.");
        }

        return store.LinkAsync(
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

/// <summary>Staff end one message's link to a Case.</summary>
public sealed class UnlinkWhatsAppMessageFromCase(IWhatsAppCaseAssociationStore store, TimeProvider timeProvider)
{
    public Task<WhatsAppUnlinkResult> ExecuteAsync(
        WhatsAppManualCaseUnlink request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.CaseId == Guid.Empty
            || request.MessageId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > LinkWhatsAppMessagesToCase.MaximumOperationKeyLength)
        {
            throw new ArgumentException("An unlink needs a Case, a message and an operation key of at most 60 characters.");
        }

        return store.UnlinkAsync(
            request with
            {
                Reason = WhatsAppIngestPolicy.Clip(request.Reason?.Trim(), 1000),
                OperationKey = request.OperationKey.Trim()
            },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
