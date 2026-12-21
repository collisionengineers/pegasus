using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Intake;

/// <summary>The reviewed identity an attach confirmation carries.</summary>
public sealed record UploadAttachmentInput(
    Guid OperationId,
    long ExpectedReceiptVersion,
    long ExpectedCaseVersion);

/// <summary>
/// A prepared target: the exact Case or Triage Case a typed reference or a
/// chosen candidate resolves to for one receipt, with the versions the
/// confirmation repeats before the write.
/// </summary>
public sealed record UploadAttachmentTarget(
    Guid ReceiptId,
    IntakeAssociationDestination Destination,
    UploadAttachmentInput Input);

/// <summary>Why a single upload was not added to a Case. Each has one sentence on the page.</summary>
public enum UploadAttachmentRefusal
{
    ReceiptNotFound,
    Incomplete,
    TargetNotChosen,
    NoSingleTarget,
    AssociatedByAnotherDecision,
    ReceiptChanged,
    AssociatedElsewhere,
    DestinationUnavailable,
    CaseChanged,
    CouldNotLink
}

/// <summary>
/// What adding one uploaded file to a Case did. <see cref="Linked"/> is also
/// true of a repeat of the exact decision already recorded
/// (<see cref="Replayed"/>), which is the acknowledgement of that decision and
/// not a second write.
/// </summary>
public sealed record UploadAttachmentOutcome(
    bool Linked,
    bool Replayed,
    IntakeAssociationDestination? Destination,
    string? CurrentCaseReference,
    UploadAttachmentRefusal? Refusal)
{
    public static UploadAttachmentOutcome Refused(UploadAttachmentRefusal refusal, string? currentCaseReference = null) =>
        new(false, false, null, currentCaseReference, refusal);
}

/// <summary>Why a submission's files were not added to a Case.</summary>
public enum UploadAttachmentGroupRefusal
{
    NothingLeft,
    Incomplete,
    TargetNotChosen,
    NoSingleTarget,
    MemberUnavailable,
    DifferentDecision,
    NothingAdded,
    MemberChanged,
    CaseChanged,
    MemberNotOffered,
    Unconfirmed
}

/// <summary>
/// What adding a submission's completed files to one Case did. A repeat of
/// the identical decision on every member is acknowledged as linked.
/// </summary>
public sealed record UploadAttachmentGroupOutcome(
    bool Linked,
    string? Reference,
    UploadAttachmentGroupRefusal? Refusal);

