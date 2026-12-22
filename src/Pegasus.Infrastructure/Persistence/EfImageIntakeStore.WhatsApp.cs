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

        // Start at open records whose Submitted claim is due. They are few, so
        // the cost follows them and not the history of every chat. SQL Server
        // orders the rows, uniqueidentifier included; every step below keeps that order.
        var retryBefore = now - ReconcileLinkedWhatsAppBursts.RetryDelay;
        var due = await (
            from open in images.Concat(items)
            join submission in db.IntakeSubmissionGroups on open.GroupId equals submission.Id
            join claim in db.Set<WhatsAppBurstClaimEntity>()
                on EF.Functions.Collate(submission.SubmissionToken, PegasusDbContext.BinaryCollation) equals claim.SubmissionToken
            where claim.State == WhatsAppBurstClaimStates.Submitted && submission.SourceChannel == "whatsapp"
                && (claim.LastAttemptedAtUtc == null || claim.LastAttemptedAtUtc <= retryBefore)
                && submission.DiscardedAtUtc == null
            orderby claim.LastAttemptedAtUtc, claim.FirstTimestampUtc, claim.FirstMessageId
            select new
            {
                claim.FirstMessageId, GroupId = submission.Id, open.ImageId, open.Version,
                claim.StaffChosen, claim.TypedRegistration
            })
            .AsNoTracking().ToArrayAsync(cancellationToken);
        if (due.Length == 0)
        {
            return [];
        }

        // A size cut is transport, not grouping: the parts of a cut run are judged
        // on every surviving picture of the whole run, any other claim on its own.
        // A picture split off to another record says nothing about this one.
        var claimIds = due.Select(row => row.FirstMessageId).Distinct().ToArray();
        var splitOff = SplitOffTokens(db);
        var judgedRows = await (
            from claim in db.Set<WhatsAppBurstClaimEntity>()
            where EF.Parameter(claimIds).Contains(claim.FirstMessageId)
            from part in db.Set<WhatsAppBurstClaimEntity>()
            where part.FirstMessageId == claim.FirstMessageId || (claim.RunKey != null && part.RunKey == claim.RunKey)
            join member in db.Set<WhatsAppBurstClaimMemberEntity>() on part.FirstMessageId equals member.FirstMessageId
            join message in db.Set<RetainedWhatsAppMessageEntity>() on member.MessageId equals message.Id
            where message.RevokedAtUtc == null && !splitOff.Contains(member.MemberToken)
            select new { ClaimId = claim.FirstMessageId, PartId = part.FirstMessageId, member.MessageId })
            .AsNoTracking().ToArrayAsync(cancellationToken);
        if (judgedRows.Length == 0)
        {
            return [];
        }

        var judged = judgedRows.ToLookup(row => row.ClaimId);
        var facts = await WhatsAppDestinationLinks.ReadAsync(
            db, judgedRows.Select(row => row.MessageId).Distinct().ToArray(), cancellationToken);

        // The filing owners decide, exactly as the write rechecks: one rule
        // whenever the links are made. A set staff chose by hand goes by any
        // eligible link; an automatic one by a link staff or Automation made
        // on every picture, or else by its typed registration.
        Guid? Destination(Guid claimId, bool staffChosen, string? typedRegistration)
        {
            var rows = judged[claimId].ToArray();
            if (!rows.Any(row => row.PartId == claimId))
            {
                return null;
            }

            Guid[] ids = [.. rows.Select(row => row.MessageId)];
            return staffChosen
                ? WhatsAppBurstIntake.DeclaredCase(
                    [.. ids.Select(id => (IReadOnlyCollection<Guid>)(facts.Linked.GetValueOrDefault(id) ?? []))])
                : WhatsAppVehicleGrouping.DestinationOf(
                    typedRegistration, ids, facts.Linked, facts.Staff, facts.Registrations).DeclaredCaseId;
        }

        var candidates = new List<LinkedWhatsAppBurst>();
        foreach (var open in due)
        {
            if (Destination(open.FirstMessageId, open.StaffChosen, open.TypedRegistration) is { } caseId)
            {
                candidates.Add(new(open.FirstMessageId, open.GroupId, caseId, open.ImageId, open.Version));
            }
        }
        if (candidates.Count == 0)
        {
            return [];
        }

        // Do not let an archive or an edit make an ambiguous choice unique:
        // the Cases were judged above, before this.
        var caseIds = candidates.Select(row => row.CaseId).Distinct().ToArray();
        var held = (await db.CaseWorkflows.AsNoTracking()
            .Where(row => EF.Parameter(caseIds).Contains(row.CaseId)
                && (row.ArchivedAtUtc != null || row.EditLeaseExpiresAtUtc > now))
            .Select(row => row.CaseId).ToArrayAsync(cancellationToken)).ToHashSet();

        // A receipt still settling, or one already decided, holds the record.
        // Registration stamps the origin too. A sibling outside that record
        // keeps its own decision.
        var groupIds = candidates.Select(row => row.GroupId).Distinct().ToArray();
        var holding = await (
            from member in db.IntakeSubmissionGroupMembers
            join work in db.IntakeWorkItems on member.StagedReceiptId equals work.StagedReceiptId
            where EF.Parameter(groupIds).Contains(member.GroupId)
            let settling = work.State != "completed" || work.ProcessedReceiptId == null
            let decided = db.IntakeManualAssociations.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId)
                || db.CaseIntakeLinks.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId)
            where settling || decided
            select new
            {
                member.GroupId,
                Settling = settling,
                Registered = db.IntakeMutationHistory.Any(history =>
                    history.IntakeReceiptId == work.ProcessedReceiptId && history.EventType == "image_intake_registered")
            })
            .AsNoTracking().ToArrayAsync(cancellationToken);
        return [.. candidates.Where(candidate => !held.Contains(candidate.CaseId)
                && !holding.Any(row => row.GroupId == candidate.GroupId
                    && (row.Settling || candidate.ImageIntakeId is null || row.Registered)))
            .Take(maximumItems)];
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

        // The parts of a run cut by size are judged on every surviving picture of the run
        // that was not split off to another record.
        var splitOff = SplitOffTokens(db);
        var judged = claimed.RunKey is { } runKey
            ? await (from sibling in db.Set<WhatsAppBurstClaimEntity>()
                     join member in db.Set<WhatsAppBurstClaimMemberEntity>() on sibling.FirstMessageId equals member.FirstMessageId
                     join message in db.Set<RetainedWhatsAppMessageEntity>() on member.MessageId equals message.Id
                     where sibling.RunKey == runKey && message.RevokedAtUtc == null
                         && !splitOff.Contains(member.MemberToken)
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
