using System.Security.Cryptography;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>One image of a burst whose file Pegasus holds.</summary>
public sealed record WhatsAppBurstImage(
    Guid MessageId,
    DateTimeOffset TimestampUtc,
    string StagedBlobKey,
    string MimeType,
    string FileName)
{
    /// <summary>The plate read taken before claim for this staged file, when there is one.</summary>
    public WhatsAppStoredPlateRead? PlateRead { get; init; }

    public long? RowId { get; init; }
    public string? AlbumKey { get; init; }

    /// <summary>
    /// The SHA-256 of the staged file in lowercase hex, which the held check
    /// compares with the hashes of the pictures Pegasus holds; null when the
    /// message has none recorded, so the picture is never judged held.
    /// </summary>
    public string? Sha256 { get; init; }
}

/// <summary>A picture of a set that is judged already held: the file its message holds and its hash.</summary>
public sealed record WhatsAppHeldPicture(Guid MessageId, string StagedBlobKey, string Sha256);

/// <summary>
/// A set of pictures judged already held, marked as one under the same row
/// conditions as a claim. <paramref name="DeclaredCaseId"/> is the Case every
/// picture is linked to, when there is one: the held check then looks only at
/// that Case.
/// </summary>
public sealed record WhatsAppAlreadyHeldSet(
    IReadOnlyList<WhatsAppHeldPicture> Pictures,
    Guid? DeclaredCaseId,
    string? TypedRegistration);

/// <summary>
/// Images one sender sent together in a chat whose files Pegasus wants, quiet
/// long enough to be filed as one. <paramref name="LinkedCaseIds"/> are the
/// eligible destination Cases for each image's message, one entry for every image.
/// </summary>
public sealed record WhatsAppBurst(
    Guid FirstMessageId,
    Guid ChatId,
    IReadOnlyList<WhatsAppBurstImage> Images,
    IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> LinkedCaseIds)
{
    /// <summary>
    /// The registration the sender typed for these images (null when none was
    /// typed or two were typed equally near), which identifies the set in place
    /// of reading its plates.
    /// </summary>
    public string? TypedRegistration { get; init; }

    /// <summary>
    /// For each image, those of its eligible Cases linked by staff or
    /// Automation. Null when the store does not tell staff's links from the
    /// system's, so every link counts alike.
    /// </summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>? StaffLinkedCaseIds { get; init; }

    /// <summary>The registration each linked Case carries now; absent when it carries none.</summary>
    public IReadOnlyDictionary<Guid, string?>? CaseRegistrations { get; init; }

    /// <summary>
    /// The confirmed registrations of the Cases linked in the chat, which can
    /// confirm an unsure plate read when the set is split by its plates.
    /// </summary>
    public IReadOnlyList<string>? ChatLinkedRegistrations { get; init; }
}

/// <summary>A message and the receipt token its image was submitted under.</summary>
public sealed record WhatsAppBurstMember(Guid MessageId, string MemberToken);

/// <summary>
/// One canonical message frozen into a burst submission before any intake
/// receipt is created: its ordinal, token and file metadata never change on
/// retry even if earlier messages arrive or links change.
/// </summary>
public sealed record WhatsAppBurstClaimMember(
    Guid MessageId,
    int Ordinal,
    string MemberToken,
    DateTimeOffset TimestampUtc,
    string StagedBlobKey,
    string MimeType,
    string FileName);

/// <summary>
/// An immutable burst allocation persisted before submission, so retries after
/// a partial receipt or crash replay the exact original group token, declared
/// Case and ordered member set.
/// </summary>
public sealed record WhatsAppBurstClaim(
    Guid FirstMessageId,
    Guid ChatId,
    string SubmissionToken,
    Guid? DeclaredCaseId,
    DateTimeOffset FirstTimestampUtc,
    IReadOnlyList<WhatsAppBurstClaimMember> Members,
    DateTimeOffset ClaimedAtUtc = default,
    DateTimeOffset? LastAttemptedAtUtc = null,
    string? TypedRegistration = null)
{
    /// <summary>
    /// The registration the sender typed for the set as listed, whatever the
    /// claim ended up declaring (a Case that carries it files the set without
    /// the registration being kept). Never stored: the claim's own recheck uses
    /// it to work out the destination again from the links it finds under lock.
    /// </summary>
    public string? TypedInput { get; init; }

    /// <summary>
    /// The registration the plates of a larger run of one vehicle read, kept
    /// when a byte budget cut that run into several claims, so a claim whose own
    /// pictures show no readable plate still files for the vehicle they belong
    /// to. Null for every other claim; never a typed registration.
    /// </summary>
    public string? InheritedPlateRegistration { get; init; }

    /// <summary>
    /// True when this claim is a part of a run cut by size and a plate read of
    /// that run failed or was unavailable: the run's vehicles are unresolved,
    /// so the part goes to staff to check, as the whole run would have.
    /// </summary>
    public bool RunUnresolved { get; init; }

    /// <summary>
    /// Names the run (its first message) when this claim is one part of a run
    /// cut by size, null otherwise. A cut is transport, not grouping: a link
    /// decides the destination only when it stands on every picture of the whole
    /// run, so the parts are claimed, rechecked and filed together under that
    /// rule and none by the links of its own pictures alone.
    /// </summary>
    public Guid? RunKey { get; init; }
}

