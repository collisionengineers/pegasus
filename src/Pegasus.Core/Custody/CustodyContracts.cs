using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Custody;

public sealed record CaseCustodyRoot(
    Guid CaseId,
    string RemoteId,
    string Reference);

/// <summary>The exact stored file identities to move and to leave in the source folder.</summary>
public sealed record ImageCaseFold(IReadOnlySet<string> Move, IReadOnlySet<string> Keep)
{
    private readonly HashSet<string> atSource = new(StringComparer.Ordinal);
    private readonly HashSet<string> atDestination = new(StringComparer.Ordinal);
    private readonly HashSet<string> unproved = new(StringComparer.Ordinal);
    public IReadOnlySet<string> AtSource => atSource;
    public IReadOnlySet<string> AtDestination => atDestination;
    public IReadOnlySet<string> Unproved => unproved;

    // A retry can start after any move, including a move made before
    // reservations existed. The file identity decides where it is now.
    public void Observe(IEnumerable<string> source, IEnumerable<string> destination)
    {
        atSource.Clear();
        atDestination.Clear();
        atSource.UnionWith(source);
        atDestination.UnionWith(destination.Where(id => Move.Contains(id) || Keep.Contains(id)));
        if (atSource.Overlaps(atDestination)
            || atSource.Any(id => !Move.Contains(id) && !Keep.Contains(id))
            || atSource.Count + atDestination.Count != Move.Count + Keep.Count)
        {
            // A stray file prevents any more moves. It does not undo a
            // prior move proved by the same id on the Case alone.
            atDestination.ExceptWith(atSource);
            unproved.ExceptWith(atDestination);
            atSource.Clear();
            throw new InvalidDataException("The image fold could not account for its retained files.");
        }
        unproved.Clear();
    }

    // Losing the response to a move proves neither location.
    public void Moving(string id)
    {
        atSource.Remove(id);
        atDestination.Remove(id);
        unproved.Add(id);
    }

    public void Moved(string id)
    {
        unproved.Remove(id);
        atDestination.Add(id);
    }

    // A read after a failed move can prove some files even when the
    // folder also contains an unexpected file that prevents a merge.
    public void Locate(IEnumerable<string> ids, bool inCase)
    {
        foreach (var id in ids)
        {
            if (unproved.Remove(id))
            {
                (inCase ? atDestination : atSource).Add(id);
            }
        }
    }

    // Only after complete listings. Any unanswered move still outstanding
    // now names a file absent from both folders.
    public void BothFoldersRead() => unproved.Clear();
}

public sealed record IntakeSourceCustodyReference(
    Guid IntakeReceiptId,
    string SourceFileName,
    string MediaType,
    string SourceHash,
    string SourceObjectKey,
    long SourceLength = -1,
    Guid? IntakeAssetId = null);

public sealed record CustodyDocumentVersion(
    Guid CaseId,
    string RemoteId,
    string ContentHash,
    string ETag,
    string? BoxVersionId = null);

/// <summary>
/// Fail-closed authority carried through a multi-effect custody adapter call.
/// The adapter invokes it immediately before each remote mutation.
/// </summary>
public sealed class CustodyEffectLeaseGuard(
    Func<CancellationToken, Task<bool>> holdsLease)
{
    public async Task RequireCurrentAsync(CancellationToken cancellationToken)
    {
        if (!await holdsLease(cancellationToken))
        {
            throw new CustodyProcessingLeaseLostException();
        }
    }
}

public sealed class CustodyProcessingLeaseLostException()
    : InvalidOperationException(
        "This custody processing attempt no longer owns an unexpired lease.");

/// <summary>
/// A case-scoped port. Implementations must guard the configured custody root and never accept an
/// arbitrary remote identifier from a caller. A folder a caller hands back is proved before
/// anything is written into it. The proof is made once for each root object a piece of work
/// carries, not once for each file, and it is never taken from what a read remembered.
/// </summary>
public interface ICaseCustody
{
    /// <summary>Read only. An adapter without a proof leaves the request outstanding.</summary>
    Task LocateImageCaseFilesAsync(CaseCustodyRoot imageRoot, CaseCustodyRoot caseRoot,
        ImageCaseFold files, CancellationToken cancellationToken) => Task.CompletedTask;

