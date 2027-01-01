using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Case-filing replay's page and history rows. The page's eligibility
/// predicate is <see cref="CaseFilingTargetRule"/> in SQL, built from the same
/// state list (<see cref="IntakePromotionTarget.AutomaticPromotionEligibleStates"/>).
/// The replay window's cutoff is the one Core passes in, so this adapter
/// reads no clock of its own.
/// </summary>
/// <remarks>
/// A link with no window (a member of staff's, or one that follows a record)
/// stays in the listing's reach for good, so reading them all each minute
/// costs more with every link ever made. With a <see cref="CaseFilingReplayLook"/>
/// (the Worker's) that is done when a <see cref="WholeLook"/> is due. The
/// looks between ask for the receipts of the links that can be due: those
/// already listed, those linked since, and every pipeline link inside its
/// window. Without one every look is whole.
/// </remarks>
internal sealed class EfCaseFilingReplayStore(
    IDbContextFactory<PegasusDbContext> contextFactory, ICaseCustody custody,
    EfCaseFolderHold? caseFolderHold = null, CaseFilingReplayLook? look = null) : ICaseFilingReplayStore
{
    internal const string ReplayFailedEventType = "replay_failed";
    internal const string ReplayExhaustedEventType = "replay_exhausted";
    internal const string PromotionStartedEventType = "intake_case_evidence_promotion_started";
    internal const string PromotionCompletedEventType = "intake_case_evidence_promotion_completed";
    private const string SystemWorkerKind = nameof(ActorKind.SystemWorker);

    /// <summary>The system work whose association files as a member of staff's does.</summary>
    private static readonly string[] RecordLinkActors = [.. CaseFilingTargetRule.RecordLinkActors];

    // A delayed sweep may miss the last retry entirely. Look only at
    // unbound receipt claims whose original processing has ended. Staff
    // and reach links have no cutoff. Recheck under the destination lock.
    public async Task ReleaseExpiredImagesAsync(DateTimeOffset cutoff, DateTimeOffset now, int maximumItems,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var claims = context.Set<CaseImageFilingEntity>().Where(row => row.OwnsHash && row.VersionId == null
            && (row.OperationKey.StartsWith("case-intake:") || row.OperationKey.StartsWith("upload:")));
        var processingEnded = context.IntakeWorkItems.Where(work => work.State == "completed"
            && work.ProcessedReceiptId != null);
        var prepared =
            from claim in claims
            join asset in context.IntakeAssets on claim.IntakeAssetId equals asset.Id
            join work in processingEnded on asset.IntakeReceiptId equals work.ProcessedReceiptId
            select new { claim.CaseId, work.ProcessedReceiptId };
        var staged =
            from claim in claims
            join work in processingEnded on claim.StagedReceiptId equals work.StagedReceiptId
            where claim.IntakeAssetId == null
            select new { claim.CaseId, work.ProcessedReceiptId };
        var expired =
            from claim in prepared.Concat(staged)
            join link in context.IntakeManualAssociations on claim.ProcessedReceiptId equals link.IntakeReceiptId
            where claim.CaseId == link.CaseId && link.IsActive && link.ActorKind == SystemWorkerKind
                && !RecordLinkActors.Contains(link.ActorSubjectId) && link.LinkedAtUtc <= cutoff
            select new { link.CaseId, link.IntakeReceiptId, link.Version };
        var page = await expired.Distinct().OrderBy(row => row.CaseId).ThenBy(row => row.IntakeReceiptId)
            .Take(maximumItems).ToArrayAsync(cancellationToken);
        foreach (var item in page)
        {
            await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, item.CaseId, cancellationToken);
            if (await expired.AnyAsync(row => row.CaseId == item.CaseId
                && row.IntakeReceiptId == item.IntakeReceiptId && row.Version == item.Version, cancellationToken))
            {
                await EfDocumentCustodyStore.ReleaseReceiptAsync(
                    context, item.CaseId, item.IntakeReceiptId, now, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            context.ChangeTracker.Clear();
        }
    }

    public Task ResolveFailedImageMovesAsync(DateTimeOffset now, int maximumItems, Action<Guid, Exception> onFailure,
        CancellationToken cancellationToken) =>
        EfQueuedCustodyProcessor.ResolveFailedImageMovesAsync(
            contextFactory, custody, now, maximumItems, onFailure, cancellationToken, caseFolderHold: caseFolderHold);

    public async Task<IReadOnlyList<CaseFilingReplayCandidate>> ListDueAsync(
        CaseFilingReplayCursor? after,
        DateTimeOffset systemAssociationCutoff,
        int maximumItems,
        CancellationToken cancellationToken)
    {
        // The store's clock, as the cutoff was taken from it.
        var now = systemAssociationCutoff + IntakeEscapeWindow.Length;
        if (look is null || look.IsWhole(firstPage: after is null, now))
        {
            var page = await ListAsync(after, systemAssociationCutoff, maximumItems, null, null, cancellationToken);
            look?.Read(page.Select(candidate => candidate.ReceiptId), lastPage: page.Count < maximumItems, now);
            return page;
        }

        var receiptIds = await RecentReceiptsAsync(
            look.Listed(), systemAssociationCutoff, now - WholeLook.RecentWindow, cancellationToken);
        if (receiptIds.Length == 0)
        {
            return [];
        }
        var recent = await ListAsync(
            after, systemAssociationCutoff, maximumItems, null, receiptIds, cancellationToken);
        look.Remember(recent.Select(candidate => candidate.ReceiptId));
        return recent;
    }

    /// <summary>
    /// The receipts a look between two whole looks asks for: those listed
    /// since the last one began, and those of the active links that are inside the
    /// pipeline's window or were made since <paramref name="linkedAfter"/>.
    /// It reads the association index alone, and keeps the listing's own
    /// statement to these receipts, which it reaches by their key.
    /// </summary>
    private async Task<Guid[]> RecentReceiptsAsync(
        Guid[] listed,
        DateTimeOffset systemAssociationCutoff,
        DateTimeOffset linkedAfter,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linked = await context.IntakeManualAssociations.AsNoTracking()
            .Where(association => association.IsActive
                && ((association.ActorKind == SystemWorkerKind
                        && association.LinkedAtUtc > systemAssociationCutoff)
                    || (association.ActorKind != SystemWorkerKind
                        && association.LinkedAtUtc > linkedAfter)))
            .Select(association => association.IntakeReceiptId)
            .ToArrayAsync(cancellationToken);
        return [.. listed.Union(linked)];
    }

    public Task<IReadOnlyList<CaseFilingReplayCandidate>> ListFailedForStagedReceiptAsync(
        Guid stagedReceiptId,
        DateTimeOffset systemAssociationCutoff,
        CancellationToken cancellationToken) =>
        ListAsync(null, systemAssociationCutoff, 1, stagedReceiptId, null, cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Globalization",
        "CA1305:Specify IFormatProvider",
        Justification = "The association version is turned into text inside the query, which SQL Server runs as a conversion; no .NET culture applies and only the parameterless call is translated.")]
    private async Task<IReadOnlyList<CaseFilingReplayCandidate>> ListAsync(
        CaseFilingReplayCursor? after,
        DateTimeOffset systemAssociationCutoff,
        int maximumItems,
        Guid? stagedReceiptId,
        Guid[]? receiptIds,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var automaticStates = IntakePromotionTarget.AutomaticPromotionEligibleStates;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var heldCases = await EfCaseFolderHold.Active(context).AsNoTracking()
            .Where(item => item.WorkId != null).Select(item => item.WorkId!.Value)
            .ToArrayAsync(cancellationToken);
        // Each work item beside the receipt it files for. A completed item
        // names its receipt; a failed mailbox item is matched to the receipt
        // of the same message. The two are separate reads joined to the
        // association on the receipt: one join whose condition is either of
        // them compares every association with every work item, which on
        // production was three million page reads a run (#2641).
        var completedWork =
            from item in context.IntakeWorkItems.AsNoTracking()
            where item.State == "completed" && item.ProcessedReceiptId != null
            select new { ReceiptId = item.ProcessedReceiptId, item.StagedReceiptId, item.State };
        var failedWork =
            from item in context.IntakeWorkItems.AsNoTracking()
            join staged in context.IntakeStagedReceipts.AsNoTracking()
                on item.StagedReceiptId equals staged.Id
            from matched in context.IntakeReceipts.AsNoTracking()
            where item.State == "failed"
                && matched.SourceChannel == "mailbox"
                && EF.Functions.Collate(staged.SourceChannel, PegasusDbContext.BinaryCollation)
                    == EF.Functions.Collate(matched.SourceChannel, PegasusDbContext.BinaryCollation)
                && EF.Functions.Collate(staged.ExternalReceiptToken, PegasusDbContext.BinaryCollation)
                    == EF.Functions.Collate(matched.ExternalReceiptToken, PegasusDbContext.BinaryCollation)
                && EF.Functions.Collate(staged.SourceHash, PegasusDbContext.BinaryCollation)
                    == EF.Functions.Collate(matched.SourceHash, PegasusDbContext.BinaryCollation)
            select new { ReceiptId = (Guid?)matched.Id, item.StagedReceiptId, item.State };
        var listed =
            from association in context.IntakeManualAssociations.AsNoTracking()
            join receipt in context.IntakeReceipts.AsNoTracking()
                on association.IntakeReceiptId equals receipt.Id
            join work in completedWork.Concat(failedWork)
                on (Guid?)receipt.Id equals work.ReceiptId
            join workflowRow in context.CaseWorkflows.AsNoTracking()
                on association.CaseId equals workflowRow.CaseId into workflows
            from workflow in workflows.DefaultIfEmpty()
            where association.IsActive
                && (stagedReceiptId == null || (work.StagedReceiptId == stagedReceiptId && work.State == "failed"))
                && (work.State == "completed"
                    || (work.State == "failed"
                        && context.IntakeMutationHistory.Any(history => history.IntakeReceiptId == receipt.Id
                            && history.CaseId == association.CaseId
                            && history.EventType == "intake_case_linked"
                            && EF.Functions.Collate(history.OperationKey, PegasusDbContext.BinaryCollation)
                                == EF.Functions.Collate(association.LastOperationKey, PegasusDbContext.BinaryCollation)
                            && history.AfterJson != null
                            && history.AfterJson.Contains("\"TerminalFilingAuthorized\":true"))))
                && receipt.Decision != "image_intake_registered"
                // A pipeline association files within two hours
                // of being made; a member of staff's has no window, nor has
                // one that follows a record's merge. Each disjunct
                // names its ActorKind, so both are ranges on the association
                // index's leading column.
                && ((association.ActorKind == SystemWorkerKind
                        && (association.LinkedAtUtc > systemAssociationCutoff
                            || RecordLinkActors.Contains(association.ActorSubjectId)))
                    || association.ActorKind != SystemWorkerKind)
                // CaseFilingTargetRule: not the Case's own origin receipt; a
                // workflow Case in a state the
                // association files into, whether or not it is being edited,
                // or any state once this receipt's filing has begun there (a
                // completed one is left out below);
                // or a Triage Case a member of staff linked. A
                // link that follows a record's merge files as a member of
                // staff's does (FollowsRecordMerge).
                && !context.Cases.Any(caseRow => caseRow.Id == association.CaseId
                    && caseRow.OriginIntakeReceiptId == receipt.Id)
                && ((workflow != null
                        && (association.ActorKind != SystemWorkerKind
                            || RecordLinkActors.Contains(association.ActorSubjectId)
                            || (automaticStates.Contains(workflow.State)
                                && workflow.ReportSentEvidenceId == null
                                && !context.CaseDeclaredReportSends.Any(declaration => declaration.UndoneAtUtc == null
                                    && declaration.WorkId == (context.ActiveCaseWorks
                                        .Where(work => work.CaseId == workflow.CaseId && work.Kind == CaseWorkKinds.Audit)
                                        .Select(work => (Guid?)work.Id).SingleOrDefault() ?? workflow.CaseId)))
                            || context.IntakeMutationHistory.Any(history => history.IntakeReceiptId == receipt.Id
                                && history.CaseId == association.CaseId
                                && history.EventType == PromotionStartedEventType)))
                    || (workflow == null
                        && (association.ActorKind != SystemWorkerKind
                            || RecordLinkActors.Contains(association.ActorSubjectId))
                        && context.Triage.Any(triage => triage.CaseId == association.CaseId)))
                // A source the filer selects (PromoteAssociatedIntakeCaseEvidence's
                // SelectAssets), so a listed pair never has nothing to file.
                && context.IntakeAssets.Any(asset => asset.IntakeReceiptId == receipt.Id
                    && asset.Kind == "source"
                    && asset.Disposition == "source"
                    && (work.State == "failed"
                        || (asset.ContentLength > 0
                            && asset.ContentHash.Length == 64
                            && !string.IsNullOrWhiteSpace(asset.StorageKey)
                            && !string.IsNullOrWhiteSpace(asset.FileName)
                            && !string.IsNullOrWhiteSpace(asset.MediaType))))
                && !context.IntakeSubmissionGroups.Any(submissionGroup => submissionGroup.DiscardedAtUtc != null
                    && context.IntakeSubmissionGroupMembers.Any(member => member.GroupId == submissionGroup.Id
                        && member.StagedReceiptId == work.StagedReceiptId))
                && !context.IntakeMutationHistory.Any(history => history.IntakeReceiptId == receipt.Id
                    && history.CaseId == association.CaseId
                    && history.EventType == PromotionCompletedEventType
                    && (work.State != "failed"
                        || history.OperationKey.EndsWith(":" + association.Version.ToString())))
                // An exhausted replay ends this association's attempts;
                // a later link starts again.
                && !context.IntakeMutationHistory.Any(history => history.IntakeReceiptId == receipt.Id
                    && history.CaseId == association.CaseId
                    && history.EventType == ReplayExhaustedEventType
                    && (work.State == "failed"
                        ? history.OperationKey.EndsWith(":" + association.Version.ToString())
                        : history.OccurredAtUtc > association.LinkedAtUtc))
            select new { association, receipt.Version, work.State };
        if (receiptIds is not null)
        {
            listed = listed.Where(row => EF.Parameter(receiptIds).Contains(row.association.IntakeReceiptId));
        }
        if (heldCases.Length != 0)
        {
            // A wait on a versionless image claim would take the oldest
            // slot every sweep. Other plans can still record pending files
            // during the hold, even after a stop before the first file.
            listed = listed.Where(row => !heldCases.Contains(row.association.CaseId)
                || (row.State == "completed" && !context.IntakeMutationHistory.Any(history =>
                    history.IntakeReceiptId == row.association.IntakeReceiptId
                    && history.CaseId == row.association.CaseId
                    && history.EventType == PromotionStartedEventType
                    && history.AfterJson != null
                    && history.AfterJson.Contains("\"WaitingForImages\":true"))));
        }
        if (after is { } cursor)
        {
            listed = listed.Where(row => row.association.LinkedAtUtc > cursor.LinkedAtUtc
                || (row.association.LinkedAtUtc == cursor.LinkedAtUtc
                    && row.association.IntakeReceiptId.CompareTo(cursor.ReceiptId) > 0));
        }

        var page = await listed
            .OrderBy(row => row.association.LinkedAtUtc)
            .ThenBy(row => row.association.IntakeReceiptId)
            .Take(maximumItems)
            .Select(row => new
            {
                row.association.IntakeReceiptId,
                row.association.CaseId,
                row.association.LinkedAtUtc,
                AssociationVersion = row.association.Version,
                IntakeVersion = row.Version,
                TerminalFailure = row.State == "failed",
                FailedAttempts = context.IntakeMutationHistory.Count(history =>
                    history.IntakeReceiptId == row.association.IntakeReceiptId
                    && history.CaseId == row.association.CaseId
                    && history.EventType == ReplayFailedEventType
                    && (row.State == "failed"
                        ? history.OperationKey.Contains(":" + row.association.Version.ToString() + ":")
                        : history.OccurredAtUtc > row.association.LinkedAtUtc)),
                LastFailedAtUtc = context.IntakeMutationHistory
                    .Where(history => history.IntakeReceiptId == row.association.IntakeReceiptId
                        && history.CaseId == row.association.CaseId
                        && history.EventType == ReplayFailedEventType
                        && (row.State == "failed"
                            ? history.OperationKey.Contains(":" + row.association.Version.ToString() + ":")
                            : history.OccurredAtUtc > row.association.LinkedAtUtc))
                    .Max(history => (DateTimeOffset?)history.OccurredAtUtc),
                PlanJson = context.IntakeMutationHistory
                    .Where(history => history.IntakeReceiptId == row.association.IntakeReceiptId
                        && history.CaseId == row.association.CaseId
                        && history.EventType == PromotionStartedEventType
                        && (row.State != "failed"
                            || history.OperationKey.EndsWith(":" + row.association.Version.ToString())))
                    .Select(history => history.AfterJson)
                    .FirstOrDefault()
            })
            .ToArrayAsync(cancellationToken);

        // Each pair's planned files, and one grouped read of which of them the
        // Case already records and which still wait for custody. A file
        // removed from the Case is recorded and waits for nothing: nothing is
        // left to file for it (operator, 31 December 2026), whether or not Box
        // ever takes its copy.
        var planned = page.ToDictionary(
            row => row.IntakeReceiptId,
            row => PlannedKeys(row.CaseId, row.IntakeReceiptId, row.PlanJson));
        var keys = planned.Values.SelectMany(value => value).ToArray();
        var caseIds = page.Where(row => planned[row.IntakeReceiptId].Length > 0)
            .Select(row => row.CaseId)
            .Distinct()
            .ToArray();
        var recorded = keys.Length == 0
            ? new Dictionary<string, bool>(StringComparer.Ordinal)
            : (await (
                    from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                    join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                        on occurrence.VersionId equals version.Id
                    where caseIds.Contains(occurrence.CaseId)
                        && keys.Contains(occurrence.OperationKey)
                    select new { occurrence.OperationKey, version.CustodyStatus, version.IsLogicallyRemoved })
                    .ToArrayAsync(cancellationToken))
                .GroupBy(item => item.OperationKey, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.Any(item => item.CustodyStatus == DocumentCustodyStatus.Pending
                        && !item.IsLogicallyRemoved),
                    StringComparer.Ordinal);

        return page.Select(row =>
        {
            var rowKeys = planned[row.IntakeReceiptId];
            return new CaseFilingReplayCandidate(
                row.IntakeReceiptId,
                row.CaseId,
                row.LinkedAtUtc,
                row.AssociationVersion,
                row.IntakeVersion,
                row.FailedAttempts,
                row.LastFailedAtUtc,
                rowKeys.Length,
                rowKeys.Count(recorded.ContainsKey),
                rowKeys.Count(key => recorded.TryGetValue(key, out var pending) && pending),
                row.TerminalFailure);
        }).ToArray();
    }

    public async Task RecordAsync(
        CaseFilingReplayRecord entry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.FailureCode);
        var operationKey = entry.OperationKey;
        var intakeVersion = entry.Candidate.IntakeVersion;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = entry.Kind == CaseFilingReplayEvent.Exhausted
            ? await context.Database.BeginReadCommittedAsync(cancellationToken)
            : null;
        if (transaction is not null)
        {
            var candidate = entry.Candidate;
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, candidate.CaseId, cancellationToken);
            if (await context.IntakeManualAssociations.AnyAsync(link =>
                link.CaseId == candidate.CaseId && link.IntakeReceiptId == candidate.ReceiptId
                && link.IsActive && link.Version == candidate.AssociationVersion, cancellationToken))
            {
                await EfDocumentCustodyStore.ReleaseReceiptAsync(
                    context, candidate.CaseId, candidate.ReceiptId, entry.OccurredAtUtc, cancellationToken);
            }
        }
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = entry.Candidate.ReceiptId,
            CaseId = entry.Candidate.CaseId,
            EventType = entry.Kind == CaseFilingReplayEvent.Exhausted
                ? ReplayExhaustedEventType
                : ReplayFailedEventType,
            ActorKind = SystemWorkerKind,
            ActorSubjectId = "intake-processing",
            ActorRolesJson = "[]",
            Reason = entry.FailureCode,
            OperationKey = operationKey,
            RequestFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationKey))),
            OccurredAtUtc = entry.OccurredAtUtc,
            ExpectedIntakeVersion = intakeVersion,
            BeforeIntakeVersion = intakeVersion,
            AfterIntakeVersion = intakeVersion
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            // Already recorded under this operation key.
        }
    }

    public async Task RecordFileFailureAsync(
        CaseFilingReplayCandidate candidate,
        Guid assetId,
        string failureCode,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var identity = FormattableString.Invariant($"{candidate.ReceiptId:N}:{candidate.CaseId:N}:{candidate.AssociationVersion}:{assetId:N}:{failureCode}");
        var operationKey = $"intake-file-failed:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.IntakeMutationHistory.Add(new IntakeMutationHistoryEntity
        {
            Id = Guid.NewGuid(), IntakeReceiptId = candidate.ReceiptId, CaseId = candidate.CaseId,
            EventType = "intake_case_evidence_file_failed", ActorKind = SystemWorkerKind,
            ActorSubjectId = "intake-processing", ActorRolesJson = "[]", Reason = failureCode,
            OperationKey = operationKey,
            RequestFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationKey))),
            OccurredAtUtc = occurredAtUtc,
            ExpectedIntakeVersion = candidate.IntakeVersion,
            BeforeIntakeVersion = candidate.IntakeVersion,
            AfterIntakeVersion = candidate.IntakeVersion,
            AfterJson = JsonSerializer.Serialize(new { AssetId = assetId, candidate.AssociationVersion })
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            // The same file failure has already been recorded for this link.
        }
    }

    private static string[] PlannedKeys(Guid caseId, Guid receiptId, string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return [];
        }

        var plan = JsonSerializer.Deserialize<AutomaticCaseEvidencePromotionPlan>(planJson);
        return (plan?.AssetIds ?? [])
            .Distinct()
            .Select(assetId => AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId))
            .ToArray();
    }
}
