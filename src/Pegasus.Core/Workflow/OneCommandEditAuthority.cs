using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Workflow;

/// <summary>
/// The edit authority one command claims, runs under and gives back when it is made from
/// anywhere but the record's own page: a Triage Case's Triage edit scope, and any other Case's
/// edit lease. A Triage Case has no Case edit lease, so its scope is its edit authority wherever
/// a Case needs one; its page holds that same scope across its saves (<see cref="EditScopeAuthority"/>).
/// This is the one owner of that choice; Web runs a command under it and releases it afterwards.
/// </summary>
public sealed class OneCommandEditAuthority(
    CaseEditLeases caseLeases,
    IEditScopeLeases editScopes,
    IEditScopeRequests editScopeRequests)
{
    /// <summary>The longest operation key Core accepts on a lease or scope request.</summary>
    public const int MaximumOperationKeyLength = 100;

    private readonly CaseEditLeases _caseLeases =
        caseLeases ?? throw new ArgumentNullException(nameof(caseLeases));

    private readonly IEditScopeLeases _editScopes =
        editScopes ?? throw new ArgumentNullException(nameof(editScopes));

    private readonly IEditScopeRequests _editScopeRequests =
        editScopeRequests ?? throw new ArgumentNullException(nameof(editScopeRequests));

    /// <summary>
    /// Claims the Case's authority for one command: its Triage edit scope when
    /// <paramref name="isTriageCase"/>, otherwise its edit lease. A refused claim throws the
    /// refusal of the authority it asked for, and nothing is written. A member of staff already
    /// editing the Triage Case runs the command under the scope they hold, which stands afterwards
    /// (<see cref="OneCommandEditClaim.HeldBefore"/>).
    /// </summary>
    public async Task<OneCommandEditClaim> ClaimAsync(
        Guid caseId,
        bool isTriageCase,
        long expectedVersion,
        ActionActor actor,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (isTriageCase)
        {
            try
            {
                var scope = await _editScopes.ClaimAsync(
                    new ClaimEditScopeRequest(EditScopeKind.Triage, caseId, expectedVersion, actor, operationKey),
                    cancellationToken);
                return new(caseId, true, scope.RecordVersion, scope.Token, operationKey);
            }
            catch (EditScopeConflictException) when (actor.Kind == ActorKind.Staff)
            {
                // The version was checked before the holder, so the command runs at the one expected.
                var view = await _editScopeRequests.ReadRequestAsync(
                    EditScopeKind.Triage, caseId, actor, cancellationToken);
                if (view.OwnLease is { } own)
                {
                    return new(caseId, true, expectedVersion, own.Token, operationKey) { HeldBefore = true };
                }
                throw;
            }
        }

        var lease = await _caseLeases.ClaimAsync(
            new ClaimCaseEditLeaseRequest(caseId, expectedVersion, actor, operationKey),
            cancellationToken);
        return new(caseId, false, lease.Version, lease.Token, operationKey);
    }

    /// <summary>
    /// Gives a claimed authority back through the port that issued it. A scope its holder was
    /// already editing under is not the command's to give back.
    /// </summary>
    public Task ReleaseAsync(
        OneCommandEditClaim claim,
        ActionActor actor,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.HeldBefore)
        {
            return Task.CompletedTask;
        }

        return claim.IsTriageCase
            ? _editScopes.ReleaseAsync(
                new ReleaseEditScopeRequest(EditScopeKind.Triage, claim.CaseId, actor, operationKey, claim.Token),
                cancellationToken)
            : _caseLeases.ReleaseAsync(
                new ReleaseCaseEditLeaseRequest(claim.CaseId, actor, operationKey, claim.Token),
                cancellationToken);
    }

    /// <summary>
    /// Whether a refused release after a command that completed is only the write having ended
    /// the authority itself: a staff write ends its lease, and one that closes a record its scope
    /// (<see cref="CaseEditAuthority.WriteEndsLease"/>), so the port then answers that this holder
    /// and token hold nothing (expired), or that the record has moved to another claim since
    /// (conflict). That is the expected outcome of a successful write, not a release that was due
    /// and did not happen.
    /// </summary>
    public static bool WriteEndedIt(ActionActor actor, Exception releaseRefusal)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(releaseRefusal);
        return CaseEditAuthority.WriteEndsLease(actor.Kind, keepsLease: false, actor.ThroughAssistant)
            && releaseRefusal is CaseEditLeaseExpiredException
                or CaseEditLeaseConflictException
                or EditScopeExpiredException
                or EditScopeConflictException;
    }

    /// <summary>
    /// A Case's lease is claimed at its current version whatever older version the claim expects,
    /// which is what a staff page needs. A connector's one-command write has no such page: the
    /// version it sends is the Case its caller read, so a Case that moved past it refuses the
    /// write as changed before the command runs (operator, 24 December 2026). A claim replayed
    /// by its key answers the version it was first claimed at, so a repeated write is not
    /// refused for the version its own first attempt moved.
    /// </summary>
    public static void RequireCaseWriteAtExpectedVersion(OneCommandEditClaim claim, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (!claim.IsTriageCase)
        {
            CaseEditAuthority.RequireVersion(claim.CaseId, claim.Version, expectedVersion);
        }
    }

    /// <summary>
    /// An operation key derived from another, so a replay of the command replays its claim and
    /// release, within <see cref="MaximumOperationKeyLength"/>. A key too long to take the suffix
    /// stands as the first thirty-two characters of its SHA-256, so two keys that share a beginning
    /// derive different keys.
    /// </summary>
    public static string DeriveOperationKey(string operationKey, string suffix)
    {
        ArgumentNullException.ThrowIfNull(operationKey);
        ArgumentNullException.ThrowIfNull(suffix);
        var room = MaximumOperationKeyLength - suffix.Length;
        return (operationKey.Length > room
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operationKey)))[..32]
            : operationKey) + suffix;
    }
}

/// <summary>
/// The authority one command claimed: the Case, whether it is a Triage Case's scope, the version
/// the claim was made at, the token the command presents, and the claim's operation key.
/// </summary>
public sealed record OneCommandEditClaim(
    Guid CaseId,
    bool IsTriageCase,
    long Version,
    string Token,
    string OperationKey)
{
    /// <summary>The command runs under the scope its actor was already editing with, which its release leaves standing.</summary>
    public bool HeldBefore { get; init; }
}