    Task<CaseCustodyRoot> CreateCaseRootAsync(
        Guid caseId,
        string caseReference,
        string operationKey,
        CancellationToken cancellationToken) => CreateCaseRootAsync(
            caseId,
            caseReference,
            CustodyCreationOwner.Create(),
            operationKey,
            cancellationToken);

    Task<CaseCustodyRoot> CreateCaseRootAsync(
        Guid caseId,
        string caseReference,
        string creationOwnerToken,
        string operationKey,
        CancellationToken cancellationToken);

    async Task<CaseCustodyRoot> CreateCaseRootAsync(
        Guid caseId,
        string caseReference,
        string creationOwnerToken,
        string operationKey,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        return await CreateCaseRootAsync(
            caseId, caseReference, creationOwnerToken, operationKey, cancellationToken);
    }

    /// <summary>
    /// Resolves the immutable custody root already allocated for the case. This read does not
    /// create or relabel a root and must validate the retained case identity.
    /// </summary>
    Task<CaseCustodyRoot> GetExistingCaseRootAsync(
        Guid caseId,
        string caseReference,
        CancellationToken cancellationToken);

    /// <summary>
    /// The same, for a Case whose folder is already recorded: an adapter that can prove that
    /// one folder does so directly instead of finding the folder by name. An adapter with no
    /// folder to prove looks the Case up by name, as the overload above does.
    /// </summary>
    Task<CaseCustodyRoot> GetExistingCaseRootAsync(
        Guid caseId,
        string caseReference,
        string remoteId,
        CancellationToken cancellationToken) =>
        GetExistingCaseRootAsync(caseId, caseReference, cancellationToken);

    Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        string operationKey,
        CancellationToken cancellationToken);

    async Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        string operationKey,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        return await RetainAcceptedIntakeSourceAsync(root, source, operationKey, cancellationToken);
    }

    /// <summary>
    /// Retains one attachment of the accepted instruction as its own file
    /// beside the retained source, at the given ordinal (the source is 1).
    /// Idempotent: an existing file must match the retained content exactly.
    /// Defaults fail closed for adapters that do not support attachment custody.
    /// </summary>
    Task<CustodyDocumentVersion> RetainAcceptedIntakeAttachmentAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference attachment,
        int ordinal,
        string operationKey,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "This custody adapter does not retain instruction attachments.");

    async Task<CustodyDocumentVersion> RetainAcceptedIntakeAttachmentAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference attachment,
        int ordinal,
        string operationKey,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        return await RetainAcceptedIntakeAttachmentAsync(
            root, attachment, ordinal, operationKey, cancellationToken);
    }

    Task<string> CreateAuditReferenceFolderAsync(
        CaseCustodyRoot root,
        string auditReference,
        string operationKey,
        CancellationToken cancellationToken) => CreateAuditReferenceFolderAsync(
            root,
            auditReference,
            CustodyCreationOwner.Create(),
            operationKey,
            cancellationToken);

    Task<string> CreateAuditReferenceFolderAsync(
        CaseCustodyRoot root,
        string auditReference,
        string creationOwnerToken,
        string operationKey,
        CancellationToken cancellationToken);

    async Task<string> CreateAuditReferenceFolderAsync(
        CaseCustodyRoot root,
        string auditReference,
        string creationOwnerToken,
        string operationKey,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        return await CreateAuditReferenceFolderAsync(
            root, auditReference, creationOwnerToken, operationKey, cancellationToken);
    }

    /// <summary>
    /// Retains one group image inside an Image-initiated Case root created by
    /// <see cref="CreateCaseRootAsync(Guid, string, string, string, CancellationToken)"/>
    /// with the Image intake identity in the case slots. The stored name carries the
    /// group ordinal so ordering is stable and duplicate file names cannot collide.
    /// Idempotent: an existing file must match the retained content exactly.
    /// Defaults fail closed for adapters that do not support image-case custody.
    /// </summary>
    Task<CustodyDocumentVersion> RetainImageCaseAssetAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        int ordinal,
        string operationKey,
        CancellationToken cancellationToken) =>
        Task.FromException<CustodyDocumentVersion>(new NotSupportedException(
            "Image-case custody is not supported by this adapter."));

    async Task<CustodyDocumentVersion> RetainImageCaseAssetAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        int ordinal,
        string operationKey,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        return await RetainImageCaseAssetAsync(
            root, source, ordinal, operationKey, cancellationToken);
    }

    /// <summary>
    /// Folds a merged Image-initiated Case folder into the paired instruction
    /// case: every retained image moves into the case root's image evidence
    /// location and the emptied image-case folder is removed. Both roots must
    /// verify inside the approved custody root; anything unexpected left in the
    /// image-case folder fails the fold closed instead of being deleted.
    /// </summary>
    Task MergeImageCaseContentsAsync(
        CaseCustodyRoot imageRoot,
        CaseCustodyRoot caseRoot,
        string operationKey,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Image-case custody is not supported by this adapter."));

    async Task MergeImageCaseContentsAsync(
        CaseCustodyRoot imageRoot,
        CaseCustodyRoot caseRoot,
        string operationKey,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        await leaseGuard.RequireCurrentAsync(cancellationToken);
        await MergeImageCaseContentsAsync(imageRoot, caseRoot, operationKey, cancellationToken);
    }

    Task MergeImageCaseContentsAsync(
        CaseCustodyRoot imageRoot, CaseCustodyRoot caseRoot, string operationKey,
        ImageCaseFold files, CustodyEffectLeaseGuard leaseGuard, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Keep.Count != 0)
        {
            throw new NotSupportedException("The adapter cannot leave selected files in the source folder.");
        }
        return MergeImageCaseContentsAsync(imageRoot, caseRoot, operationKey, leaseGuard, cancellationToken);
    }
}

