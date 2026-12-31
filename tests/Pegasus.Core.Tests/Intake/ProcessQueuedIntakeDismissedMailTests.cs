using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// Dismiss is how an e-mail with no Case is refused (docs/product/mailbox.md):
/// the queued processor links a mailbox message staff dismissed by no recorded
/// match, on a completed redelivery alike.
/// </summary>
public sealed class ProcessQueuedIntakeDismissedMailTests
{
    private static readonly Guid CaseId = Guid.Parse("20000000-0000-0000-0000-000000000011");

    /// <summary>
    /// A completed work item delivered again decides a unique recorded match
    /// again, as the first pass does: the message's dismissal is what stops
    /// the write.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACompletedRedeliveryLinksAMailboxMessageByItsRecordedMatchOnlyWhileNotDismissed(bool dismissed)
    {
        var receipt = MatchedMailReceipt();
        var evaluation = new IntakeEvaluationRevision(
            Guid.NewGuid(), Guid.NewGuid(), receipt.Id, 1, receipt.ReceivedAtUtc);
        var work = ProcessQueuedIntakeTransientFailureTests.ProxyStub.For<IIntakeWorkStore>((method, _) => method switch
        {
            nameof(IIntakeWorkStore.ClaimProcessingAsync) =>
                Task.FromResult<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?>(null),
            nameof(IIntakeWorkStore.GetCompletedEvaluationAsync) =>
                Task.FromResult<IntakeEvaluationRevision?>(evaluation),
            _ => throw new NotSupportedException($"Unexpected call to IIntakeWorkStore.{method}")
        });
        var receipts = new DismissedReceiptQueries(receipt, dismissed);
        var association = new RecordingAssociationStore();
        var allocation = ProcessQueuedIntakeTransientFailureTests.ProxyStub.For<IAllocateIntake>((method, _) => method switch
        {
            nameof(IAllocateIntake.AttemptAutomaticAsync) => Task.FromResult<IntakeAllocationResult?>(null),
            _ => throw new NotSupportedException($"Unexpected call to IAllocateIntake.{method}")
        });
        // Nothing is read from the source, and nothing is held: the processor
        // holds a message with no Case, and this one holds nothing.
        var processing = new ProcessIntake(null!, null!, null!, null!, null!, null!, [], null!, TimeProvider.System);
        var processor = new ProcessQueuedIntake(
            work,
            null!,
            processing,
            receipts,
            null!,
            null!,
            association,
            allocation,
            TimeProvider.System,
            null!);

        var result = await processor.ProcessAsync(evaluation.StagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.NoOp, result.Outcome);
        Assert.Equal(1, receipts.DismissalReads);
        Guid? expected = dismissed ? null : CaseId;
        Assert.Equal(expected, association.Request?.CaseId);
    }

    /// <summary>A mailbox receipt whose recorded case match names one Case.</summary>
    private static IntakeReceipt MatchedMailReceipt() => new(
        "follow-up.eml",
        "message/rfc822",
        1,
        new string('b', 64),
        new(IntakeSourceChannel.Mailbox, "dismissed-mail-token"),
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch,
        IntakeDecision.NeedsSorting,
        "Recorded for the test.",
        [],
        [],
        null,
        [],
        null,
        null,
        false,
        "test",
        "1",
        null,
        null,
        CaseMatchDecision: new CaseMatchEvaluationResult(
            CaseMatchOutcome.UniqueMatch,
            CaseId,
            null,
            new(null, "AB12CDE", null, null, null),
            [],
            "Recorded for the test.",
            PrincipalCaseMatchPolicy.Key,
            PrincipalCaseMatchPolicy.Version));

    /// <summary>One receipt's read, answering the dismissal question as told.</summary>
    private sealed class DismissedReceiptQueries(IntakeReceipt receipt, bool dismissed) : IIntakeReceiptQueries
    {
        public int DismissalReads { get; private set; }

        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<IntakeReceipt?>(receipt.Id == id ? receipt : null);

        public Task<bool> IsRetainedMailDismissedAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken)
        {
            DismissalReads++;
            return Task.FromResult(dismissed);
        }
    }

    private sealed class RecordingAssociationStore : IAutomaticCaseAssociationStore
    {
        public AutomaticCaseAssociationRequest? Request { get; private set; }

        public Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
            AutomaticCaseAssociationRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(AutomaticCaseAssociationOutcome.Associated);
        }
    }
}