/// <summary>Keyset cursor over pending burst claims ordered by attempt time, claim time and id.</summary>
public sealed record WhatsAppBurstClaimPosition(
    DateTimeOffset? LastAttemptedAtUtc,
    DateTimeOffset ClaimedAtUtc,
    Guid FirstMessageId);

/// <summary>
/// What releasing the pictures of a pending claim whose files never came did.
/// </summary>
/// <param name="Released">
/// False when the claim was left as it was: part of it is already in grouped
/// intake, whose roster is fixed, or another pass changed it first.
/// </param>
/// <param name="Remaining">
/// The claim of the pictures Pegasus holds, numbered from 0 under the first of
/// them as a fresh claim of those pictures would be; null when it held none,
/// so the claim ended.
/// </param>
public sealed record WhatsAppBurstClaimRelease(bool Released, WhatsAppBurstClaim? Remaining);

public interface IWhatsAppBurstStore
{
    /// <summary>
    /// Up to <paramref name="maximumClaims"/> claims that were durably
    /// allocated before an earlier pass stopped, ordered by least-recently
    /// attempted then oldest claim first, starting after <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<WhatsAppBurstClaim>> ListPendingClaimsAsync(
        int maximumClaims,
        WhatsAppBurstClaimPosition? after,
        CancellationToken cancellationToken);

    /// <summary>
    /// Up to <paramref name="maximumBursts"/> bursts, oldest first, that are
    /// quiet and whose files have all arrived (or have waited long enough),
    /// from chats whose files Pegasus wants, with no message of them claimed
    /// or submitted before.
    /// </summary>
    Task<IReadOnlyList<WhatsAppBurst>> ListSettledAsync(
        DateTimeOffset nowUtc,
        int maximumBursts,
        CancellationToken cancellationToken);

    /// <summary>
    /// Of the lowercase hex SHA-256 hashes given, those Pegasus already holds:
    /// on a Case that is not archived (any custody state but failed, removed
    /// pictures included), or on an open Vehicle images record. With
    /// <paramref name="declaredCaseId"/> only that Case's pictures count, so a
    /// staff link to a Case is never skipped because another Case holds the bytes.
    /// </summary>
    Task<IReadOnlySet<string>> FindHeldHashesAsync(
        IReadOnlyCollection<string> sha256s, Guid? declaredCaseId, CancellationToken cancellationToken);

    /// <summary>
    /// Marks every message of <paramref name="held"/> as already held, under the
    /// row conditions and lock order of a claim: each must still be unmarked, not
    /// filed, not revoked and hold the file named, and under the locks the
    /// pictures must still all be held and the set's destination must still be the
    /// one judged. Returns false, leaving every message as it was, when any of
    /// that has changed; the set is then judged again on the next pass.
    /// </summary>
    Task<bool> MarkAlreadyHeldAsync(
        WhatsAppAlreadyHeldSet held, DateTimeOffset nowUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps the plate read of a picture on its message, for the staged file
    /// the read names, while the message is not yet claimed. A read for a file
    /// the message no longer holds is dropped, and so is one for bytes that
    /// already have a read: the first read stands. Returns whether this read
    /// was kept; when it was not, the caller leaves the set for the next pass,
    /// which lists the read that stands.
    /// </summary>
    Task<bool> RecordPlateReadAsync(Guid messageId, WhatsAppStoredPlateRead read, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically allocates every member of every claim in <paramref name="claims"/>
    /// (the parts of one burst) to its immutable submission token and member
    /// ordinal and records each member's <c>MediaBurstKey</c>, all in one step:
    /// either every claim is made, or none is. Returns <see langword="null"/>
    /// without modifying any message when any member was already claimed,
    /// submitted, revoked, removed or restaged concurrently, or when a Case
    /// link now says a different destination than a claim froze.
    /// </summary>
    Task<IReadOnlyList<WhatsAppBurstClaim>?> ClaimAllAsync(
        IReadOnlyList<WhatsAppBurstClaim> claims,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>Marks a pending claim submitted after grouped intake succeeded.</summary>
    Task CompleteClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken);

    /// <summary>
    /// Marks a pending claim submitted when every frozen member already has a
    /// committed submission-group member and staged receipt in durable intake
    /// storage, returning <see langword="true"/> when completed.
    /// </summary>
    Task<bool> TryCompleteCommittedClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken);

    /// <summary>
    /// Records that a pending claim could not yet be recovered (for example
    /// because a frozen staged file is temporarily missing) so later passes
    /// rotate fairly to other pending claims before retrying it.
    /// </summary>
    Task DeferPendingClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Releases the members of a pending claim nothing of which was submitted
    /// whose files never came (<paramref name="unheldMessageIds"/>): their
    /// claim rows go and their messages keep no burst key, so staff can choose
    /// them again, and a message still pointing at the missing file no longer
    /// does. The claim is rewritten over the members Pegasus holds, under the
    /// first of them. Nothing changes when <paramref name="claim"/> is no
    /// longer the pending claim as stored, or part of it is already in grouped
    /// intake.
    /// </summary>
    Task<WhatsAppBurstClaimRelease> ReleaseUnheldMembersAsync(
        WhatsAppBurstClaim claim,
        IReadOnlyCollection<Guid> unheldMessageIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Marks a pending claim skipped when grouped intake cannot accept it or a
    /// claimed file is permanently invalid, setting only members with no
    /// durable intake receipt to <see cref="WhatsAppBurstIntake.SkippedKey"/>.
    /// </summary>
    Task AbandonClaimAsSkippedAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps on each message the token its image was submitted or set aside
    /// under, so it is not listed again.
    /// </summary>
    Task MarkSubmittedAsync(
        IReadOnlyList<WhatsAppBurstMember> members,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Keeps on each submitted message the intake receipt its token names
    /// once that receipt exists; returns how many it set.
    /// </summary>
    Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken);
}

/// <param name="Bursts">Bursts submitted this pass.</param>
/// <param name="Images">Images in them.</param>
/// <param name="Receipts">Messages whose receipt was found this pass.</param>
/// <param name="Skipped">Images that can never be filed and were set aside.</param>
/// <param name="AlreadyHeld">Images of sets Pegasus already holds, which were marked and filed nowhere.</param>
public sealed record WhatsAppBurstSummary(int Bursts, int Images, int Receipts, int Skipped = 0, int AlreadyHeld = 0);

/// <summary>
/// Images sent together in a chat whose files Pegasus wants are filed as one
/// intake submission once the burst is quiet. Each selected burst is durably
/// claimed with its immutable group token, declared Case and ordered members
/// before any externally visible submission, so a crash or overlapping pass
/// retries the original set and never allocates a message twice.
/// </summary>
public sealed class SettleWhatsAppMediaBursts(
    IWhatsAppBurstStore store,
    IWhatsAppMediaStaging staging,
    IGroupedIntakeSubmission submission,
    TimeProvider timeProvider,
    IVrmRecognitionEngine? recognition = null)
{
    /// <summary>
    /// Pictures whose plates are read before their sets are claimed in one
    /// pass; a set with pictures still unread waits for the next pass, and
    /// every read already taken is kept.
    /// </summary>
    internal const int MaximumPlateReadsPerPass = 20;

    /// <summary>
    /// How many receipts of each burst one pass links back to their messages;
    /// a burst has no size limit, so what is left is linked on the next pass.
    /// </summary>
    internal const int ReceiptLinksPerBurst = 50;

    /// <summary>
    /// Sets already held are marked without using one of a pass's slots or any of
    /// its plate reads; this many more sets than the slots are listed so a
    /// backlog of them drains without hiding a new set, and no more.
    /// </summary>
    internal const int MaximumAlreadyHeldBurstsPerPass = 50;

    /// <summary>Bounded page size for scanning pending burst claims.</summary>
    internal const int PendingPageSize = 4;

    /// <summary>
    /// Maximum pending claims inspected in one pass so a large backlog of
    /// temporarily unavailable claims never starves unrelated settled bursts
    /// while later passes resume via <c>LastAttemptedAtUtc</c>.
    /// </summary>
    internal const int MinimumPendingScanPerPass = 20;

    public async Task<WhatsAppBurstSummary> ExecuteAsync(int maximumBursts, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBursts);
        var now = timeProvider.GetUtcNow();
        var bursts = 0;
        var images = 0;
        var skipped = 0;
        var alreadyHeld = 0;

        // Recover pending claims using a bounded keyset-paged sweep ordered by
        // (LastAttemptedAtUtc, ClaimedAtUtc, FirstMessageId). Deferred claims
        // advance LastAttemptedAtUtc so neither within one pass nor across
        // passes can unavailable claims strand a ready claim behind them.
        var pageSize = Math.Min(Math.Max(maximumBursts, PendingPageSize), 25);
        var maxScan = Math.Max(maximumBursts * 4, MinimumPendingScanPerPass);
        var scanned = 0;
        var visited = new HashSet<Guid>();
        WhatsAppBurstClaimPosition? after = null;
        while (bursts < maximumBursts && scanned < maxScan)
        {
            var remainingScan = maxScan - scanned;
            var take = Math.Min(pageSize, remainingScan);
            var page = await store.ListPendingClaimsAsync(take, after, cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            var last = page[^1];
            var nextAfter = new WhatsAppBurstClaimPosition(
                last.LastAttemptedAtUtc,
                last.ClaimedAtUtc,
                last.FirstMessageId);
            var progressedInPage = false;
            foreach (var claim in page)
            {
                if (!visited.Add(claim.FirstMessageId))
                {
                    continue;
                }

                progressedInPage = true;
                scanned++;
                var outcome = await RecoverPendingClaimAsync(claim, now, cancellationToken);
                skipped += outcome.Skipped;
                if (outcome.Submitted > 0)
                {
                    bursts++;
                    images += outcome.Submitted;
                    if (bursts >= maximumBursts)
                    {
                        break;
                    }
                }

                if (scanned >= maxScan)
                {
                    break;
                }
            }

            if (!progressedInPage || page.Count < take)
            {
                break;
            }

            after = nextAfter;
        }

        var remaining = maximumBursts - bursts;
        if (remaining > 0)
        {
            var settled = await store.ListSettledAsync(
                now, remaining + MaximumAlreadyHeldBurstsPerPass, cancellationToken);
            var plateReads = new PlateReadBudget(MaximumPlateReadsPerPass);
            foreach (var burst in settled)
            {
                if (bursts >= maximumBursts)
                {
                    break;
                }

                var outcome = await SubmitBurstAsync(burst, plateReads, now, cancellationToken);
                skipped += outcome.Skipped;
                alreadyHeld += outcome.AlreadyHeld;
                if (outcome.Submitted > 0)
                {
                    bursts++;
                    images += outcome.Submitted;
                }
            }
        }

        var receipts = await store.LinkReceiptsAsync(maximumBursts * ReceiptLinksPerBurst, cancellationToken);
        return new(bursts, images, receipts, skipped, alreadyHeld);
    }

    private async Task<(int Submitted, int Skipped)> RecoverPendingClaimAsync(
        WhatsAppBurstClaim claim,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ordered = claim.Members.OrderBy(member => member.Ordinal).ToList();
        if (ordered.Count == 0)
        {
            await store.AbandonClaimAsSkippedAsync(claim.FirstMessageId, now, claim, cancellationToken);
            return (0, 0);
        }

        // Reconcile claims whose members are already durably committed to the
        // grouped intake store before touching staging, so a crash right before
        // CompleteClaimAsync finishes even if staging blobs are gone.
        if (await store.TryCompleteCommittedClaimAsync(claim.FirstMessageId, now, claim, cancellationToken))
        {
            return (ordered.Count, 0);
        }

        // A claimed set waits for a missing file up to the hour an automatic
        // burst waits, from when it was claimed; then it goes with the
        // pictures Pegasus holds and each one without a file is released.
        var waited = now - claim.ClaimedAtUtc >= WhatsAppBurstIntake.FileWait;
        var loaded = new List<(WhatsAppBurstClaimMember Member, byte[] Content)>(ordered.Count);
        var unheld = new List<Guid>();
        var unreadable = false;
        foreach (var member in ordered)
        {
            var content = await staging.ReadAsync(member.StagedBlobKey, cancellationToken);
            if (content is null)
            {
                if (waited)
                {
                    unheld.Add(member.MessageId);
                    continue;
                }

                // Keep the claim Pending and preserve every member's
                // MediaBurstKey so already-published receipts still link and
                // remaining members recover under their original identities
                // once the staged file is available again; record the attempt
                // so later passes rotate fairly past unavailable claims.
                await store.DeferPendingClaimAsync(claim.FirstMessageId, now, cancellationToken);
                return (0, 0);
            }

            if (content.Value.Length == 0 || content.Value.Length > IntakeEnvelopeLimits.MaximumContentLength)
            {
                if (waited)
                {
                    unreadable = true;
                    continue;
                }

                await store.AbandonClaimAsSkippedAsync(claim.FirstMessageId, now, claim, cancellationToken);
                return (0, ordered.Count);
            }

            loaded.Add((member, content.Value.ToArray()));
        }

        if (unheld.Count > 0)
        {
            return await ReleaseUnheldAsync(claim, unheld, loaded, unreadable, now, cancellationToken);
        }

        if (unreadable)
        {
            await store.AbandonClaimAsSkippedAsync(claim.FirstMessageId, now, claim, cancellationToken);
            return (0, ordered.Count);
        }

        return await SubmitClaimedAsync(claim, loaded, now, cancellationToken);
    }

    private async Task<(int Submitted, int Skipped)> ReleaseUnheldAsync(
        WhatsAppBurstClaim claim,
        List<Guid> unheld,
        List<(WhatsAppBurstClaimMember Member, byte[] Content)> loaded,
        bool unreadable,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var release = await store.ReleaseUnheldMembersAsync(claim, unheld, now, cancellationToken);
        if (!release.Released)
        {
            // Part of the set is already in grouped intake, whose roster is
            // fixed, or another pass changed the claim first: it waits as before.
            await store.DeferPendingClaimAsync(claim.FirstMessageId, now, cancellationToken);
            return (0, 0);
        }

        if (release.Remaining is not { } remaining)
        {
            return (0, 0);
        }

        if (unreadable)
        {
            await store.AbandonClaimAsSkippedAsync(remaining.FirstMessageId, now, remaining, cancellationToken);
            return (0, remaining.Members.Count);
        }

        var contents = loaded.ToDictionary(item => item.Member.MessageId, item => item.Content);
        List<(WhatsAppBurstClaimMember Member, byte[] Content)> files =
        [
            .. remaining.Members
                .OrderBy(member => member.Ordinal)
                .Select(member => (Member: member, Content: contents[member.MessageId]))
        ];
        return await SubmitClaimedAsync(remaining, files, now, cancellationToken);
    }

    private sealed class PlateReadBudget(int remaining)
    {
        public int Remaining { get; set; } = remaining;
    }

    /// <summary>One picture of a burst and the size of its staged file.</summary>
    private sealed record BurstFile(WhatsAppBurstImage Image, long Length);

    private async Task<(int Submitted, int Skipped, int AlreadyHeld)> SubmitBurstAsync(
        WhatsAppBurst burst,
        PlateReadBudget plateReads,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The files are measured now, without downloading them (a staged file
        // is named by its content, so its size is fixed). One that has no
        // file, or is larger than a file may be, can never be filed and is set
        // aside so it does not hold back newer bursts. Nothing else is left out:
        // however many pictures there are, each lands in a set once the
        // vehicles are told apart, and a set past the submission's size is cut
        // into several in picture order.
        var ordered = WhatsAppVehicleGrouping.Order(burst.Images, item => item.TimestampUtc, item => item.RowId, item => item.MessageId).ToList();

        // First gate, before any file is measured or any plate is read: a set
        // every picture of which Pegasus already holds creates nothing. A mixed
        // set goes through whole.
        List<BurstFile> everyPicture = [.. ordered.Select(image => new BurstFile(image, 0))];
        var destination = WhatsAppVehicleGrouping.DestinationOf(
            burst.TypedRegistration,
            [.. ordered.Select(image => image.MessageId)],
            burst.LinkedCaseIds,
            burst.StaffLinkedCaseIds ?? burst.LinkedCaseIds,
            burst.CaseRegistrations);
        var held = await HeldHashesAsync(everyPicture, destination.DeclaredCaseId, cancellationToken);
        if (AllHeld(everyPicture, held))
        {
            return await MarkHeldAsync(everyPicture, destination.DeclaredCaseId, burst.TypedRegistration, now, cancellationToken)
                ? (0, 0, everyPicture.Count)
                : (0, 0, 0);
        }

        var files = new List<BurstFile>();
        var setAside = new List<WhatsAppBurstMember>();
        foreach (var image in ordered)
        {
            var length = await staging.LengthAsync(image.StagedBlobKey, cancellationToken);
            if (length is not { } size || size <= 0 || size > IntakeEnvelopeLimits.MaximumContentLength)
            {
                setAside.Add(new(image.MessageId, WhatsAppBurstIntake.SkippedKey));
                continue;
            }

            files.Add(new(image, size));
        }

        if (setAside.Count > 0)
        {
            await store.MarkSubmittedAsync(setAside, now, cancellationToken);
        }

        if (files.Count == 0)
        {
            return (0, setAside.Count, 0);
        }

        if (setAside.Count > 0)
        {
            // What is left once the unfilable files are out is judged again: the
            // destination and the held pictures are those of the pictures that remain.
            destination = WhatsAppVehicleGrouping.DestinationOf(
                burst.TypedRegistration,
                [.. files.Select(file => file.Image.MessageId)],
                burst.LinkedCaseIds,
                burst.StaffLinkedCaseIds ?? burst.LinkedCaseIds,
                burst.CaseRegistrations);
            held = await HeldHashesAsync(files, destination.DeclaredCaseId, cancellationToken);
            if (AllHeld(files, held))
            {
                return await MarkHeldAsync(files, destination.DeclaredCaseId, burst.TypedRegistration, now, cancellationToken)
                    ? (0, setAside.Count, files.Count)
                    : (0, setAside.Count, 0);
            }
        }

        var runs = new List<List<BurstFile>> { files };
        var alreadyHeld = 0;
        Dictionary<Guid, WhatsAppStoredPlateRead>? reads = null;

        // No typed registration and no staff or Automation link on every
        // picture: the plates decide which vehicle each picture is of, and the
        // set is cut by them before anything is claimed.
        if (recognition is not null
            && files.Count > 1
            && destination is { DeclaredCaseId: null, TypedRegistration: null })
        {
            var taken = await ReadPlatesAsync(files, plateReads, cancellationToken);
            if (taken is null)
            {
                return (0, setAside.Count, 0);
            }

            reads = taken;
            runs =
            [
                .. WhatsAppVehicleGrouping.SplitByPlates(
                        [.. files.Select(file => new WhatsAppPlatedPicture(
                            file.Image.MessageId, file.Image.TimestampUtc, taken[file.Image.MessageId]) { AlbumKey = file.Image.AlbumKey })],
                        burst.ChatLinkedRegistrations)
                    .Select(cut => files.Where(file => cut.Contains(file.Image.MessageId)).ToList())
            ];

            // Second gate, per vehicle: a run every picture of which is held is
            // judged as the whole run it is (before any size cut), scoped to its own
            // Case when its links declare one; the vehicles not held go on.
            if (runs.Count > 1)
            {
                var kept = new List<List<BurstFile>>(runs.Count);
                foreach (var run in runs)
                {
                    var runDeclared = WhatsAppVehicleGrouping.DestinationOf(
                        null,
                        [.. run.Select(file => file.Image.MessageId)],
                        burst.LinkedCaseIds,
                        burst.StaffLinkedCaseIds ?? burst.LinkedCaseIds,
                        burst.CaseRegistrations).DeclaredCaseId;
                    var runHeld = runDeclared is null
                        ? held
                        : await HeldHashesAsync(run, runDeclared, cancellationToken);
                    if (!AllHeld(run, runHeld))
                    {
                        kept.Add(run);
                        continue;
                    }

                    if (!await MarkHeldAsync(run, runDeclared, null, now, cancellationToken))
                    {
                        // Changed underneath: nothing more is claimed this pass.
                        return (0, setAside.Count, alreadyHeld);
                    }

                    alreadyHeld += run.Count;
                }

                if (kept.Count == 0)
                {
                    return (0, setAside.Count, alreadyHeld);
                }

                runs = kept;
            }
        }

        // Every part of every run is claimed in one step before any is
        // submitted, so a stop between two parts leaves each of them pending
        // with its plate rather than the later ones back in the list alone.
        var typedInput = runs.Count == 1 ? burst.TypedRegistration : null;
        var budget = IntakeEnvelopeLimits.MaximumBatchContentLength - IntakeEnvelopeLimits.MultipartOverhead;
        var parts = new List<WhatsAppBurstClaim>();
        foreach (var run in runs)
        {
            // Only now, with each vehicle's pictures settled, is a run too large
            // for one submission cut by its size, in picture order.
            var chunks = Chunks(run, budget);
            var isCut = chunks.Count > 1;

            // A size cut is transport, not grouping: the run's destination is
            // judged on every picture of the run as grouped before the cut (the
            // vehicle's set where the plates cut it, the whole burst where not),
            // and every part takes it, whichever part a link touches.
            var runDestination = WhatsAppVehicleGrouping.DestinationOf(
                typedInput,
                [.. run.Select(file => file.Image.MessageId)],
                burst.LinkedCaseIds,
                burst.StaffLinkedCaseIds ?? burst.LinkedCaseIds,
                burst.CaseRegistrations);
            var identifiedByPlate = runDestination is { DeclaredCaseId: null, TypedRegistration: null };
            var unresolved = isCut && identifiedByPlate && reads is not null && RunFailed(run, reads);
            var inherited = isCut && identifiedByPlate && !unresolved && reads is not null
                ? PlateOf(run, reads, burst.ChatLinkedRegistrations)
                : null;
            foreach (var chunk in chunks)
            {
                parts.Add(ClaimOf(burst, chunk, runDestination, typedInput, inherited, unresolved, isCut ? run[0].Image.MessageId : null));
            }
        }

        // Freeze membership durably before any externally visible intake call.
        // If another pass claimed or changed any member meanwhile, nothing is
        // claimed or marked, and the messages settle again on the next pass.
        var claimed = await store.ClaimAllAsync(parts, now, cancellationToken);
        if (claimed is null)
        {
            return (0, setAside.Count, alreadyHeld);
        }

        var submitted = 0;
        var skipped = setAside.Count;
        foreach (var part in claimed)
        {
            var outcome = await SubmitPartAsync(part, now, cancellationToken);
            submitted += outcome.Submitted;
            skipped += outcome.Skipped;
        }

        return (submitted, skipped, alreadyHeld);
    }

    /// <summary>Of the hashes of these pictures, those Pegasus already holds.</summary>
    private async Task<HashSet<string>> HeldHashesAsync(
        List<BurstFile> files, Guid? declaredCaseId, CancellationToken cancellationToken)
    {
        string[] hashes = [.. files.Select(file => file.Image.Sha256).OfType<string>().Distinct(StringComparer.Ordinal)];
        return hashes.Length == 0
            ? new(StringComparer.Ordinal)
            : new(await store.FindHeldHashesAsync(hashes, declaredCaseId, cancellationToken), StringComparer.Ordinal);
    }

    /// <summary>True when every picture has a hash and Pegasus holds it.</summary>
    private static bool AllHeld(List<BurstFile> files, HashSet<string> held) =>
        files.Count > 0 && files.All(file => file.Image.Sha256 is { } sha && held.Contains(sha));

    private Task<bool> MarkHeldAsync(
        List<BurstFile> files,
        Guid? declaredCaseId,
        string? typedRegistration,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        store.MarkAlreadyHeldAsync(
            new(
                [.. files.Select(file => new WhatsAppHeldPicture(
                    file.Image.MessageId, file.Image.StagedBlobKey, file.Image.Sha256!))],
                declaredCaseId,
                typedRegistration),
            now,
            cancellationToken);

    /// <summary>A run cut into consecutive parts of at most <paramref name="budget"/> bytes each.</summary>
    private static List<List<BurstFile>> Chunks(List<BurstFile> run, long budget)
    {
        var chunks = new List<List<BurstFile>>();
        long total = 0;
        foreach (var file in run)
        {
            if (chunks.Count == 0 || total + file.Length > budget)
            {
                chunks.Add([]);
                total = 0;
            }

            chunks[^1].Add(file);
            total += file.Length;
        }

        return chunks;
    }

    /// <summary>
    /// True when a plate read of the run failed or was unavailable. The vehicles
    /// of such a run are not told apart, whole or cut by size: staff check it.
    /// </summary>
    private static bool RunFailed(List<BurstFile> run, Dictionary<Guid, WhatsAppStoredPlateRead> reads) =>
        run.Any(file => reads[file.Image.MessageId].Outcome
            is VrmRecognitionOutcomeKind.TechnicalFailure or VrmRecognitionOutcomeKind.Unavailable);

    /// <summary>The one registration the plates of a run read, or null when they read none or several.</summary>
    private static string? PlateOf(
        List<BurstFile> run,
        Dictionary<Guid, WhatsAppStoredPlateRead> reads,
        IReadOnlyList<string>? linkedRegistrations)
    {
        var registrations = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(
            run.Select(file => new ImageIntakeGroupMemberRecognition(
                file.Image.MessageId,
                true,
                reads[file.Image.MessageId].Outcome,
                reads[file.Image.MessageId].Registration,
                reads[file.Image.MessageId].Confidence)),
            linkedRegistrations);
        return registrations is [var only] ? only : null;
    }

    /// <summary>
    /// The plate read of each picture, taken now and kept on its message when
    /// it was not taken before; null when the pass's reading budget ran out
    /// first, so the set waits for the next pass.
    /// </summary>
    private async Task<Dictionary<Guid, WhatsAppStoredPlateRead>?> ReadPlatesAsync(
        List<BurstFile> files,
        PlateReadBudget plateReads,
        CancellationToken cancellationToken)
    {
        var reads = new Dictionary<Guid, WhatsAppStoredPlateRead>(files.Count);
        foreach (var file in files)
        {
            var image = file.Image;

            // A read kept for the file the message holds now is of these bytes:
            // a staged file is named by its content.
            if (image.PlateRead is { } stored)
            {
                reads[image.MessageId] = stored;
                continue;
            }

            if (plateReads.Remaining == 0)
            {
                return null;
            }

            var content = await staging.ReadAsync(image.StagedBlobKey, cancellationToken);
            if (content is not { Length: > 0 } bytes)
            {
                return null;
            }

            plateReads.Remaining--;
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes.Span));
            VrmRecognitionResult result;
            try
            {
                result = await recognition!.RecognizeAsync(bytes, cancellationToken);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                result = new(
                    VrmRecognitionOutcomeKind.TechnicalFailure,
                    [],
                    "unavailable",
                    "0",
                    string.Empty,
                    "recognition_failure",
                    "Vehicle-registration recognition failed for this image.");
            }

            var read = ImageIntakeAutomation.OfferedRead(result, image.StagedBlobKey, sha256);
            if (!await store.RecordPlateReadAsync(image.MessageId, read, cancellationToken))
            {
                // Another pass kept a read of these bytes first, and the group
                // must be judged by the read that stands.
                return null;
            }

            reads[image.MessageId] = read;
        }

        return reads;
    }

    private static WhatsAppBurstClaim ClaimOf(
        WhatsAppBurst burst,
        List<BurstFile> files,
        WhatsAppSetDestination destination,
        string? typedInput,
        string? inheritedPlate,
        bool runUnresolved,
        Guid? runKey)
    {
        var first = files[0].Image.MessageId;
        var members = files
            .Select((file, ordinal) => new WhatsAppBurstClaimMember(
                file.Image.MessageId,
                ordinal,
                WhatsAppBurstIntake.MemberToken(first, ordinal),
                file.Image.TimestampUtc,
                file.Image.StagedBlobKey,
                file.Image.MimeType,
                file.Image.FileName))
            .ToList();
        return new WhatsAppBurstClaim(
            first,
            burst.ChatId,
            WhatsAppBurstIntake.GroupToken(first),
            destination.DeclaredCaseId,
            files[0].Image.TimestampUtc,
            members)
        {
            TypedRegistration = destination.TypedRegistration,
            TypedInput = typedInput,
            InheritedPlateRegistration = inheritedPlate,
            RunUnresolved = runUnresolved,
            RunKey = runKey
        };
    }

    /// <summary>Reads a claimed part's files and submits it; a file gone since the claim leaves it pending.</summary>
    private async Task<(int Submitted, int Skipped)> SubmitPartAsync(
        WhatsAppBurstClaim claimed,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var loaded = new List<(WhatsAppBurstClaimMember Member, byte[] Content)>(claimed.Members.Count);
        foreach (var member in claimed.Members.OrderBy(item => item.Ordinal))
        {
            var content = await staging.ReadAsync(member.StagedBlobKey, cancellationToken);
            if (content is not { Length: > 0 } read)
            {
                // The file went between looking and claiming: the claim stays
                // pending and the next pass recovers it by its own rules.
                return (0, 0);
            }

            loaded.Add((member, read.ToArray()));
        }

        return await SubmitClaimedAsync(claimed, loaded, now, cancellationToken);
    }

    private async Task<(int Submitted, int Skipped)> SubmitClaimedAsync(
        WhatsAppBurstClaim claim,
        List<(WhatsAppBurstClaimMember Member, byte[] Content)> files,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await submission.ExecuteStreamedAsync(
                new(
                    claim.SubmissionToken,
                    IntakeActorIdentity.WhatsAppBurst,
                    claim.FirstTimestampUtc,
                    [.. files.Select(file => new StreamedGroupedIntakeFile(
                        file.Member.Ordinal,
                        new(
                            file.Member.FileName,
                            file.Member.MimeType,
                            file.Content.Length,
                            _ => ValueTask.FromResult<Stream>(new MemoryStream(file.Content, writable: false)),
                            file.Member.TimestampUtc,
                            IntakeActorIdentity.WhatsAppBurst,
                            new(IntakeSourceChannel.WhatsApp, file.Member.MemberToken))))],
                    IntakeSourceChannel.WhatsApp,
                    null,
                    claim.DeclaredCaseId) { ExpectedClaimedAtUtc = claim.ClaimedAtUtc },
                cancellationToken);
            await store.CompleteClaimAsync(claim.FirstMessageId, now, claim, cancellationToken);
            return (files.Count, 0);
        }
        catch (IntakeSubmissionGroupSupersededException)
        {
            return (0, 0);
        }
        catch (Exception exception) when (exception is InvalidDataException or IntakeSourceIdentityConflictException)
        {
            // If every member was already committed durably before this error,
            // complete the claim rather than abandoning already-published receipts.
            if (await store.TryCompleteCommittedClaimAsync(claim.FirstMessageId, now, claim, cancellationToken))
            {
                return (files.Count, 0);
            }

            // The group this burst names was submitted before with other
            // members or files than these: it cannot be submitted again,
            // so its unsubmitted images are set aside rather than tried every
            // minute while any member with a durable receipt keeps its token.
            await store.AbandonClaimAsSkippedAsync(claim.FirstMessageId, now, claim, cancellationToken);
            return (0, files.Count);
        }
    }
}
