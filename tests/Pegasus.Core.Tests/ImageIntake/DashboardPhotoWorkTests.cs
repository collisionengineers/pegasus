using Pegasus.Core.ImageIntake;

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

    private sealed class RecordingStore : IDashboardPhotoWorkStore
    {
        public DashboardPhotoClaim Claim { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "lease");
        public string? Outcome { get; private set; }
        public bool Retried { get; private set; }
        public Task<DashboardPhotoClaim?> ClaimAsync(Guid workItemId, DateTimeOffset now, TimeSpan lease, CancellationToken cancellationToken) =>
            Task.FromResult<DashboardPhotoClaim?>(Claim);
        public Task CompleteAsync(DashboardPhotoClaim claim, string outcome, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Outcome = outcome;
            return Task.CompletedTask;
        }
        public Task RetryAsync(DashboardPhotoClaim claim, DateTimeOffset dueAt, CancellationToken cancellationToken)
        {
            Retried = true;
            return Task.CompletedTask;
        }
    }
}
