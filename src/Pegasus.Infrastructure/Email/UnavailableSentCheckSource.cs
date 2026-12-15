using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Email;

internal sealed class UnavailableSentCheckSource : IApprovedSentCheckSource
{
    public Task<ApprovedSentItem?> FindExactAsync(ApprovedSentPollLease lease, Guid operationId,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken) =>
        Task.FromResult<ApprovedSentItem?>(null);
}