/// <summary>
/// The staff decision to add uploaded material to an existing Case or Triage
/// Case: the destinations every one of a set of receipts may join, the target
/// a confirmation prepares before the write, and the attach itself. Orchestration
/// only: a destination comes from the association policy, the write is the
/// leased, replay-protected <see cref="ILinkIntake"/> (which brings a
/// registered Image-initiated Case through its merge transition), and the
/// authority is claimed by <see cref="OneCommandEditAuthority"/>, so no
/// business rule lives here. The outcome names what happened; the sentence a
/// reader sees is the caller's.
/// </summary>
public sealed class UploadAttachmentDecision(
    IGetIntake getIntake,
    IIntakeAssociationDestinationQueries destinations,
    ISearchCases searchCases,
    ILinkIntake linkIntake,
    OneCommandEditAuthority authority)
{
    /// <summary>
    /// The Cases every one of the receipts may join that the term finds, as
    /// the association policy reads them.
    /// </summary>
    public async Task<IReadOnlyList<IntakeAssociationDestination>> SearchAsync(
        IReadOnlyList<Guid> receiptIds,
        string term,
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        await CommonAsync(receiptIds, actor, (receipt, token) => destinations.SearchAsync(receipt, term, actor, token), cancellationToken);

    /// <summary>The Cases every one of the receipts may join, as the policy suggests them.</summary>
    public async Task<IReadOnlyList<IntakeAssociationDestination>> SuggestAsync(
        IReadOnlyList<Guid> receiptIds,
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        await CommonAsync(receiptIds, actor, (receipt, token) => destinations.GetSuggestedAsync(receipt, actor, token), cancellationToken);

    /// <summary>
    /// The target a typed reference resolves to for one receipt: exactly one
    /// Case or Triage Case, or none. Resolving text is not consent to write.
    /// </summary>
    public async Task<UploadAttachmentTarget?> PrepareByReferenceAsync(
        Guid receiptId,
        string? reference,
        Guid operationId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty || expectedReceiptVersion < 0)
        {
            return null;
        }

        var receipt = await ReceiptAsync(receiptId, expectedReceiptVersion, actor, cancellationToken);
        if (receipt is null)
        {
            return null;
        }

        var resolved = await ResolveReferenceAsync(reference, actor, cancellationToken);
        return resolved is { } caseId && caseId != Guid.Empty
            ? await TargetAsync(receipt, caseId, operationId, actor, cancellationToken)
            : null;
    }

    /// <summary>
    /// The target a chosen candidate is, re-read for one receipt: its exact
    /// identity and versions, so a confirmation repeats what will be written.
    /// </summary>
    public async Task<UploadAttachmentTarget?> PrepareByCaseAsync(
        Guid receiptId,
        Guid caseId,
        Guid operationId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty || expectedReceiptVersion < 0 || caseId == Guid.Empty)
        {
            return null;
        }

        var receipt = await ReceiptAsync(receiptId, expectedReceiptVersion, actor, cancellationToken);
        return receipt is null ? null : await TargetAsync(receipt, caseId, operationId, actor, cancellationToken);
    }

    /// <summary>
    /// Adds one uploaded file to a Case or Triage Case the staff member chose.
    /// A matching Case alone is not proof of a repeat: another staff member's
    /// or a prior decision stays a conflict. The persisted operation identity
    /// is the exact decision that is safe to acknowledge again.
    /// </summary>
    public async Task<UploadAttachmentOutcome> AttachAsync(
        Guid receiptId,
        Guid? caseId,
        UploadAttachmentInput input,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var receipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken);
        if (receipt is null)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.ReceiptNotFound);
        }

        if (input.OperationId == Guid.Empty || input.ExpectedReceiptVersion < 0 || input.ExpectedCaseVersion < 0)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.Incomplete);
        }

        // Typed input without a target version must take the confirmation a
        // page prepared; it cannot write.
        if (caseId is null)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.TargetNotChosen);
        }

        var targetCaseId = caseId.Value;
        if (targetCaseId == Guid.Empty)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.NoSingleTarget);
        }

        var operationKey = OperationKey(
            "upload-attach", input.OperationId, receiptId, targetCaseId, input.ExpectedReceiptVersion, input.ExpectedCaseVersion, actor);
        if (receipt.CurrentCaseId == targetCaseId)
        {
            return string.Equals(receipt.ManualAssociationOperationKey, operationKey, StringComparison.Ordinal)
                ? new UploadAttachmentOutcome(true, Replayed: true, null, receipt.CurrentCaseReference, null)
                : UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.AssociatedByAnotherDecision);
        }

        if (receipt.Version != input.ExpectedReceiptVersion)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.ReceiptChanged);
        }

        if (receipt.CurrentCaseId is not null)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.AssociatedElsewhere, receipt.CurrentCaseReference);
        }

        var destination = await destinations.GetAsync(receipt, targetCaseId, actor, cancellationToken);
        if (destination is null)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.DestinationUnavailable);
        }

        if (destination.Version != input.ExpectedCaseVersion)
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.CaseChanged);
        }

        try
        {
            // A Triage Case destination is claimed through its Triage edit scope.
            // The claim is keyed from the decision and is not released when the
            // link fails, so the same confirmation retried replays this claim.
            var lease = await authority.ClaimAsync(
                destination.CaseId,
                destination.IsTriageCase,
                input.ExpectedCaseVersion,
                actor,
                $"upload-attach-lease:{operationKey}",
                cancellationToken);
            await linkIntake.ExecuteAsync(
                new LinkIntakeRequest(
                    receiptId,
                    targetCaseId,
                    receipt.Version,
                    lease.Version,
                    lease.Token,
                    actor,
                    operationKey,
                    Reason: null),
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is not StaffAuthorizationException
            && (exception is ArgumentException or InvalidOperationException or KeyNotFoundException
                or IntakeAssociationConflictException
                || IntakeExceptionPolicy.IsTransientFailure(exception)))
        {
            return UploadAttachmentOutcome.Refused(UploadAttachmentRefusal.CouldNotLink);
        }

        return new UploadAttachmentOutcome(true, Replayed: false, destination, destination.Reference, null);
    }

    /// <summary>
    /// Adds a submission's completed files to one Case together, leaving any
    /// failed original unlinked. Only the identical decision on every member is
    /// a repeat. The claim is released even on rollback; a retry takes a fresh
    /// claim while every member keeps the original decision key.
    /// </summary>
    public async Task<UploadAttachmentGroupOutcome> AttachGroupAsync(
        Guid groupId,
        IReadOnlyList<Guid> memberReceiptIds,
        Guid? caseId,
        Guid operationId,
        IReadOnlyDictionary<Guid, long> expectedReceiptVersions,
        long expectedCaseVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memberReceiptIds);
        if (memberReceiptIds.Count == 0)
        {
            return new(false, null, UploadAttachmentGroupRefusal.NothingLeft);
        }

        if (operationId == Guid.Empty || expectedCaseVersion < 0
            || expectedReceiptVersions is null
            || memberReceiptIds.Any(id => !expectedReceiptVersions.TryGetValue(id, out var version) || version < 0))
        {
            return new(false, null, UploadAttachmentGroupRefusal.Incomplete);
        }

        if (caseId is null)
        {
            return new(false, null, UploadAttachmentGroupRefusal.TargetNotChosen);
        }

        var targetCaseId = caseId.Value;
        if (targetCaseId == Guid.Empty)
        {
            return new(false, null, UploadAttachmentGroupRefusal.NoSingleTarget);
        }

        var members = memberReceiptIds
            .Select((id, index) => new LinkIntakeGroupMember(
                id,
                expectedReceiptVersions[id],
                OperationKey(
                    $"upload-attach-group:{groupId:N}", operationId, id, targetCaseId,
                    expectedReceiptVersions[id], expectedCaseVersion + index, actor)))
            .ToArray();

        try
        {
            var receipts = await getIntake.ExecuteManyAsync(memberReceiptIds, actor, cancellationToken);
            if (receipts.Count != members.Length)
            {
                return new(false, null, UploadAttachmentGroupRefusal.MemberUnavailable);
            }

            if (receipts.Any(receipt => receipt.CurrentCaseId is not null))
            {
                return Recorded(receipts);
            }

            var destination = await destinations.GetAuthorityAsync(targetCaseId, actor, cancellationToken);
            if (destination is null || destination.Version != expectedCaseVersion)
            {
                return new(false, null, UploadAttachmentGroupRefusal.CaseChanged);
            }

            if (receipts.Any(receipt => receipt.Version != expectedReceiptVersions[receipt.Id]))
            {
                return new(false, null, UploadAttachmentGroupRefusal.MemberChanged);
            }

            if (receipts.Any(receipt => !IntakeAssociationDestinationPolicy.CanOffer(receipt)))
            {
                return new(false, null, UploadAttachmentGroupRefusal.MemberNotOffered);
            }

            var claim = await authority.ClaimAsync(
                targetCaseId,
                destination.IsTriageCase,
                expectedCaseVersion,
                actor,
                $"upload-attach-lease:{Guid.NewGuid():N}",
                cancellationToken);
            try
            {
                await linkIntake.ExecuteGroupAsync(
                    new LinkIntakeGroupRequest(groupId, targetCaseId, expectedCaseVersion, claim.Token, actor, members),
                    cancellationToken);
            }
            finally
            {
                await ReleaseQuietlyAsync(claim, actor);
            }

            return new UploadAttachmentGroupOutcome(true, destination.Reference, null);
        }
        catch (Exception exception) when (exception is not StaffAuthorizationException
            && IntakeExceptionPolicy.IsRecoverable(exception))
        {
            // The write may have succeeded even if its acknowledgement or a
            // later handoff failed. Read again outside the transaction.
            try
            {
                var current = await getIntake.ExecuteManyAsync(memberReceiptIds, actor, cancellationToken);
                if (current.Count == members.Length)
                {
                    return Recorded(current);
                }
            }
            catch (Exception readFailure) when (readFailure is not StaffAuthorizationException
                && IntakeExceptionPolicy.IsRecoverable(readFailure))
            {
                // Neither the write nor its read-back gave a definite result.
            }

            return new(false, null, UploadAttachmentGroupRefusal.Unconfirmed);
        }

        UploadAttachmentGroupOutcome Recorded(IReadOnlyList<IntakeReceipt> receipts)
        {
            if (receipts.All(receipt => receipt.CurrentCaseId is null))
            {
                // A later reversal can also leave no active links. Only unchanged
                // receipts prove that this write rolled back.
                return new(
                    false,
                    null,
                    receipts.All(receipt => receipt.Version == expectedReceiptVersions[receipt.Id])
                        ? UploadAttachmentGroupRefusal.NothingAdded
                        : UploadAttachmentGroupRefusal.MemberChanged);
            }

            for (var index = 0; index < receipts.Count; index++)
            {
                var receipt = receipts[index];
                if (receipt.CurrentCaseId != targetCaseId
                    || !string.Equals(receipt.ManualAssociationOperationKey, members[index].OperationKey, StringComparison.Ordinal))
                {
                    return new(false, null, UploadAttachmentGroupRefusal.DifferentDecision);
                }
            }

            return new UploadAttachmentGroupOutcome(true, receipts[0].CurrentCaseReference, null);
        }
    }

    /// <summary>
    /// The persisted identity of one staff decision: the operation, the
    /// receipt, the Case, both reviewed versions and who decided, hashed. The
    /// same decision by the same person hashes the same, so a repeat of it is
    /// recognised and nothing else is.
    /// </summary>
    public static string OperationKey(
        string scope,
        Guid operationId,
        Guid receiptId,
        Guid caseId,
        long receiptVersion,
        long caseVersion,
        ActionActor actor)
    {
        var material = $"{scope}|{operationId:N}|{receiptId:N}|{caseId:N}|{receiptVersion}|{caseVersion}|{actor.Kind}|{actor.SubjectId}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..32];
        return $"upload-confirm:{hash}";
    }

    private async Task<IReadOnlyList<IntakeAssociationDestination>> CommonAsync(
        IReadOnlyList<Guid> receiptIds,
        ActionActor actor,
        Func<IntakeReceipt, CancellationToken, Task<IReadOnlyList<IntakeAssociationDestination>>> read,
        CancellationToken cancellationToken)
    {
        if (receiptIds is null || receiptIds.Count == 0 || receiptIds.Any(id => id == Guid.Empty))
        {
            return [];
        }

        Dictionary<Guid, IntakeAssociationDestination>? common = null;
        foreach (var receiptId in receiptIds.Distinct())
        {
            var receipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken);
            if (receipt is null)
            {
                return [];
            }

            var candidates = (await read(receipt, cancellationToken)).ToDictionary(item => item.CaseId);
            common = common is null
                ? candidates
                : common.Where(item => candidates.ContainsKey(item.Key)).ToDictionary(item => item.Key, item => item.Value);
            if (common.Count == 0)
            {
                return [];
            }
        }

        return [.. common!.Values];
    }

    private async Task<IntakeReceipt?> ReceiptAsync(
        Guid receiptId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var receipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken);
        return receipt is null || receipt.Version != expectedReceiptVersion ? null : receipt;
    }

    private async Task<UploadAttachmentTarget?> TargetAsync(
        IntakeReceipt receipt,
        Guid caseId,
        Guid operationId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var destination = await destinations.GetAsync(receipt, caseId, actor, cancellationToken);
        return destination is null
            ? null
            : new UploadAttachmentTarget(
                receipt.Id,
                destination,
                new UploadAttachmentInput(operationId, receipt.Version, destination.Version));
    }

    private async Task<Guid?> ResolveReferenceAsync(
        string? reference,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var trimmed = reference?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        var result = await searchCases.ExecuteAsync(
            new(actor, new(CaseReference: trimmed, IncludeTriage: true), Page: 1, PageSize: 2),
            cancellationToken);
        var exact = result.Items.Where(item => string.Equals(item.Reference, trimmed, StringComparison.OrdinalIgnoreCase)).ToArray();
        var candidates = exact.Length > 0 ? exact : result.Items.ToArray();
        return candidates.Length == 1 ? candidates[0].CaseId : null;
    }

    /// <summary>
    /// Gives the authority back without changing the command's outcome: a
    /// write that ended the authority itself left nothing to release, and a
    /// release that fails for a recoverable reason is dropped, since an
    /// unreleased authority lapses by itself.
    /// </summary>
    private async Task ReleaseQuietlyAsync(OneCommandEditClaim claim, ActionActor actor)
    {
        try
        {
            await authority.ReleaseAsync(
                claim, actor, OneCommandEditAuthority.DeriveOperationKey(claim.OperationKey, ":release"), CancellationToken.None);
        }
        catch (Exception exception) when (OneCommandEditAuthority.WriteEndedIt(actor, exception))
        {
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
        }
    }
}
