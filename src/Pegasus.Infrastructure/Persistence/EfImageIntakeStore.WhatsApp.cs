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
        // One standing link per message and Case. Only a Case whose count
        // equals the number of unrevoked messages is common to the burst.
        // Exclude incomplete and ambiguous sets before taking the page.
        var members = from member in db.Set<WhatsAppBurstClaimMemberEntity>()
                      join message in db.Set<RetainedWhatsAppMessageEntity>() on member.MessageId equals message.Id
                      where message.RevokedAtUtc == null
                      select member;
        var counts = from member in members
                     join link in db.Set<WhatsAppMessageCaseLinkEntity>() on member.MessageId equals link.MessageId
                     where link.UnlinkedAtUtc == null
                     group link by new { member.FirstMessageId, link.CaseId } into links
                     select new { links.Key.FirstMessageId, links.Key.CaseId, Count = links.Count() };
        var common = counts.Where(row => row.Count == members.Count(member => member.FirstMessageId == row.FirstMessageId));
        var awaiting = ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var items = db.UnidentifiedItems.Where(item => item.OriginKind == nameof(UnidentifiedOriginKind.SubmissionGroup)
            && item.State == nameof(UnidentifiedState.Open));
        return await (
            from claim in db.Set<WhatsAppBurstClaimEntity>()
            join submission in db.IntakeSubmissionGroups
                on claim.SubmissionToken equals EF.Functions.Collate(submission.SubmissionToken, PegasusDbContext.BinaryCollation)
            join destination in common on claim.FirstMessageId equals destination.FirstMessageId
            join record in db.ImageIntakes on (Guid?)submission.Id equals record.SubmissionGroupId into records
            from image in records.DefaultIfEmpty()
            join open in items on submission.Id equals open.OriginId into unidentified
            from item in unidentified.DefaultIfEmpty()
            where claim.State == WhatsAppBurstClaimStates.Submitted && submission.SourceChannel == "whatsapp"
                && submission.DiscardedAtUtc == null
                && (image != null ? image.LifecycleState == awaiting : item != null)
                && !common.Any(other => other.FirstMessageId == claim.FirstMessageId && other.CaseId != destination.CaseId)
                && !(from member in db.IntakeSubmissionGroupMembers
                     join work in db.IntakeWorkItems on member.StagedReceiptId equals work.StagedReceiptId
                     where member.GroupId == submission.Id && (work.State != "completed" || work.ProcessedReceiptId == null
                         || db.IntakeManualAssociations.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId)
                         || db.CaseIntakeLinks.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId))
                     select member).Any()
            orderby claim.LastAttemptedAtUtc, claim.FirstTimestampUtc, claim.FirstMessageId
            select new LinkedWhatsAppBurst(claim.FirstMessageId, submission.Id, destination.CaseId,
                image == null ? null : image.Id, image == null ? item.Version : image.LifecycleVersion))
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
            || (registered is not null && !registered.ToHashSet().SetEquals(roster.Select(row => row.Id))))
        {
            throw new IntakeVersionConflictException();
        }

        var ids = roster.Where(row => row.RevokedAtUtc is null).Select(row => row.MessageId).ToArray();
        var links = (await db.Set<WhatsAppMessageCaseLinkEntity>()
            .Where(row => ids.Contains(row.MessageId) && row.UnlinkedAtUtc == null)
            .Select(row => new { row.MessageId, row.CaseId }).ToArrayAsync(cancellationToken))
            .ToLookup(row => row.MessageId, row => row.CaseId);
        if (WhatsAppBurstIntake.DeclaredCase([.. ids.Select(id => links[id].ToArray())]) != authority.Case.Id)
        {
            throw new IntakeAssociationConflictException("The WhatsApp links changed before filing.");
        }

        var request = new LinkIntakeGroupRequest(burst.GroupId, authority.Case.Id, authority.Version, string.Empty,
            BurstActor, [.. roster.Select(row => new LinkIntakeGroupMember(row.Id, row.Version, $"declared-destination:{row.Id:N}"))]);
        await EfIntakeMutationStore.ApplyGroupLinksAsync(db, dashboardReaderGate, authority, request,
            allMembersLinked: true, WhatsAppBurstIntake.DeclaredDestinationReason,
            (timeProvider ?? TimeProvider.System).GetUtcNow(), cancellationToken);
    }
}