public enum CustodyTargetKind
{
    CaseSource,
    AuditReference
}

public static class CustodyCreationOwner
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string Create()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        Span<char> result = stackalloc char[26];
        var buffer = 0;
        var bits = 0;
        var output = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                result[output++] = Alphabet[(buffer >> bits) & 31];
            }
        }
        if (bits > 0)
        {
            result[output++] = Alphabet[(buffer << (5 - bits)) & 31];
        }
        if (output != result.Length)
        {
            throw new InvalidOperationException("The custody creation owner could not be encoded.");
        }
        return new string(result);
    }
}

public sealed record RetryCaseCustodyRequest(
    Guid CaseId,
    long ExpectedCaseVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    CustodyTargetKind TargetKind);

public enum RetryCaseCustodyOutcome
{
    Pending,
    Replay,
    Conflict,
    Refused,
    NotFound
}

public sealed record RetryCaseCustodyResult(
    RetryCaseCustodyOutcome Outcome,
    long? CaseVersion,
    string Message);

public sealed record CustodyRetryDecisionState(
    bool OperationExists,
    bool OperationMatches,
    long? OperationAfterVersion,
    bool CaseExists,
    long? CaseVersion,
    bool WorkExists,
    string? WorkState,
    bool AnotherRetryWon,
    long? WinningRetryVersion,
    bool CustodyAlreadyConfirmed,
    bool AuditReferenceExists);

/// <summary>
/// The sole owner of custody-retry replay, conflict, and eligibility decisions.
/// Persistence supplies a snapshot and applies only a Pending transition under CAS.
/// </summary>
public static class CustodyRetryPolicy
{
    public static RetryCaseCustodyResult Decide(CustodyRetryDecisionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.OperationExists)
        {
            return state.OperationMatches
                ? new(RetryCaseCustodyOutcome.Replay, state.OperationAfterVersion,
                    "The original custody retry request is already pending.")
                : new(RetryCaseCustodyOutcome.Conflict, null,
                    "The custody retry operation key was already used for another request.");
        }
        if (!state.CaseExists)
        {
            return new(RetryCaseCustodyOutcome.NotFound, null, "The case was not found.");
        }
        if (!state.WorkExists)
        {
            return new(RetryCaseCustodyOutcome.Refused, state.CaseVersion,
                "No matching custody work exists.");
        }
        if (!string.Equals(state.WorkState, "failed", StringComparison.Ordinal))
        {
            return state.AnotherRetryWon
                ? new(RetryCaseCustodyOutcome.Conflict, state.WinningRetryVersion,
                    "Another authorized retry already re-armed this custody work with a different operation key.")
                : new(RetryCaseCustodyOutcome.Refused, state.CaseVersion,
                    "Only failed custody work can be retried.");
        }
        if (state.CustodyAlreadyConfirmed)
        {
            return new(RetryCaseCustodyOutcome.Refused, state.CaseVersion,
                "Confirmed custody cannot be retried.");
        }
        if (!state.AuditReferenceExists)
        {
            return new(RetryCaseCustodyOutcome.Refused, state.CaseVersion,
                "The case has no immutable Audit reference to store.");
        }
        return new(RetryCaseCustodyOutcome.Pending, state.CaseVersion,
            "Custody retry queued.");
    }
}

