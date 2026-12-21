using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Triage;

/// <summary>
/// One offset page of the Triages in any of <paramref name="States"/>; every
/// state when <see langword="null"/>. <paramref name="TotalCount"/> is the
/// matching total the caller has already counted, so the page read does not
/// count again; it may be a row out if a Triage changed since.
/// </summary>
public sealed record ListTriageQuery(
    ActionActor Actor,
    IReadOnlyCollection<TriageState>? States,
    int TotalCount,
    int Page = 1,
    int PageSize = 25);

public sealed record TriageListPage(
    IReadOnlyList<TriageSummary> Items,
    int Page,
    int PageSize,
    int TotalCount)
{
    public int TotalPages => TotalCount == 0
        ? 1
        : (int)Math.Ceiling((double)TotalCount / PageSize);
}

public sealed record GetTriageQuery(Guid CaseId, ActionActor Actor);

/// <summary>
/// One keyset page of the Triage list. <paramref name="Cursor"/> is null for
/// the first page and is otherwise the opaque value the previous page
/// returned; it is bound to this actor, this filter and this order, so a
/// cursor from another query or another actor is refused rather than
/// silently answered from the wrong list.
/// </summary>
public sealed record ListTriagePageQuery(
    ActionActor Actor,
    TriageState? State,
    string? Cursor = null,
    int? Limit = null,
    string? Reference = null,
    bool ActiveOnly = false);

public interface IListTriage
{
    Task<TriageListPage> ExecuteAsync(
        ListTriageQuery query,
        CancellationToken cancellationToken = default);

    Task<int> CountAsync(
        ActionActor actor,
        IReadOnlyCollection<TriageState>? states,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Every Triage in any of <paramref name="states"/> (every state when
    /// <see langword="null"/>), in the list's order, read once rather than
    /// page by page.
    /// </summary>
    Task<IReadOnlyList<TriageSummary>> ListAllAsync(
        ActionActor actor,
        IReadOnlyCollection<TriageState>? states,
        CancellationToken cancellationToken = default);
}

public interface IGetTriage
{
    Task<TriageDetail?> ExecuteAsync(
        GetTriageQuery query,
        CancellationToken cancellationToken = default);
}

public sealed class ListTriage(ITriageQueries queries) : IListTriage
{
    private readonly ITriageQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    public async Task<TriageListPage> ExecuteAsync(
        ListTriageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.Page is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                "The requested page is outside the supported range.");
        }
        if (query.PageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                "The requested page size is outside the supported range.");
        }
        if (query.States?.Any(state => !Enum.IsDefined(state)) == true)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                "The Triage state is not recognized.");
        }

        var items = await queries.ListWindowAsync(
            query.States,
            (query.Page - 1) * query.PageSize,
            query.PageSize,
            cancellationToken);
        return new(items, query.Page, query.PageSize, query.TotalCount);
    }

    public Task<int> CountAsync(
        ActionActor actor,
        IReadOnlyCollection<TriageState>? states,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (states?.Any(state => !Enum.IsDefined(state)) == true)
        {
            throw new ArgumentOutOfRangeException(nameof(states));
        }

        return queries.CountAsync(states, cancellationToken);
    }

    public Task<IReadOnlyList<TriageSummary>> ListAllAsync(
        ActionActor actor,
        IReadOnlyCollection<TriageState>? states,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (states?.Any(state => !Enum.IsDefined(state)) == true)
        {
            throw new ArgumentOutOfRangeException(
                nameof(states),
                "The Triage state is not recognized.");
        }

        return queries.ListAsync(states, cancellationToken);
    }
}

/// <summary>
/// The Triage list as a keyset continuation. The opaque cursor is minted here,
/// over the shared <see cref="CursorPaging"/> contract: the store below deals
/// only in a decoded <see cref="TriageListPosition"/> and never sees a token.
/// It is separate from <see cref="IListTriage"/> because the offset list is still
/// what the queue tab reads; when that surface moves to continuation this class
/// replaces it rather than joining it.
/// </summary>
public sealed class ListTriagePage(ITriageQueries queries, ICursorProtector protector)
{
    private const string QueryName = "triage";
    private const string Order = "created_desc,case_desc";

    private readonly ITriageQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    private readonly ICursorProtector protector =
        protector ?? throw new ArgumentNullException(nameof(protector));

