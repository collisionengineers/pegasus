using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Assessment;
using Pegasus.Core.Tests.Workflow;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The conditions on a single upload's acts: when its review awaits the
/// decision, when a retry is due, and what confirming a skipped picture does
/// under the staff member's authority on the Case.
/// </summary>
public sealed class UploadReviewActsTests
{
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    private static readonly Guid Case = Guid.NewGuid();

    [Fact]
    public void TheFileAwaitsItsDecisionOnceProcessedAndAttachable()
    {
        var complete = Status(QueuedIntakeStatusKind.Complete);
        var open = new UploadOutcomeFacts(UploadOutcomeFact.PossibleMatch, AttachReceiptId: Guid.NewGuid(), AttachReceiptVersion: 1);
        var settled = new UploadOutcomeFacts(UploadOutcomeFact.Attached, AttachReceiptId: Guid.NewGuid());
        var moving = new UploadOutcomeFacts(UploadOutcomeFact.Working, AttachReceiptId: Guid.NewGuid());
        var review = new UploadOutcomeFacts(UploadOutcomeFact.NeedsReview);

        Assert.True(UploadReviewActs.AwaitsDecision(complete, open));
        Assert.False(UploadReviewActs.AwaitsDecision(Status(QueuedIntakeStatusKind.Processing), open));
        Assert.False(UploadReviewActs.AwaitsDecision(complete, settled));
        Assert.False(UploadReviewActs.AwaitsDecision(complete, moving));
        Assert.False(UploadReviewActs.AwaitsDecision(complete, review));
        Assert.False(UploadReviewActs.AwaitsDecision(complete, null));
    }

    [Fact]
    public void ARetryIsDueOnlyWhileTheFileIsStillArriving()
    {
        Assert.True(UploadReviewActs.IsRetrying(Status(QueuedIntakeStatusKind.Received) with { RetryDueAtUtc = DateTimeOffset.UnixEpoch }));
        Assert.True(UploadReviewActs.IsRetrying(Status(QueuedIntakeStatusKind.Processing) with { RetryDueAtUtc = DateTimeOffset.UnixEpoch }));
        Assert.False(UploadReviewActs.IsRetrying(Status(QueuedIntakeStatusKind.Received)));
        Assert.False(UploadReviewActs.IsRetrying(Status(QueuedIntakeStatusKind.Complete) with { RetryDueAtUtc = DateTimeOffset.UnixEpoch }));
    }

    [Fact]
    public async Task ASkippedPictureIsConfirmedUnderTheStaffMembersAuthority()
    {
        var leases = new ScriptedCaseLeases();
        var pictures = new Pictures(
        [
            new(Filing: Guid.NewGuid(), Case, "CASE/2031/1", CaseVersion: 4, IsTriage: false, "photo.jpg", StagedReceiptId: Guid.NewGuid(), IntakeAssetId: null, Overridden: false)
        ]);
        var useCase = new OverrideSkippedUploadPicture(pictures, Authority(leases));
        var request = new SkippedPictureOverrideRequest(Guid.NewGuid(), Group: false, pictures.Offers[0].FilingId, Case, ExpectedCaseVersion: 4, Staff);

        var outcome = await useCase.ExecuteAsync(request);

        Assert.True(outcome.Confirmed);
        var claim = Assert.Single(leases.Claims);
        Assert.Equal(Case, claim.CaseId);
        Assert.Equal(4, claim.ExpectedVersion);
        var carried = Assert.Single(pictures.Overrides);
        Assert.Equal(request.FilingId, carried.Command.FilingId);
        Assert.Equal(ScriptedCaseLeases.Token, carried.Command.EditLeaseToken);
        Assert.Equal(Case, carried.CaseId);
        Assert.Equal(4, carried.CaseVersion);
        Assert.True(OverrideSkippedUploadPicture.IsOmitted(pictures.Offers, pictures.Offers[0].StagedReceiptId));
    }

    [Fact]
    public async Task ASkippedPictureAlreadyConfirmedOrNotOfferedIsLeftAlone()
    {
        var leases = new ScriptedCaseLeases();
        var filing = Guid.NewGuid();
        var pictures = new Pictures(
        [
            new(Filing: filing, Case, "CASE/2031/1", CaseVersion: 4, IsTriage: false, "photo.jpg", StagedReceiptId: Guid.NewGuid(), IntakeAssetId: null, Overridden: true)
        ]);
        var useCase = new OverrideSkippedUploadPicture(pictures, Authority(leases));

        var again = await useCase.ExecuteAsync(new(Guid.NewGuid(), false, filing, Case, ExpectedCaseVersion: 4, Staff));
        Assert.Equal(SkippedPictureOverrideRefusal.AlreadyOverridden, again.Refusal);

        var stale = await useCase.ExecuteAsync(new(Guid.NewGuid(), false, filing, Case, ExpectedCaseVersion: 3, Staff));
        Assert.Equal(SkippedPictureOverrideRefusal.NotOffered, stale.Refusal);

        var elsewhere = await useCase.ExecuteAsync(new(Guid.NewGuid(), false, Guid.NewGuid(), Case, ExpectedCaseVersion: 4, Staff));
        Assert.Equal(SkippedPictureOverrideRefusal.NotOffered, elsewhere.Refusal);

        Assert.Empty(leases.Claims);
        Assert.Empty(pictures.Overrides);
        Assert.False(OverrideSkippedUploadPicture.IsOmitted(pictures.Offers, pictures.Offers[0].StagedReceiptId));
    }

    private static OneCommandEditAuthority Authority(ScriptedCaseLeases leases) =>
        new(new CaseEditLeases(leases, new RecordingCaseEditSignal()), new UnusedEditScopes());

    private static QueuedIntakeStatus Status(QueuedIntakeStatusKind kind) =>
        new(Guid.NewGuid(), "upload.pdf", DateTimeOffset.UnixEpoch, kind, ProcessedReceiptId: Guid.NewGuid(), FailureCode: null);

    private sealed record Override((Guid SurfaceId, bool Group, Guid FilingId, string EditLeaseToken) Command, Guid CaseId, long CaseVersion);

    private sealed class Pictures(IReadOnlyList<UploadImageOffer> offers) : IUploadImageReview
    {
        public List<Override> Overrides { get; } = [];

        public IReadOnlyList<UploadImageOffer> Offers { get; private set; } = offers;

        public Task<IReadOnlyList<UploadImageOffer>> ListAsync(
            Guid surfaceId, bool group, ActionActor actor, CancellationToken cancellationToken) => Task.FromResult(Offers);

        public Task OverrideAsync(
            UploadImageOverride command, Guid caseId, long expectedVersion, ActionActor actor, CancellationToken cancellationToken)
        {
            Overrides.Add(new(command, caseId, expectedVersion));
            Offers = [.. Offers.Select(item => item.FilingId == command.FilingId ? item with { Overridden = true } : item)];
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> FilesAlreadyHeldAsync(
            IReadOnlyCollection<Guid> receiptIds, Guid? caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