public sealed class CustodyRetryPolicyAuthority
{
    private readonly Func<CustodyRetryDecisionState, RetryCaseCustodyResult> decide;

    private CustodyRetryPolicyAuthority() => decide = CustodyRetryPolicy.Decide;

    public static CustodyRetryPolicyAuthority Core { get; } = new();

    public RetryCaseCustodyResult Decide(CustodyRetryDecisionState state) =>
        decide(state);
}

public interface ICustodyRecoveryPersistence
{
    Task<RetryCaseCustodyResult?> FindReplayAsync(
        RetryCaseCustodyRequest request, string requestHash, CustodyRetryPolicyAuthority policy,
        CancellationToken cancellationToken) => Task.FromResult<RetryCaseCustodyResult?>(null);
    Task<RetryCaseCustodyResult> RetryAsync(
        RetryCaseCustodyRequest request,
        string normalizedReason,
        string requestHash,
        CustodyRetryPolicyAuthority policy,
        CancellationToken cancellationToken);
}

public interface IRetryCaseCustody
{
    Task<RetryCaseCustodyResult?> FindReplayAsync(RetryCaseCustodyRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult<RetryCaseCustodyResult?>(null);
    Task<RetryCaseCustodyResult> ExecuteAsync(
        RetryCaseCustodyRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The one business boundary that permits a persisted custody failure to be
/// re-armed. Queue redelivery and source replay never enter this use case.
/// </summary>
public sealed class RetryCaseCustody(ICustodyRecoveryPersistence persistence) : IRetryCaseCustody
{
    public Task<RetryCaseCustodyResult?> FindReplayAsync(RetryCaseCustodyRequest request, CancellationToken cancellationToken = default)
    {
        var (normalized, _, requestHash) = Prepare(request, requireLease: false);
        return persistence.FindReplayAsync(normalized, requestHash, CustodyRetryPolicyAuthority.Core, cancellationToken);
    }

    public async Task<RetryCaseCustodyResult> ExecuteAsync(
        RetryCaseCustodyRequest request,
        CancellationToken cancellationToken = default)
    {
        var (normalized, reason, requestHash) = Prepare(request, requireLease: true);
        return await persistence.RetryAsync(normalized, reason, requestHash, CustodyRetryPolicyAuthority.Core, cancellationToken);
    }

    private static (RetryCaseCustodyRequest Request, string Reason, string Hash) Prepare(RetryCaseCustodyRequest request, bool requireLease)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Staff and the Automation Actor both perform casework.
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.CaseId == Guid.Empty || request.ExpectedCaseVersion < 0)
        {
            throw new ArgumentException("A current Case and rendered workflow version are required.", nameof(request));
        }
        if (!Enum.IsDefined(request.TargetKind))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        var reason = RequireText(request.Reason, 500, nameof(request.Reason));
        var operationKey = RequireText(request.OperationKey, 100, nameof(request.OperationKey));
        var leaseToken = requireLease ? RequireText(request.EditLeaseToken, 200, nameof(request.EditLeaseToken)) : string.Empty;
        // The edit token is the caller's authority, not part of what is asked: a
        // repeat of a command that claims its own authority presents a new one.
        var material = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            request.CaseId,
            request.ExpectedCaseVersion,
            targetKind = request.TargetKind.ToString(),
            actorKind = request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            roles = request.Actor.Roles.OrderBy(value => value).Select(value => value.ToString()).ToArray(),
            operationKey,
            reason
        });
        var requestHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(material)));
        return (
            request with
            {
                OperationKey = operationKey,
                Reason = reason,
                EditLeaseToken = leaseToken
            },
            reason,
            requestHash);
    }

    private static string RequireText(string? value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A value is required.", parameterName);
        }
        var normalized = value.Trim();
        if (normalized.Length > maximumLength || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("The value is invalid.", parameterName);
        }
        return normalized;
    }
}

