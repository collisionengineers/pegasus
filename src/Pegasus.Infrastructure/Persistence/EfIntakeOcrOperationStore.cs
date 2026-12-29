using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The durable record of page-restricted OCR operations, on the storage the
/// foundation froze for C-F02.
///
/// The operation id IS the durable external-work item id: the outbox row and
/// the operation it describes are the same identity, so a queue message can
/// only ever find the operation it was enqueued for, and a redelivery finds the
/// operation already terminal rather than starting a second one.
///
/// Every write is optimistic on the recorded version. A caller holding a stale
/// version loses, which is what stops two workers recording two outcomes for
/// one operation.
/// </summary>
public sealed class EfIntakeOcrOperationStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider? timeProvider = null) : IIntakeOcrOperationStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<IntakeOcrOperation?> FindAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<IntakeOcrOperationEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<IntakeOcrOperation?> FindCompletedBySourceAsync(
        string sourceSha256,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceSha256))
        {
            return null;
        }

        // Mail intake records the hash in capitals, custody in lower case, so
        // both spellings are asked for; SQL Server's char comparison ignores the
        // fixed-width column's padding. The retained output is the fact asked
        // about, not the row's state: only a validated completion writes
        // ResultJson, and the row leaves Completed while the work that follows
        // the reading (the report reading, the Audit's recognition) is retried.
        // A reader asking during that retry must still find the text.
        var upper = sourceSha256.Trim().ToUpperInvariant();
        var lower = sourceSha256.Trim().ToLowerInvariant();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<IntakeOcrOperationEntity>().AsNoTracking()
            .Where(item => item.ResultJson != null
                && (item.SourceSha256 == upper || item.SourceSha256 == lower))
            .OrderBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return entity is null ? null : Map(entity);
    }

    /// <summary>
    /// Records the operation's identity before anything is sent anywhere.
    /// Idempotent on the operation key, behind the key's unique index: a
    /// replay returns the recorded operation, and a
    /// key already used for a DIFFERENT source or page set is refused rather
    /// than overwritten.
    /// </summary>
    public async Task<IntakeOcrOperation> BeginAsync(
        Guid operationId,
        IntakeOcrRequest request,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An OCR operation identifier is required.", nameof(operationId));
        }

        IntakeOcrRequest.Validate(request);
        var key = request.OperationKey.Trim();
        var pages = request.QualifiedPages.Order().ToArray();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The operation key's row, or the gap a new one would fill, is the
        // first lock, so a second begin under the key waits and replays.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [IntakeOcrOperations] WITH (UPDLOCK, HOLDLOCK) WHERE [OperationKey] = {key}",
            cancellationToken);

        var existing = await context.Set<IntakeOcrOperationEntity>()
            .SingleOrDefaultAsync(item => item.OperationKey == key, cancellationToken);
        if (existing is not null)
        {
            var source = Envelope(existing.QualifiedPagesJson);
            if (existing.Id != operationId
                || !string.Equals(existing.SourceSha256.TrimEnd(), request.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || existing.IntakeAssetId != request.IntakeAssetId
                || source.IntakeReceiptId != request.IntakeReceiptId
                || source.SourceContentLength != request.SourceContentLength
                || !Pages(existing.QualifiedPagesJson).SequenceEqual(pages))
            {
                throw new IntakeOcrOperationConflictException();
            }

            var existingWork = await context.Set<ExternalWorkItemEntity>()
                .SingleOrDefaultAsync(item => item.Id == existing.Id, cancellationToken);
            if (existingWork is null)
            {
                throw new InvalidOperationException(
                    "The paired external work item row does not exist for the OCR operation.");
            }

            await transaction.CommitAsync(cancellationToken);
            return Map(existing);
        }

        var entity = new IntakeOcrOperationEntity
        {
            Id = operationId,
            IntakeAssetId = request.IntakeAssetId,
            SourceSha256 = request.SourceSha256,
            QualifiedPagesJson = JsonSerializer.Serialize(
                new OperationEnvelope(4, request.IntakeReceiptId, pages, 0, null, null,
                    request.SourceContentLength),
                SerializerOptions),
            OperationKey = key,
            State = nameof(IntakeOcrState.Pending),
            Version = 1
        };
        context.Set<IntakeOcrOperationEntity>().Add(entity);

        var workItem = new ExternalWorkItemEntity
        {
            Id = operationId,
            Kind = ExternalWorkKinds.IntakeOcr,
            OperationKey = key,
            State = ExternalWorkStatePersistence.Pending,
            AttemptCount = 0,
            DueAtUtc = _timeProvider.GetUtcNow()
        };
        context.Set<ExternalWorkItemEntity>().Add(workItem);

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public Task<IntakeOcrOperation> RecordSubmitAttemptAsync(
        Guid operationId,
        long expectedVersion,
        DateTimeOffset attemptedAtUtc,
        CancellationToken cancellationToken) =>
        UpdateAsync(operationId, expectedVersion, (entity, workItem) =>
        {
            var envelope = Envelope(entity.QualifiedPagesJson);
            entity.QualifiedPagesJson = JsonSerializer.Serialize(
                envelope with { SubmitAttemptedAtUtc = attemptedAtUtc },
                SerializerOptions);
            entity.State = nameof(IntakeOcrState.Processing);
            entity.RetryAtUtc = null;
            workItem.State = ExternalWorkStatePersistence.Processing;
            workItem.LeaseToken = null;
            workItem.LeaseExpiresAtUtc = null;
        }, cancellationToken);

    public Task<IntakeOcrOperation> RecordSubmittedAsync(
        Guid operationId,
        long expectedVersion,
        string providerOperationId,
        DateTimeOffset submittedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerOperationId);
        return UpdateAsync(
            operationId,
            expectedVersion,
            (entity, workItem) =>
            {
                entity.ProviderOperationId = providerOperationId.Trim();
                var envelope = Envelope(entity.QualifiedPagesJson);
                entity.QualifiedPagesJson = JsonSerializer.Serialize(
                    envelope with { SubmittedAtUtc = submittedAtUtc }, SerializerOptions);
                entity.State = nameof(IntakeOcrState.Processing);
                entity.RetryAtUtc = null;
                workItem.State = ExternalWorkStatePersistence.Processing;
                workItem.ExternalReceipt = providerOperationId.Trim();
                workItem.LeaseToken = null;
                workItem.LeaseExpiresAtUtc = null;
            },
            cancellationToken);
    }

    /// <summary>
    /// One transaction stores the response hash, the provider identity, the page
    /// output AND the Completed state. Re-analysis is triggered only after this
    /// returns, so it can never read a completed operation whose output has not
    /// landed.
    /// </summary>
    public Task<IntakeOcrOperation> CompleteAsync(
        Guid operationId,
        long expectedVersion,
        IntakeOcrResult result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(result.ResponseSha256))
        {
            throw new ArgumentException(
                "A completed OCR result carries the hash of the response it was read from.",
                nameof(result));
        }

        return UpdateAsync(
            operationId,
            expectedVersion,
            (entity, workItem) =>
            {
                entity.State = nameof(IntakeOcrState.Completed);
                entity.ProviderOperationId = result.ProviderOperationId ?? entity.ProviderOperationId;
                entity.ResponseSha256 = result.ResponseSha256;
                entity.ResultJson = JsonSerializer.Serialize(
                    new ResultEnvelope(
                        1,
                        result.Provider,
                        result.ModelId,
                        result.ApiVersion,
                        result.PageResults),
                    SerializerOptions);
                entity.LastError = null;
                entity.RetryAtUtc = null;
                // Provider output is durable; analysis remains dispatchable after
                // a crash between this commit and the follow-up application.
                workItem.State = ExternalWorkStatePersistence.Pending;
                workItem.DueAtUtc = _timeProvider.GetUtcNow();
                workItem.LeaseToken = null;
                workItem.LeaseExpiresAtUtc = null;
                workItem.FailureCode = null;
                workItem.FailureReason = null;
                if (!string.IsNullOrWhiteSpace(result.ProviderOperationId))
                {
                    workItem.ExternalReceipt = result.ProviderOperationId;
                }
            },
            cancellationToken);
    }

    public Task<IntakeOcrOperation> CompleteAnalysisAsync(
        Guid operationId,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        UpdateAsync(operationId, expectedVersion, (entity, workItem) =>
        {
            var result = JsonSerializer.Deserialize<ResultEnvelope>(entity.ResultJson
                ?? throw new InvalidOperationException("OCR output must be retained before analysis completes."), SerializerOptions)
                ?? throw new InvalidDataException("The retained OCR output is unreadable.");
            entity.ResultJson = JsonSerializer.Serialize(result with { AnalysisCompleted = true }, SerializerOptions);
            entity.State = nameof(IntakeOcrState.Completed);
            entity.LastError = null;
            entity.RetryAtUtc = null;
            workItem.State = ExternalWorkStatePersistence.Completed;
            workItem.CompletedAtUtc ??= _timeProvider.GetUtcNow();
            workItem.LeaseToken = null;
            workItem.LeaseExpiresAtUtc = null;
            workItem.FailureCode = null;
            workItem.FailureReason = null;
        }, cancellationToken);

    public Task<IntakeOcrOperation> RecordOutcomeAsync(
        Guid operationId,
        long expectedVersion,
        IntakeOcrState state,
        IntakeOcrFailure failure,
        DateTimeOffset? retryAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (state is IntakeOcrState.Completed)
        {
            throw new ArgumentOutOfRangeException(
                nameof(state),
                "A completion is recorded with its result, not as an outcome.");
        }

        return UpdateAsync(
            operationId,
            expectedVersion,
            (entity, workItem) =>
            {
                entity.State = state.ToString();
                entity.LastError = $"{failure.Code}: {failure.Reason}";
                entity.RetryAtUtc = retryAtUtc;
                var envelope = Envelope(entity.QualifiedPagesJson);
                // The attempt count lives with the request envelope rather than
                // in a column of its own: the frozen storage records the pages
                // and the operation, and how many times we have tried is part of
                // that same request record.
                entity.QualifiedPagesJson = JsonSerializer.Serialize(
                    envelope with
                    {
                        AttemptCount = envelope.AttemptCount + 1,
                        SubmitAttemptedAtUtc = state == IntakeOcrState.RetryScheduled
                            ? null
                            : envelope.SubmitAttemptedAtUtc,
                        FailureCodes = WithFailureCode(envelope.FailureCodes, failure.Code)
                    },
                    SerializerOptions);

                var nowUtc = _timeProvider.GetUtcNow();
                workItem.AttemptCount = envelope.AttemptCount + 1;
                workItem.LeaseToken = null;
                workItem.LeaseExpiresAtUtc = null;
                workItem.FailureCode = failure.Code;
                workItem.FailureReason = failure.Reason;

                if (state == IntakeOcrState.RetryScheduled)
                {
                    workItem.State = ExternalWorkStatePersistence.Pending;
                    workItem.DueAtUtc = retryAtUtc ?? nowUtc;
                }
                else
                {
                    workItem.State = ExternalWorkStatePersistence.Failed;
                    workItem.DueAtUtc = retryAtUtc ?? nowUtc;
                }
            },
            cancellationToken);
    }

    private async Task<IntakeOcrOperation> UpdateAsync(
        Guid operationId,
        long expectedVersion,
        Action<IntakeOcrOperationEntity, ExternalWorkItemEntity> apply,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An OCR operation identifier is required.", nameof(operationId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The paired work item has no concurrency token, so it is locked first.
        await EfExternalWorkStore.LockAsync(context, operationId, cancellationToken);
        var entity = await context.Set<IntakeOcrOperationEntity>()
            .SingleOrDefaultAsync(item => item.Id == operationId, cancellationToken)
            ?? throw new IntakeOcrOperationConflictException();
        if (entity.Version != expectedVersion)
        {
            throw new IntakeOcrOperationConflictException();
        }

        var workItem = await context.Set<ExternalWorkItemEntity>()
            .SingleOrDefaultAsync(item => item.Id == operationId, cancellationToken)
            ?? throw new InvalidOperationException(
                "The paired external work item row does not exist for the OCR operation.");

        apply(entity, workItem);
        entity.Version++;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <summary>
    /// The kept OCR output of a receipt's files, found by their content as
    /// <see cref="FindCompletedBySourceAsync"/> finds one: the same file may
    /// have been read for an earlier receipt.
    /// </summary>
    internal static async Task<IReadOnlyList<IntakeOcrResult>> ReadKeptResultsAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var hashes = await context.Set<IntakeAssetEntity>().AsNoTracking()
            .Where(asset => asset.IntakeReceiptId == receiptId)
            .Select(asset => asset.ContentHash)
            .ToListAsync(cancellationToken);
        List<string> spellings =
            [.. hashes.Select(hash => hash.ToUpperInvariant()), .. hashes.Select(hash => hash.ToLowerInvariant())];
        var operations = await context.Set<IntakeOcrOperationEntity>().AsNoTracking()
            .Where(item => item.ResultJson != null && spellings.Contains(item.SourceSha256))
            .OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);
        return [.. operations.Select(operation => Map(operation).Result).OfType<IntakeOcrResult>()];
    }

    private static IntakeOcrOperation Map(IntakeOcrOperationEntity entity)
    {
        var envelope = Envelope(entity.QualifiedPagesJson);
        var result = entity.ResultJson is null
            ? null
            : JsonSerializer.Deserialize<ResultEnvelope>(entity.ResultJson, SerializerOptions);
        var typedResult = result is null
            ? null
            : new IntakeOcrResult(
                IntakeOcrState.Completed,
                result.Provider,
                result.ModelId,
                result.ApiVersion,
                entity.ProviderOperationId,
                entity.ResponseSha256?.TrimEnd(),
                result.Pages);
        return new(
            entity.Id,
            envelope.IntakeReceiptId,
            entity.IntakeAssetId,
            entity.SourceSha256.TrimEnd(),
            envelope.SourceContentLength,
            envelope.Pages,
            entity.OperationKey,
            Enum.Parse<IntakeOcrState>(entity.State),
            entity.Version,
            entity.ProviderOperationId,
            entity.ResponseSha256?.TrimEnd(),
            entity.LastError,
            entity.RetryAtUtc,
            envelope.AttemptCount,
            result?.Pages,
            envelope.SubmitAttemptedAtUtc,
            envelope.SubmittedAtUtc,
            typedResult,
            result?.AnalysisCompleted ?? false);
    }

    /// <summary>
    /// A receipt's last OCR operation — the one whose durable work was most
    /// recently due — with its paired external-work row, both tracked.
    /// </summary>
    internal static async Task<(IntakeOcrOperationEntity Operation, ExternalWorkItemEntity WorkItem)?> FindLastForReceiptAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var last = await (
                from asset in context.Set<IntakeAssetEntity>()
                join operation in context.Set<IntakeOcrOperationEntity>() on asset.Id equals operation.IntakeAssetId
                join work in context.Set<ExternalWorkItemEntity>() on operation.Id equals work.Id
                where asset.IntakeReceiptId == receiptId
                orderby work.DueAtUtc descending, operation.Id
                select new { Operation = operation, Work = work })
            .FirstOrDefaultAsync(cancellationToken);
        return last is null ? null : (last.Operation, last.Work);
    }

    /// <summary>
    /// The state a person sees for a receipt's last OCR attempt. A Failed
    /// operation whose work item has already been re-queued is a retry waiting
    /// for the Worker: it reads as Pending, so it is neither offered again nor
    /// listed under OCR failed.
    /// </summary>
    internal static IntakeOcrState EffectiveState(string operationState, string workItemState)
    {
        var state = Enum.Parse<IntakeOcrState>(operationState);
        return state == IntakeOcrState.Failed && workItemState != ExternalWorkStatePersistence.Failed
            ? IntakeOcrState.Pending
            : state;
    }

    /// <summary>
    /// Web's half of a person's retry of a failed operation
    /// (<see cref="IntakeOcrRetryPolicy"/>): only the external-work row changes.
    /// It becomes due now with a fresh attempt count, and the Worker's dispatch
    /// runs it through <see cref="ProcessIntakeOcr"/>. Web holds no UPDATE on
    /// IntakeOcrOperations and cannot process OCR.
    /// </summary>
    internal static void RequeueForStaffRetry(ExternalWorkItemEntity workItem, DateTimeOffset nowUtc)
    {
        workItem.State = ExternalWorkStatePersistence.Pending;
        workItem.DueAtUtc = nowUtc;
        workItem.AttemptCount = 0;
        workItem.LeaseToken = null;
        workItem.LeaseExpiresAtUtc = null;
        workItem.CompletedAtUtc = null;
        workItem.FailureCode = null;
        workItem.FailureReason = null;
    }

    public async Task<IntakeOcrOperation?> ResumeRequestedRetryAsync(
        Guid operationId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An OCR operation identifier is required.", nameof(operationId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The paired work item has no concurrency token, so it is locked first.
        await EfExternalWorkStore.LockAsync(context, operationId, cancellationToken);
        var entity = await context.Set<IntakeOcrOperationEntity>()
            .SingleOrDefaultAsync(item => item.Id == operationId, cancellationToken)
            ?? throw new IntakeOcrOperationConflictException();
        if (entity.Version != expectedVersion)
        {
            throw new IntakeOcrOperationConflictException();
        }

        var workItem = await context.Set<ExternalWorkItemEntity>()
            .SingleOrDefaultAsync(item => item.Id == operationId, cancellationToken)
            ?? throw new InvalidOperationException(
                "The paired external work item row does not exist for the OCR operation.");
        if (entity.State != nameof(IntakeOcrState.Failed)
            || workItem.State is ExternalWorkStatePersistence.Failed or ExternalWorkStatePersistence.Completed)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        ResetOperationForStaffRetry(entity, workItem);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <summary>
    /// The Worker's half of a person's retry: the operation returns to Pending
    /// with a fresh attempt budget. Provider output already retained is kept, so
    /// a failed analysis is re-applied from it rather than charged again. Without
    /// output, the recorded submission is cleared and the pages are sent afresh;
    /// the person's recorded reason is the authority for that.
    /// </summary>
    private static void ResetOperationForStaffRetry(
        IntakeOcrOperationEntity entity,
        ExternalWorkItemEntity workItem)
    {
        var envelope = Envelope(entity.QualifiedPagesJson);
        var keepsOutput = entity.ResultJson is not null;
        entity.QualifiedPagesJson = JsonSerializer.Serialize(
            envelope with
            {
                AttemptCount = 0,
                SubmitAttemptedAtUtc = null,
                SubmittedAtUtc = keepsOutput ? envelope.SubmittedAtUtc : null
            },
            SerializerOptions);
        entity.State = nameof(IntakeOcrState.Pending);
        entity.LastError = null;
        entity.RetryAtUtc = null;
        if (!keepsOutput)
        {
            entity.ProviderOperationId = null;
            entity.ResponseSha256 = null;
            workItem.ExternalReceipt = null;
        }

        entity.Version++;
    }

    private static int[] Pages(string qualifiedPagesJson) => Envelope(qualifiedPagesJson).Pages;

    /// <summary>
    /// How many of an operation's most recent failure codes its envelope keeps.
    /// Room for two full attempt budgets (a staff Retry OCR starts a second).
    /// </summary>
    private const int KeptFailureCodes = 12;

    private static string[] WithFailureCode(string[]? codes, string code) =>
        [.. (codes ?? []).Append(code).TakeLast(KeptFailureCodes)];

    private static OperationEnvelope Envelope(string qualifiedPagesJson) =>
        JsonSerializer.Deserialize<OperationEnvelope>(qualifiedPagesJson, SerializerOptions)
        ?? throw new InvalidDataException("The OCR operation request envelope is unreadable.");

    /// <param name="AttemptCount">
    /// How many non-completing outcomes this operation has recorded. It bounds
    /// the retry schedule; it never authorizes a resend of an operation whose
    /// side effect is uncertain.
    /// </param>
    /// <param name="FailureCodes">
    /// The codes of the most recent non-completing outcomes, oldest first, at
    /// most <see cref="KeptFailureCodes"/>. A staff retry and the completion
    /// keep them, so a finished operation still shows what delayed it. Nothing
    /// in the application reads them; they are evidence for a production read.
    /// Absent on an operation that recorded no failure since they were kept.
    /// </param>
    private sealed record OperationEnvelope(
        int Version,
        Guid IntakeReceiptId,
        int[] Pages,
        int AttemptCount,
        DateTimeOffset? SubmitAttemptedAtUtc,
        DateTimeOffset? SubmittedAtUtc,
        long SourceContentLength,
        string[]? FailureCodes = null);

    private sealed record ResultEnvelope(
        int Version,
        string Provider,
        string ModelId,
        string ApiVersion,
        IReadOnlyList<IntakeOcrPage> Pages,
        bool AnalysisCompleted = false);
}
