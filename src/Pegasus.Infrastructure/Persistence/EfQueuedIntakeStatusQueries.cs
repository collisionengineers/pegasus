using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfQueuedIntakeStatusQueries(
    IDbContextFactory<PegasusDbContext> contextFactory) : IQueuedIntakeStatusQueries
{
    public Task<QueuedIntakeStatus?> GetAsync(
        Guid stagedReceiptId,
        CancellationToken cancellationToken = default) =>
        FindAsync(item => item.Id == stagedReceiptId, cancellationToken);

    /// <summary>One statement whatever the number of staged receipts.</summary>
    public async Task<IReadOnlyList<QueuedIntakeStatus>> GetManyAsync(
        IReadOnlyCollection<Guid> stagedReceiptIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stagedReceiptIds);
        var ids = stagedReceiptIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.IntakeStagedReceipts
            .AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .Select(Row)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(Map)];
    }

    public Task<QueuedIntakeStatus?> FindBySourceIdentityAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        var channel = EfIntakeReceiptStore.ToCode(sourceIdentity.Channel);
        return FindAsync(
            item => item.SourceChannel == channel
                && item.ExternalReceiptToken == sourceIdentity.ExternalReceiptToken,
            cancellationToken);
    }

    public async Task<IntakeStagedReceipt?> GetStagedReceiptAsync(
        Guid stagedReceiptId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.IntakeStagedReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == stagedReceiptId, cancellationToken);
        return entity is null ? null : EfIntakeWorkStore.Map(entity);
    }

    public async Task<DeclaredCaseUploadStatus> GetDeclaredCaseUploadsAsync(
        Guid caseId,
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linkedToCase = CurrentIntakeAssociations.ReceiptIdsLinkedTo(context, caseId);
        var rows = await context.IntakeStagedReceipts
            .AsNoTracking()
            .Where(item => item.DeclaredCaseId == caseId
                && item.SourceChannel == "manual_upload"
                && (item.ReceivedAtUtc >= sinceUtc
                    || item.WorkItem == null
                    || (item.WorkItem.State != "completed" && item.WorkItem.State != "failed")
                    || (item.WorkItem.CompletedAtUtc != null && item.WorkItem.CompletedAtUtc >= sinceUtc)
                    || item.WorkItem.DueAtUtc >= sinceUtc))
            .Select(item => new
            {
                item.Id,
                HasDuplicate = context.Set<CaseImageFilingEntity>().Any(filing =>
                    filing.CaseId == caseId && !filing.OwnsHash && filing.OverriddenAtUtc == null
                    && filing.ReleasedAtUtc == null
                    && (filing.StagedReceiptId == item.Id
                        || item.WorkItem != null && context.IntakeAssets.Any(asset =>
                            asset.Id == filing.IntakeAssetId && asset.IntakeReceiptId == item.WorkItem.ProcessedReceiptId))),
                GroupId = context.IntakeSubmissionGroupMembers
                    .Where(member => member.StagedReceiptId == item.Id)
                    .Select(member => (Guid?)member.GroupId).FirstOrDefault(),
                State = item.WorkItem == null ? null : item.WorkItem.State,
                LinkedToCase = item.WorkItem != null
                    && item.WorkItem.ProcessedReceiptId != null
                    && linkedToCase.Contains(item.WorkItem.ProcessedReceiptId.Value),
                HasAnyManualAssociation = item.WorkItem != null
                    && item.WorkItem.ProcessedReceiptId != null
                    && context.IntakeManualAssociations.Any(assoc =>
                        assoc.IntakeReceiptId == item.WorkItem.ProcessedReceiptId.Value)
            })
            .ToArrayAsync(cancellationToken);
        if (rows.Length == 0)
        {
            return DeclaredCaseUploadStatus.None;
        }

        var pending = 0;
        var retainedUnlinked = 0;
        var failed = 0;
        foreach (var row in rows)
        {
            if (row.State is null)
            {
                pending++;
                continue;
            }

            var status = QueuedIntakeStatusKinds.FromWorkState(EfIntakeWorkStore.ParseState(row.State));
            if (status is QueuedIntakeStatusKind.Received or QueuedIntakeStatusKind.Processing)
            {
                pending++;
            }
            else if (row.LinkedToCase)
            {
                // Actual filing on this Case takes precedence over a later
                // post-association processing failure: never ask staff to
                // re-upload a file that is already on the Case.
            }
            else if (status == QueuedIntakeStatusKind.Failed)
            {
                failed++;
            }
            else if (!row.HasAnyManualAssociation)
            {
                // Completed work item whose receipt never reached this Case
                // (e.g. Case archived between POST and worker drain). A
                // deliberate staff unlink leaves an inactive manual association
                // row and is not reported as an unfiled upload.
                retainedUnlinked++;
            }
        }

        return new(pending, retainedUnlinked, failed)
        {
            DuplicateUploadIds = [.. rows.Where(row => row.HasDuplicate && row.LinkedToCase)
                .DistinctBy(row => row.GroupId ?? row.Id).Select(row => row.Id)]
        };
    }

    private async Task<QueuedIntakeStatus?> FindAsync(
        Expression<Func<IntakeStagedReceiptEntity, bool>> predicate,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var staged = await context.IntakeStagedReceipts
            .AsNoTracking()
            .Where(predicate)
            .Select(Row)
            .SingleOrDefaultAsync(cancellationToken);
        return staged is null ? null : Map(staged);
    }

    private static readonly Expression<Func<IntakeStagedReceiptEntity, StatusRow>> Row =
        item => new StatusRow(
            item.Id,
            item.SourceFileName,
            item.ReceivedAtUtc,
            item.MediaType,
            item.SourceHash,
            item.WorkItem!.State,
            item.WorkItem.DueAtUtc,
            item.WorkItem.ProcessedReceiptId,
            item.WorkItem.FailureCode);

    private static QueuedIntakeStatus Map(StatusRow staged)
    {
        // The due time is a retry fact only: every other state carries a due
        // time meaning something else (the next dispatch sweep, the lease
        // expiry), which no surface should read as "this cannot move yet".
        var workState = EfIntakeWorkStore.ParseState(staged.State);
        return new(
            staged.Id,
            staged.SourceFileName,
            staged.ReceivedAtUtc,
            QueuedIntakeStatusKinds.FromWorkState(workState),
            staged.ProcessedReceiptId,
            staged.FailureCode,
            workState == IntakeWorkState.RetryScheduled
                && staged.FailureCode != HoldingFolderNotFoundException.FailureCode
                ? staged.DueAtUtc
                : null,
            staged.MediaType,
            staged.SourceHash);
    }

    private sealed record StatusRow(
        Guid Id,
        string SourceFileName,
        DateTimeOffset ReceivedAtUtc,
        string MediaType,
        string SourceHash,
        string State,
        DateTimeOffset DueAtUtc,
        Guid? ProcessedReceiptId,
        string? FailureCode);
}