public sealed class CaseCustodyUnavailableException()
    : InvalidOperationException(
        "Case custody is unavailable until an approved production adapter is configured.")
{
}

public sealed record ExternalWorkDispatchClaim(
    Guid WorkItemId,
    string LeaseToken);

/// <summary>
/// Owns durable dispatch leasing for committed external work. A successful claim must be
/// persisted before it is returned, and an expired claim must be available for safe replay.
/// </summary>
public interface IExternalWorkStore
{
    Task PrepareDispatchAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) => Task.CompletedTask;

    Task<ExternalWorkDispatchClaim?> ClaimDispatchAsync(
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    /// <summary>
    /// Claims one known committed work item for publication without scanning
    /// the durable outbox.
    /// </summary>
    Task<ExternalWorkDispatchClaim?> ClaimDispatchAsync(
        Guid workItemId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task MarkDispatchedAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dispatchedAtUtc,
        CancellationToken cancellationToken);

    Task ReleaseDispatchAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken);

    Task MarkPoisonedAsync(
        Guid workItemId,
        DateTimeOffset failedAtUtc,
        CancellationToken cancellationToken);

    Task<bool> HoldsProcessingLeaseAsync(
        Guid workItemId,
        string leaseToken,
        CancellationToken cancellationToken);

    Task FailProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset failedAtUtc,
        string failureCode,
        string failureReason,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns a work item this attempt leases to pending, due at
    /// <paramref name="dueAtUtc"/>, with the attempt uncounted and no failure
    /// recorded: the work waits for other work to land, and nothing failed.
    /// An attempt that no longer holds the lease changes nothing.
    /// </summary>
    Task DeferProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// Publishes only the stable persisted work identifier. Delivery is at least once.
/// </summary>
public interface IExternalWorkEnqueuer
{
    Task EnqueueAsync(Guid workItemId, CancellationToken cancellationToken);
}

/// <summary>
/// The post-commit external/custody publication boundary. Composition must
/// provide it so accepted work cannot silently await a broad recovery scan.
/// </summary>
public interface ICommittedExternalWorkPublisher
{
    Task PublishAsync(Guid workItemId, CancellationToken cancellationToken);
}

public sealed class DispatchPendingExternalWork(
    IExternalWorkStore workStore,
    IExternalWorkEnqueuer workEnqueuer,
    TimeProvider timeProvider) : ICommittedExternalWorkPublisher
{
    private static readonly TimeSpan DispatchLeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailedDispatchDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Best-effort publication after the transaction that created this work
    /// has committed. Transport failure remains recoverable and never undoes
    /// the already-created case or custody state.
    /// </summary>
    public async Task ExecuteCommittedAsync(
        Guid workItemId,
        CancellationToken cancellationToken = default)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException("An external work item identifier is required.", nameof(workItemId));
        }

        var claim = await workStore.ClaimDispatchAsync(
            workItemId,
            timeProvider.GetUtcNow(),
            DispatchLeaseDuration,
            cancellationToken);
        if (claim is null)
        {
            return;
        }

        try
        {
            await EnqueueAndMarkDispatchedAsync(claim, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            try
            {
                await workStore.ReleaseDispatchAsync(
                    claim.WorkItemId,
                    claim.LeaseToken,
                    timeProvider.GetUtcNow(),
                    CancellationToken.None);
            }
            catch (Exception releaseException) when (IntakeExceptionPolicy.IsRecoverable(releaseException))
            {
                // The lease expires even if this best-effort release cannot be
                // persisted, and recovery publishes the work after it.
            }
        }
    }

    private async Task EnqueueAndMarkDispatchedAsync(
        ExternalWorkDispatchClaim claim,
        CancellationToken cancellationToken)
    {
        await workEnqueuer.EnqueueAsync(claim.WorkItemId, cancellationToken);
        await workStore.MarkDispatchedAsync(
            claim.WorkItemId,
            claim.LeaseToken,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }

    public Task PublishAsync(Guid workItemId, CancellationToken cancellationToken) =>
        ExecuteCommittedAsync(workItemId, cancellationToken);

    public async Task<int> ExecuteAsync(
        int maximumItems,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await workStore.PrepareDispatchAsync(timeProvider.GetUtcNow(), cancellationToken);
        var dispatched = 0;
        while (dispatched < maximumItems)
        {
            var claim = await workStore.ClaimDispatchAsync(
                timeProvider.GetUtcNow(),
                DispatchLeaseDuration,
                cancellationToken);
            if (claim is null)
            {
                break;
            }

            if (claim.WorkItemId == Guid.Empty || string.IsNullOrWhiteSpace(claim.LeaseToken))
            {
                throw new InvalidOperationException(
                    "A claimed external work item must have an identifier and lease token.");
            }

            try
            {
                await EnqueueAndMarkDispatchedAsync(claim, cancellationToken);
            }
            catch
            {
                await workStore.ReleaseDispatchAsync(
                    claim.WorkItemId,
                    claim.LeaseToken,
                    timeProvider.GetUtcNow().Add(FailedDispatchDelay),
                    CancellationToken.None);
                throw;
            }

            dispatched++;
        }

        return dispatched;
    }
}

