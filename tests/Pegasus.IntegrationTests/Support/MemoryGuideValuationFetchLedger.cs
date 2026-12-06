using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.IntegrationTests.Support;

/// <summary>
/// The guide valuation ask ledger's contract in memory, for a host whose Case
/// is a recording fake with no Cases row for the ledger's key: one live claim
/// per work, source and month, and every answer kept, as the database holds
/// them. A work is the key's selector, the Case's own id for the primary work.
/// </summary>
internal sealed class MemoryGuideValuationFetchLedger : IGuideValuationFetchLedger
{
    private static readonly Guid CurrentWork = new("c0c0c0c0-0000-0000-0000-000000000001");

    private readonly List<Row> rows = [];
    private readonly Lock gate = new();

    public Task<string?> TryClaimAsync(
        GuideValuationFetchKey key,
        ActionActor actor,
        DateTimeOffset nowUtc,
        DateTimeOffset claimExpiresAtUtc,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var live = rows.Find(row => !row.Answered && SameSlot(row.Key, key));
            if (live is not null)
            {
                if (live.Expires > nowUtc)
                {
                    return Task.FromResult<string?>(null);
                }

                rows.Remove(live);
            }

            if (GuideValuationFetchPolicy.Repeats(key, WorkOf(key.CaseId, key.Work), AnswersOf(key.CaseId, null)))
            {
                return Task.FromResult<string?>(null);
            }

            var token = Guid.NewGuid().ToString("N");
            rows.Add(new Row(key, token, false, claimExpiresAtUtc, null, null, null));
            return Task.FromResult<string?>(token);
        }
    }

    public Task MarkAnsweredAsync(
        GuideValuationFetchKey key,
        string claimToken,
        decimal retailValue,
        decimal tradeValue,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var index = rows.FindIndex(row => row.Key == key && row.Token == claimToken && !row.Answered);
            if (index >= 0)
            {
                rows[index] = rows[index] with
                {
                    Answered = true,
                    Retail = retailValue,
                    Trade = tradeValue,
                    AnsweredAt = nowUtc,
                };
            }
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(GuideValuationFetchKey key, string claimToken, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            rows.RemoveAll(row => row.Key == key && row.Token == claimToken && !row.Answered);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(
        Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<GuideValuationAnswer>>(
                [.. AnswersOf(caseId, WorkOf(caseId, work)).OrderBy(answer => answer.AnsweredAtUtc)]);
        }
    }

    private static bool SameSlot(GuideValuationFetchKey left, GuideValuationFetchKey right) =>
        left.CaseId == right.CaseId
        && left.Work == right.Work
        && left.Source == right.Source
        && left.GuideMonth == right.GuideMonth;

    private static Guid WorkOf(Guid caseId, CaseWorkSelector work) =>
        work == CaseWorkSelector.Primary ? caseId : CurrentWork;

    private List<GuideValuationAnswer> AnswersOf(Guid caseId, Guid? workId) =>
        [
            .. rows
                .Where(row => row.Answered && row.Key.CaseId == caseId
                    && (workId is null || WorkOf(caseId, row.Key.Work) == workId))
                .Select(row => new GuideValuationAnswer(
                    WorkOf(caseId, row.Key.Work),
                    row.Key.Source,
                    row.Key.GuideMonth,
                    row.Key.Registration,
                    row.Key.Mileage,
                    row.Key.MileageUnit,
                    row.Retail,
                    row.Trade,
                    row.AnsweredAt!.Value)),
        ];

    private sealed record Row(
        GuideValuationFetchKey Key,
        string Token,
        bool Answered,
        DateTimeOffset Expires,
        decimal? Retail,
        decimal? Trade,
        DateTimeOffset? AnsweredAt);
}
