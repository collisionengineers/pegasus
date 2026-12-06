using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardPhotoWorkTests
{
    [Fact]
    public async Task WorkerSwitchedOffCompletesItsClaimWithoutReading()
    {
        var store = new RecordingStore();
        var handler = new ProcessDashboardPhoto(new DashboardReaderGate(false), store, null!, null!, TimeProvider.System);
        await handler.ExecuteAsync(store.Claim.WorkItemId, CancellationToken.None);
        Assert.Equal("reader_off", store.Outcome);
        Assert.False(store.Retried);
    }

    [Fact]
    public async Task RepeatedFailuresStopAtTheExistingOcrAttemptLimit()
    {
        var store = new RecordingStore();
        var handler = new ProcessDashboardPhoto(new DashboardReaderGate(true), store,
            new FailingReceipts(new IOException()), null!, TimeProvider.System);
        for (var attempt = 1; attempt <= IntakeOcrPolicy.MaximumAttempts; attempt++)
        {
            store.Claim = store.Claim with { AttemptCount = attempt };
            await handler.ExecuteAsync(store.Claim.WorkItemId, CancellationToken.None);
            Assert.Equal(attempt < IntakeOcrPolicy.MaximumAttempts, store.Retried);
        }
        Assert.Equal(nameof(IOException), store.Failure);
    }

    [Fact]
    public async Task BusyReaderReturnsTheClaimedAttemptEvenAtTheLimit()
    {
        var store = new RecordingStore();
        store.Claim = store.Claim with { AttemptCount = IntakeOcrPolicy.MaximumAttempts };
        var handler = new ProcessDashboardPhoto(new DashboardReaderGate(true), store,
            new FailingReceipts(new DashboardReaderBusyException()), null!, TimeProvider.System);
        await handler.ExecuteAsync(store.Claim.WorkItemId, CancellationToken.None);
        Assert.True(store.Retried);
        Assert.True(store.ReturnedAttempt);
        Assert.Null(store.Failure);
    }

    private sealed class FailingReceipts(Exception exception) : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) => throw exception;
    }

    private sealed class RecordingStore : IDashboardPhotoWorkStore
    {
        public DashboardPhotoClaim Claim { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "lease", 1);
        public string? Outcome { get; private set; }
        public bool Retried { get; private set; }
        public bool ReturnedAttempt { get; private set; }
        public string? Failure { get; private set; }
        public Task<DashboardPhotoClaim?> ClaimAsync(Guid workItemId, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken) =>
            Task.FromResult<DashboardPhotoClaim?>(Claim);
        public Task CompleteAsync(DashboardPhotoClaim claim, string outcome, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Outcome = outcome;
            return Task.CompletedTask;
        }
        public Task RetryAsync(DashboardPhotoClaim claim, DateTimeOffset dueAt, bool returnAttempt, CancellationToken cancellationToken)
        {
            Retried = true;
            ReturnedAttempt = returnAttempt;
            return Task.CompletedTask;
        }
        public Task CompleteFailureAsync(DashboardPhotoClaim claim, DashboardDeclineReason reason, string detail,
            DateTimeOffset now, CancellationToken cancellationToken)
        {
            Retried = false;
            Assert.Equal(DashboardDeclineReason.RecognitionFailure, reason);
            Failure = detail;
            return Task.CompletedTask;
        }
    }
}