public sealed class ReconcilePoisonedExternalWork(
    IExternalWorkStore workStore,
    TimeProvider timeProvider,
    SettleReceiptAwaitingOcr settleReceipt)
{
    public async Task ExecuteAsync(
        Guid workItemId,
        CancellationToken cancellationToken = default)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "An external work item identifier is required.",
                nameof(workItemId));
        }

        await workStore.MarkPoisonedAsync(
            workItemId,
            timeProvider.GetUtcNow(),
            cancellationToken);
        await settleReceipt.ExecuteAsync(workItemId, cancellationToken);
    }
}

public interface IProcessQueuedCustody
{
    Task ExecuteAsync(Guid workId, CancellationToken cancellationToken);
}

public enum CaseArtifactCustodyDisposition { Confirmed, Pending, Failed, Unknown, AlreadyHeld }

/// <summary>
/// Which of a Case's Box folders a retained artifact is filed in: the Case
/// folder, or the <c>a.</c> folder of an Inspection + Audit Case's Audit.
/// </summary>
public enum CaseCustodyFolder { Case, Audit }

/// <param name="RetainedStorageKey">
/// Where the caller read <paramref name="Content"/> from, when that is the
/// intake artifact store. Custody keeps that copy as the pending copy, without
/// storing or reading the bytes again, when the store adopts the key
/// (<see cref="IIntakeQuarantineArtifactStore.TryAdopt"/>); otherwise
/// it stores the bytes itself.
/// </param>
/// <param name="SeriesIdentity">
/// The document a regenerated file replaces, when there is one. A later file
/// of the same series, in the same Case folder, goes into Box as a new version
/// of the series' Box file instead of as a file of its own, and that file
/// keeps its name (operator, 4 November 2026). Null for a file that never
/// replaces another.
/// </param>
/// <param name="FileInline">
/// Whether the call uploads the version it records to Box itself. False
/// stages and records the version Pending, with its pending copy, and answers
/// Pending without uploading: the pending-custody sweep files it on its next
/// run once the document's folder exists. For a document Generate report
/// makes, so no press waits for an upload. A holding retention is refused it.
/// </param>
public sealed record CaseArtifactCustodyRequest(
    ActionActor Actor, Guid? CaseId, Guid? IntakeReceiptId, string OccurrenceIdentity,
    string OperationKey, string FileName, string MediaType, long ContentLength,
    string Sha256, Stream Content,
    DocumentSemanticRole SemanticRole = DocumentSemanticRole.OriginalSource,
    DocumentSource Source = DocumentSource.Generated,
    long? ExpectedCaseVersion = null,
    bool IsAutomaticIntakeEvidencePromotion = false,
    CaseCustodyFolder Folder = CaseCustodyFolder.Case,
    string? RetainedStorageKey = null,
    string? SeriesIdentity = null,
    long? ExpectedAssociationVersion = null,
    IReadOnlyList<CaseArtifactFilingProof>? CompletionProofs = null,
    Guid? ImageReservationId = null,
    UploadImageOverride? Override = null,
    string? DuplicateArrival = null,
    IntakeSourceChannel? PromotionSourceChannel = null,
    bool FileInline = true);

public sealed record CaseArtifactFilingProof(
    Guid AssetId, Guid VersionId, string? BoxFileId, string? BoxVersionId, string? CaseRootRemoteId);
