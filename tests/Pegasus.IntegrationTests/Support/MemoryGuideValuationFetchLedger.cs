using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.IntegrationTests.Support;

/// <summary>
/// The guide valuation ask ledger's contract in memory, for a host whose Case
/// is a recording fake with no Cases row for the ledger's key and no cards: a
/// key is one row, and an answered key is not asked again.
/// </summary>
internal sealed class MemoryGuideValuationFetchLedger : IGuideValuationFetchLedger
{
    private readonly Dictionary<GuideValuationFetchKey, (string Token, bool Answered, DateTimeOffset Expires)> rows = [];
    private readonly Lock gate = new();

    public Task<string?> TryClaimAsync(
        GuideValuationFetchKey key,
        ActionActor actor,
        DateTimeOffset nowUtc,
        DateTimeOffset claimExpiresAtUtc,
        CancellationToken cancellationToken)
    {
        key = GuideValuationFetchPolicy.Canonical(key);
        lock (gate)
        {
            if (rows.TryGetValue(key, out var row) && (row.Answered || row.Expires > nowUtc))
            {
                return Task.FromResult<string?>(null);
            }

            var token = Guid.NewGuid().ToString("N");
            rows[key] = (token, false, claimExpiresAtUtc);
            return Task.FromResult<string?>(token);
        }
    }

    public Task<Guid?> MarkAnsweredAsync(
        GuideValuationFetchKey key,
        string claimToken,
        ActionActor actor,
        decimal retailValue,
        decimal tradeValue,
        DateOnly quotedMonth,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        key = GuideValuationFetchPolicy.Canonical(key);
        lock (gate)
        {
            if (rows.TryGetValue(key, out var row) && row.Token == claimToken)
            {
                rows[key] = row with { Answered = true };
                return Task.FromResult<Guid?>(Guid.NewGuid());
            }
        }

        return Task.FromResult<Guid?>(null);
    }

    public Task ReleaseAsync(GuideValuationFetchKey key, string claimToken, CancellationToken cancellationToken)
    {
        key = GuideValuationFetchPolicy.Canonical(key);
        lock (gate)
        {
            if (rows.TryGetValue(key, out var row) && row.Token == claimToken && !row.Answered)
            {
                rows.Remove(key);
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<GuideValuationAnswer>>([]);

    public Task<GuideValuationAnswer?> FindLatestAnswerByActorAsync(
        Guid caseId, ValuationSource source, ActionActor actor, CancellationToken cancellationToken) =>
        Task.FromResult<GuideValuationAnswer?>(null);

    public Task<GuideValuationAnswer?> FindClearedAnswerAsync(
        GuideValuationFetchKey key, CaseWorkSelector work, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        Task.FromResult<GuideValuationAnswer?>(null);
}
