using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

public sealed partial class EfImageIntakeStore
{
    private static readonly ActionActor BurstActor = ActionActor.SystemWorker(WhatsAppCaseAssociationPolicy.SystemActorId);

    public async Task<IReadOnlyList<LinkedWhatsAppBurst>> ListLinkedBurstsAsync(
        int maximumItems, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var awaiting = ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var images = db.ImageIntakes.Where(row => row.SourceChannel == "whatsapp"
                && row.LifecycleState == awaiting && row.SubmissionGroupId != null)
            .Select(row => new { GroupId = row.SubmissionGroupId!.Value, ImageId = (Guid?)row.Id, Version = row.LifecycleVersion });
        var items = db.UnidentifiedItems.Where(row => row.OriginKind == nameof(UnidentifiedOriginKind.SubmissionGroup)
                && row.State == nameof(UnidentifiedState.Open)
                && !db.ImageIntakes.Any(image => image.SubmissionGroupId == row.OriginId))
            .Select(row => new { GroupId = row.OriginId, ImageId = (Guid?)null, row.Version });

        // Start at open records. Only a link on the first surviving member
        // can be common to the whole set. Check that member's choices against
        // this claim's other members, without grouping the history of every chat.
        var members = from member in db.Set<WhatsAppBurstClaimMemberEntity>()
                      join message in db.Set<RetainedWhatsAppMessageEntity>() on member.MessageId equals message.Id
                      where message.RevokedAtUtc == null
                      select member;
        var links = WhatsAppDestinationLinks.Query(db);
        var retryBefore = now - ReconcileLinkedWhatsAppBursts.RetryDelay;
        return await (
            from open in images.Concat(items)
            join submission in db.IntakeSubmissionGroups on open.GroupId equals submission.Id
            join claim in db.Set<WhatsAppBurstClaimEntity>()
                on EF.Functions.Collate(submission.SubmissionToken, PegasusDbContext.BinaryCollation) equals claim.SubmissionToken
            join destination in links on members.Where(member => member.FirstMessageId == claim.FirstMessageId)
                .OrderBy(member => member.Ordinal).Select(member => (Guid?)member.MessageId).FirstOrDefault()
                equals (Guid?)destination.MessageId
            where claim.State == WhatsAppBurstClaimStates.Submitted && submission.SourceChannel == "whatsapp"
                && (claim.LastAttemptedAtUtc == null || claim.LastAttemptedAtUtc <= retryBefore)
                && submission.DiscardedAtUtc == null
                && !members.Any(member => member.FirstMessageId == claim.FirstMessageId
                    && !links.Any(link => link.MessageId == member.MessageId && link.CaseId == destination.CaseId))
                // A set staff chose by hand goes by any eligible link. An automatic set
                // goes to a Case staff or Automation linked every picture to; a link the
                // system made alone files nothing, except for a set the sender typed a
                // registration for when the Case carries it.
                && (claim.StaffChosen
                    || (claim.TypedRegistration != null
                        && db.CaseMatchIndex.Any(index => index.CaseId == destination.CaseId
                            && index.NormalizedVrm == claim.TypedRegistration))
                    || !members.Any(member => member.FirstMessageId == claim.FirstMessageId
                        && !links.Any(link => link.MessageId == member.MessageId && link.CaseId == destination.CaseId
                            && link.LinkedByActor != WhatsAppCaseAssociationPolicy.SystemActorId)))
                // A size cut is transport, not grouping: a part of a cut run is filed
                // only when the link stands on every surviving picture of the whole run.
                && (claim.RunKey == null
                    || !members.Any(runMember =>
                        db.Set<WhatsAppBurstClaimEntity>().Any(sibling => sibling.RunKey == claim.RunKey
                            && sibling.FirstMessageId == runMember.FirstMessageId)
                        && !links.Any(link => link.MessageId == runMember.MessageId && link.CaseId == destination.CaseId)))
                && (claim.RunKey == null || claim.StaffChosen
                    || (claim.TypedRegistration != null
                        && db.CaseMatchIndex.Any(index => index.CaseId == destination.CaseId
                            && index.NormalizedVrm == claim.TypedRegistration))
                    || !members.Any(runMember =>
                        db.Set<WhatsAppBurstClaimEntity>().Any(sibling => sibling.RunKey == claim.RunKey
                            && sibling.FirstMessageId == runMember.FirstMessageId)
                        && !links.Any(link => link.MessageId == runMember.MessageId && link.CaseId == destination.CaseId
                            && link.LinkedByActor != WhatsAppCaseAssociationPolicy.SystemActorId)))
                // Another Case competes only if it too stands on every picture judged
                // together: the claim's own, or for a cut run every part's.
                && !links.Any(other => other.MessageId == destination.MessageId && other.CaseId != destination.CaseId
                    && ((claim.RunKey == null
                            && !members.Any(member => member.FirstMessageId == claim.FirstMessageId
                                && !links.Any(link => link.MessageId == member.MessageId && link.CaseId == other.CaseId)))
                        || (claim.RunKey != null
                            && !members.Any(runMember =>
                                db.Set<WhatsAppBurstClaimEntity>().Any(sibling => sibling.RunKey == claim.RunKey
                                    && sibling.FirstMessageId == runMember.FirstMessageId)
                                && !links.Any(link => link.MessageId == runMember.MessageId && link.CaseId == other.CaseId)))))
                // Do not let an archive or an edit make an ambiguous choice unique.
                && !db.CaseWorkflows.Any(row => row.CaseId == destination.CaseId
                    && (row.ArchivedAtUtc != null || row.EditLeaseExpiresAtUtc > now))
                && !(from member in db.IntakeSubmissionGroupMembers
                     join work in db.IntakeWorkItems on member.StagedReceiptId equals work.StagedReceiptId
                     where member.GroupId == submission.Id
                     // Registration stamps the origin too. A sibling
                     // outside that record keeps its own decision.
                     let decided = db.IntakeManualAssociations.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId)
                         || db.CaseIntakeLinks.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId)
                     let belongs = open.ImageId == null || db.IntakeMutationHistory.Any(history =>
                         history.IntakeReceiptId == work.ProcessedReceiptId && history.EventType == "image_intake_registered")
                     where work.State != "completed" || work.ProcessedReceiptId == null || (decided && belongs)
                     select member).Any()
            orderby claim.LastAttemptedAtUtc, claim.FirstTimestampUtc, claim.FirstMessageId
            select new LinkedWhatsAppBurst(claim.FirstMessageId, submission.Id, destination.CaseId,
                open.ImageId, open.Version))
            .Take(maximumItems).ToArrayAsync(cancellationToken);
    }

    public async Task<Guid?> LinkBurstAsync(LinkedWhatsAppBurst burst, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(burst);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // A refusal or a lost Worker must yield its slot to the next record.
        // Only pending claims use this timestamp for submission retries.
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        await db.Set<WhatsAppBurstClaimEntity>().Where(row => row.FirstMessageId == burst.FirstMessageId
                && row.State == WhatsAppBurstClaimStates.Submitted)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastAttemptedAtUtc, now), cancellationToken);

        if (burst.ImageIntakeId is { } imageId)
        {
            var origin = await db.ImageIntakes.Where(row => row.Id == imageId)
                .Select(row => row.OriginReceiptId).SingleAsync(cancellationToken);
            var record = await MergeAsync(new(imageId, burst.CaseId, BurstActor,
                $"image-intake-merge:{origin:N}", WhatsAppBurstIntake.DeclaredDestinationReason, burst.RecordVersion),
                burst, cancellationToken);
            return record.PendingExternalWorkId;
        }

        await StoreConcurrencyRetry.ExecuteAsync(async token =>
        {
            await using var context = await contextFactory.CreateDbContextAsync(token);
            var frozen = await FrozenMessagesAsync(context, burst, token);
            await using var transaction = await context.Database.BeginSerializableAsync(token);
            await WhatsAppMessageEligibility.Locked(context, frozen).Select(row => row.Id).ToArrayAsync(token);
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, burst.CaseId, token);
            var authority = await CaseMutationGuard.LoadAsync(context, burst.CaseId, token)
                ?? throw new IntakeVersionConflictException();
            authority.RequireMutable(anyLifecycleState: true);
            if (authority.SystemWorkYields((timeProvider ?? TimeProvider.System).GetUtcNow()))
            {
                throw new IntakeAssociationConflictException("The Case is being edited; image merge yields.");
            }
            if (!await context.UnidentifiedItems.AnyAsync(item =>
                    item.OriginKind == nameof(UnidentifiedOriginKind.SubmissionGroup) && item.OriginId == burst.GroupId
                    && item.State == nameof(UnidentifiedState.Open) && item.Version == burst.RecordVersion, token)
                || await context.ImageIntakes.AnyAsync(row => row.SubmissionGroupId == burst.GroupId, token))
            {
                throw new IntakeVersionConflictException();
            }
            await LinkMembersAsync(context, authority, burst, null, token);
            await context.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }, cancellationToken);
        return null;
    }

    private static Task<Guid[]> FrozenMessagesAsync(
        PegasusDbContext db, LinkedWhatsAppBurst burst, CancellationToken cancellationToken) =>
        db.Set<WhatsAppBurstClaimMemberEntity>().Where(row => row.FirstMessageId == burst.FirstMessageId)
            .OrderBy(row => row.MessageId).Select(row => row.MessageId).ToArrayAsync(cancellationToken);

    // Both record kinds run this inside the original destination transaction
    // after taking the message locks and then the workflow or Triage lock.
    private async Task LinkMembersAsync(PegasusDbContext db, CaseMutationGuard authority, LinkedWhatsAppBurst burst,
        Guid[]? registered, CancellationToken cancellationToken)
    {
        var roster = await (
            from claim in db.Set<WhatsAppBurstClaimEntity>()
            join member in db.Set<WhatsAppBurstClaimMemberEntity>() on claim.FirstMessageId equals member.FirstMessageId
            join message in db.Set<RetainedWhatsAppMessageEntity>() on member.MessageId equals message.Id
            join submission in db.IntakeSubmissionGroups
                on claim.SubmissionToken equals EF.Functions.Collate(submission.SubmissionToken, PegasusDbContext.BinaryCollation)
            join slot in db.IntakeSubmissionGroupMembers on new { GroupId = submission.Id, member.Ordinal }
                equals new { slot.GroupId, slot.Ordinal }
            join staged in db.IntakeStagedReceipts on slot.StagedReceiptId equals staged.Id
            join work in db.IntakeWorkItems on staged.Id equals work.StagedReceiptId
            join receipt in db.IntakeReceipts on work.ProcessedReceiptId equals (Guid?)receipt.Id
            where claim.FirstMessageId == burst.FirstMessageId && claim.State == WhatsAppBurstClaimStates.Submitted
                && submission.Id == burst.GroupId && submission.SourceChannel == "whatsapp" && submission.DiscardedAtUtc == null
                && staged.SourceChannel == "whatsapp" && receipt.SourceChannel == "whatsapp" && work.State == "completed"
                && member.MemberToken == EF.Functions.Collate(staged.ExternalReceiptToken, PegasusDbContext.BinaryCollation)
                && member.MemberToken == EF.Functions.Collate(receipt.ExternalReceiptToken, PegasusDbContext.BinaryCollation)
            orderby member.Ordinal
            select new { member.MessageId, message.RevokedAtUtc, submission.ExpectedMemberCount, receipt.Id, receipt.Version })
            .ToArrayAsync(cancellationToken);
        if (roster.Length == 0 || roster.Length != roster[0].ExpectedMemberCount
            || (registered is not null && !registered.ToHashSet().IsSubsetOf(roster.Select(row => row.Id))))
        {
            throw new IntakeVersionConflictException();
        }

        var ids = roster.Where(row => row.RevokedAtUtc is null).Select(row => row.MessageId).ToArray();
        var claimed = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
            .Where(claim => claim.FirstMessageId == burst.FirstMessageId)
            .Select(claim => new { claim.TypedRegistration, claim.StaffChosen, claim.RunKey }).SingleAsync(cancellationToken);

        // The parts of a run cut by size are judged on every surviving picture of the run.
        var judged = claimed.RunKey is { } runKey
            ? await (from sibling in db.Set<WhatsAppBurstClaimEntity>()
                     join member in db.Set<WhatsAppBurstClaimMemberEntity>() on sibling.FirstMessageId equals member.FirstMessageId
                     join message in db.Set<RetainedWhatsAppMessageEntity>() on member.MessageId equals message.Id
                     where sibling.RunKey == runKey && message.RevokedAtUtc == null
                     orderby member.MessageId
                     select member.MessageId).ToArrayAsync(cancellationToken)
            : ids;
        var facts = await WhatsAppDestinationLinks.ReadAsync(db, judged, cancellationToken);
        // A set staff chose by hand goes by any eligible link; an automatic one by
        // its typed registration or a link staff or Automation made.
        var destinationCase = claimed.StaffChosen
            ? WhatsAppBurstIntake.DeclaredCase(
                [.. judged.Select(id => (IReadOnlyCollection<Guid>)(facts.Linked.GetValueOrDefault(id) ?? []))])
            : WhatsAppVehicleGrouping.DestinationOf(
                claimed.TypedRegistration, judged, facts.Linked, facts.Staff, facts.Registrations).DeclaredCaseId;
        if (destinationCase != authority.Case.Id)
        {
            throw new IntakeAssociationConflictException("The WhatsApp links changed before filing.");
        }

        // Every message participates in the choice. A Vehicle images
        // record can hold fewer receipts, for example after a reader failure.
        // The normal merge chooses the receipts. ApplyGroupLinksAsync
        // checks those receipts for earlier associations under the locks.
        var request = new LinkIntakeGroupRequest(burst.GroupId, authority.Case.Id, authority.Version, string.Empty,
            BurstActor, [.. roster.Where(row => registered is null || registered.Contains(row.Id))
                .Select(row => new LinkIntakeGroupMember(row.Id, row.Version, $"declared-destination:{row.Id:N}"))]);
        await EfIntakeMutationStore.ApplyGroupLinksAsync(db, dashboardReaderGate, authority, request,
            request.Members.Count == roster.Length, WhatsAppBurstIntake.DeclaredDestinationReason,
            (timeProvider ?? TimeProvider.System).GetUtcNow(), cancellationToken);
    }
}