public sealed record CaseArtifactCustodyResult(
    CaseArtifactCustodyDisposition Disposition, Guid? DocumentId, Guid? VersionId, Guid? OccurrenceId,
    string? BoxFileId, string? BoxVersionId, string? Sha256, long? ContentLength,
    string? MediaType, string? FailureCode, string? PendingContentStorageKey,
    CaseArtifactFilingProof? FilingProof = null,
    bool FilingIncomplete = false);

/// <summary>
/// The file a filing names was recorded on the Case and has since been
/// removed from it, so nothing is left to file. It is a
/// <see cref="FileNotFoundException"/>, so a caller that treats every missing
/// file alike still does.
/// </summary>
public sealed class CaseArtifactRemovedException()
    : FileNotFoundException("The Case artifact version was removed.");

/// <summary>
/// Content filed as the next version of a Case image that is already filed:
/// (see docs/product/photo-capture.md): the occurrence the image stands as keeps its
/// identity, tags, report place and preparation and names the new version,
/// and Box takes the bytes as the next version of the same file, which keeps
/// its name. The full-size original a phone sends after its compressed
/// photo is what this is for.
/// </summary>
public sealed record CaseArtifactVersionRequest(
    ActionActor Actor, Guid CaseId, Guid OccurrenceId, string FileName, string MediaType,
    long ContentLength, string Sha256, Stream Content,
    string? ArrivalKey = null);

/// <summary>
/// Box definitively said that the configured holding folder does not exist.
/// The hand-over remains uncertain and its durable custody state stays
/// Unknown; this cause only lets intake stop spending retries on the same
/// confirmed configuration fault.
/// </summary>
public sealed class HoldingFolderNotFoundException(Exception cause)
    : Exception("Box confirmed that the configured holding folder does not exist.", cause)
{
    public const string FailureCode = "holding_folder_missing";
}

public enum HoldingFolderCheck
{
    Inconclusive = 0,
    Present = 1,
    NotFound = 2
}

public interface ICaseArtifactCustody
{
    Task<CaseArtifactCustodyResult> RetainAsync(
        CaseArtifactCustodyRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Checks the currently configured holding folder without writing to it.
    /// </summary>
    Task<HoldingFolderCheck> CheckConfiguredHoldingFolderAsync(
        CancellationToken cancellationToken) =>
        Task.FromResult(HoldingFolderCheck.Inconclusive);

    /// <summary>
    /// Files <see cref="CaseArtifactVersionRequest.Content"/> as the next
    /// version of the image the occurrence names. The same bytes again answer
    /// the version they already made; an occurrence that no longer names the
    /// image's current version is refused. A custody that files no later
    /// versions throws.
    /// </summary>
    Task<CaseArtifactCustodyResult> RetainNextVersionAsync(
        CaseArtifactVersionRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This custody files no later versions of a Case image.");

    /// <summary>
    /// Marks the calls made until it is disposed as one batch of document
    /// writes, so writes into one folder may share a single folder proof.
    /// A custody with no folder proof to share returns an empty scope.
    /// Disposal is awaited because a custody may leave its best-effort
    /// follow-up work (the read-cache publish of a filed document) running
    /// beside the next write; the scope ends only when that work has.
    /// </summary>
    IAsyncDisposable BeginDocumentBatch() => NoCustodyBatch.Instance;
}

/// <summary>The batch scope of a custody that has nothing to share across a batch.</summary>
public sealed class NoCustodyBatch : IDisposable, IAsyncDisposable
{
    public static NoCustodyBatch Instance { get; } = new();
    private NoCustodyBatch() { }
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Reads the durable state of an exact Case artifact occurrence and version. A pending result
/// retains its logical identities so callers can retry after process restart.
/// This is custody state, not report readiness or permission to send.
/// </summary>
public interface ICaseArtifactCustodyStatus
{
    Task<CaseArtifactCustodyResult> GetAsync(
        ActionActor actor, Guid caseId, Guid documentId, Guid versionId, Guid occurrenceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Finds an accepted intent after a response was lost, without offering
    /// content again. Null means no committed intent was observed; it does not
    /// authorize a new operation key or prove an in-flight call cannot commit.
    /// </summary>
    Task<CaseArtifactCustodyResult?> FindByOperationKeyAsync(
        ActionActor actor, Guid caseId, string operationKey,
        CancellationToken cancellationToken);
}