    public async Task<CursorPage<TriageSummary>> ExecuteAsync(
        ListTriagePageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.State is { } requested && !Enum.IsDefined(requested))
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                "The Triage state is not recognized.");
        }

        if (query.ActiveOnly && query.State is not null)
        {
            throw new ArgumentException("Give a Triage state or the active Triage Cases, not both.", nameof(query));
        }

        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var filter = query.ActiveOnly ? "active" : query.State?.ToString();
        // The scope binds the cursor to this actor, this filter and this order.
        // A cursor minted for another one fails to unprotect and is refused.
        var reference = string.IsNullOrWhiteSpace(query.Reference) ? null : query.Reference.Trim();
        // The reference is part of the filter, so a cursor minted without it is refused with it.
        var scope = CursorPaging.CreateScope(
            QueryName,
            query.Actor,
            reference is null ? filter : $"{filter}|{reference}",
            Order);
        TriageListPosition? after = null;
        if (!string.IsNullOrWhiteSpace(query.Cursor))
        {
            var (sortKey, id) = protector.Unprotect(query.Cursor, scope);
            after = new(CursorPaging.DecodeUtcTimestamp(sortKey), id);
        }

        IReadOnlyCollection<TriageState>? states = query.ActiveOnly
            ? TriageLifecycleRules.ActiveStates
            : query.State is { } one ? new[] { one } : null;
        var slice = await queries.ListPageAsync(
            states,
            reference,
            after,
            limit,
            cancellationToken);
        var next = slice.NextPosition is { } position
            ? protector.Protect(
                scope,
                CursorPaging.EncodeUtcTimestamp(position.CreatedAtUtc),
                position.CaseId)
            : null;
        return new(slice.Items, next);
    }
}

public sealed class GetTriage(
    ITriageQueries queries,
    ITriageResponseEvidenceCandidateQueries candidateQueries,
    ISentEvidencePollOutcomeQueries pollOutcomeQueries,
    IStaffAccountQueries staffAccountQueries) : IGetTriage
{
    private const int MaximumReplyChainIdentities = 100;
    private const int MaximumResponseEvidenceCandidates = 20;

    private readonly ITriageQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));
    private readonly ITriageResponseEvidenceCandidateQueries candidateQueries =
        candidateQueries ?? throw new ArgumentNullException(nameof(candidateQueries));
    private readonly ISentEvidencePollOutcomeQueries pollOutcomeQueries =
        pollOutcomeQueries ?? throw new ArgumentNullException(nameof(pollOutcomeQueries));
    private readonly IStaffAccountQueries staffAccountQueries =
        staffAccountQueries ?? throw new ArgumentNullException(nameof(staffAccountQueries));

    public async Task<TriageDetail?> ExecuteAsync(
        GetTriageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.CaseId == Guid.Empty)
        {
            throw new ArgumentException(
                "A Triage identifier is required.",
                nameof(query));
        }

        var detail = await queries.GetAsync(query.CaseId, cancellationToken);
        if (detail is null)
        {
            return null;
        }

        var staffIds = detail.History
            .Where(entry => entry.ActorKind == nameof(ActorKind.Staff)
                && Guid.TryParse(entry.Actor, out _))
            .Select(entry => Guid.Parse(entry.Actor));
        var staffNames = await ActorDisplayNames.ResolveStaffNamesAsync(
            staffAccountQueries,
            staffIds,
            cancellationToken);
        detail = detail with
        {
            History = detail.History
                .Select(entry => entry with
                {
                    ActorDisplayName = Enum.TryParse<ActorKind>(entry.ActorKind, out var actorKind)
                        ? ActorDisplayNames.Resolve(actorKind, entry.Actor, staffNames)
                        : ActorDisplayNames.UnknownStaff
                })
                .ToArray()
        };

        var sentEvidence = await candidateQueries.ListSentEvidenceReferencesAsync(
            query.CaseId,
            MaximumReplyChainIdentities,
            cancellationToken);
        if (sentEvidence.Count == 0)
        {
            return detail;
        }

        var replyChainIdentities = sentEvidence
            .Select(item => item.MessageIdentity)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var pollOutcomes = await pollOutcomeQueries.ListUnlinkedReplyCandidatesAsync(
            replyChainIdentities,
            MaximumResponseEvidenceCandidates,
            cancellationToken);
        var candidates = pollOutcomes
            .SelectMany(outcome => sentEvidence
                .Where(evidence => outcome.InReplyToIdentities.Contains(
                    evidence.MessageIdentity,
                    StringComparer.Ordinal))
                .Select(evidence => new TriageResponseEvidenceCandidate(
                    outcome.PollOutcomeId,
                    evidence.SentEvidenceId,
                    outcome.MailboxAddress,
                    outcome.SentFolderIdentity,
                    outcome.ImmutableItemIdentity,
                    outcome.InternetMessageIdentity,
                    outcome.ConversationIdentity,
                    outcome.ReplyChainIdentity,
                    outcome.SentAtUtc,
                    outcome.DiscoveredAtUtc)))
            .Take(MaximumResponseEvidenceCandidates)
            .ToArray();

        return detail with { ResponseEvidenceCandidates = candidates };
    }
}
