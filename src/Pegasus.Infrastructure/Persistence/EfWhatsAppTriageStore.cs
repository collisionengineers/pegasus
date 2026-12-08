using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The decision a WhatsApp message carries when staff or the Automation mark it
/// as needing no Case. Only an undecided message with no standing link is
/// changed, so a decision made by anyone is never overwritten.
/// </summary>
internal sealed class EfWhatsAppTriageStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppTriageStore
{
    private const string Undecided = EfWhatsAppStore.UndecidedDisposition;
    private const string MessageAggregate = "whatsapp_message";
    private const string PolicyVersion = "whatsapp-triage/v1";

    public Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkAsync(
        WhatsAppMarkNoCase request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => MarkOnceAsync(request, nowUtc, token),
            cancellationToken);

    internal static string CodeOf(WhatsAppTriageDecision decision) => decision.ToString();

    private async Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkOnceAsync(
        WhatsAppMarkNoCase request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var ids = request.MessageIds.ToArray();
        // The rows are held from here, as a link holds them, so a link and a
        // mark on one message stand in order.
        var messages = await WhatsAppMessageEligibility.LockAsync(context, ids, track: true, cancellationToken);
        var linked = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AsNoTracking()
                .Where(link => ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null)
                .Select(link => link.MessageId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        HashSet<Guid> shownChats = [];
        HashSet<Guid> everLinked = [];
        if (request.EligibleOnly)
        {
            shownChats = await WhatsAppMessageEligibility.ShownChatIdsAsync(
                context, messages.Values.Select(message => message.ChatId), cancellationToken);
            everLinked = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                    .AsNoTracking()
                    .Where(link => ids.Contains(link.MessageId))
                    .Select(link => link.MessageId)
                    .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var decision = CodeOf(request.Decision);
        var outcomes = new List<WhatsAppMarkedMessage>(ids.Length);
        foreach (var id in ids)
        {
            if (!messages.TryGetValue(id, out var message))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.NotFound));
            }
            else if (!request.EligibleOnly && message.RevokedAtUtc is not null)
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.Revoked));
            }
            else if (string.Equals(message.TriageDisposition, decision, StringComparison.Ordinal))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.AlreadyMarked));
            }
            else if (!string.Equals(message.TriageDisposition, Undecided, StringComparison.Ordinal))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.AlreadyDecided));
            }
            else if (linked.Contains(id))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.StandsLinked));
            }
            else if (request.EligibleOnly && everLinked.Contains(id))
            {
                // A link staff ended stays as a row: the message is theirs to decide.
                outcomes.Add(new(id, WhatsAppMarkOutcome.WasUnlinked));
            }
            else if (request.EligibleOnly
                && WhatsAppMessageEligibility.OutcomeOf(message, shownChats.Contains(message.ChatId), request.ExpectedVersions!.GetValueOrDefault(id)) is { } refused)
            {
                outcomes.Add(new(id, WhatsAppMessageEligibility.MarkOutcomeOf(refused)));
            }
            else if (request.EligibleOnly
                && !await WhatsAppMessageEligibility.RuleFinishedAsync(context, message, cancellationToken))
            {
                // A photograph whose burst is still settling, or whose intake record may still merge, is the rule's.
                outcomes.Add(new(id, WhatsAppMarkOutcome.BurstPending));
            }
            else if (request.EligibleOnly
                && await WhatsAppMessageEligibility.RuleTargetAsync(context, id, cancellationToken) is not null)
            {
                // The automatic association is about to link it: the rule's link stands.
                outcomes.Add(new(id, WhatsAppMarkOutcome.RulePointsElsewhere));
            }
            else
            {
                message.TriageDisposition = decision;
                message.TriageDecidedByActor = request.Actor.SubjectId;
                message.TriageDecidedAtUtc = nowUtc;
                message.UpdatedAtUtc = nowUtc;
                message.Version++;
                EfOrganizationAdministration.AddHistory(
                    context,
                    MessageAggregate,
                    id,
                    "whatsapp_message_marked",
                    request.Actor,
                    request.OperationKey,
                    nowUtc,
                    request.Reason,
                    new Decision(Undecided),
                    new Decision(decision),
                    PolicyVersion);
                outcomes.Add(new(id, WhatsAppMarkOutcome.Marked));
            }
        }

        if (!request.EligibleOnly && outcomes.All(item => item.Outcome == WhatsAppMarkOutcome.Revoked))
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.ActionNotApplicable);
        }

        if (outcomes.Any(item => item.Outcome == WhatsAppMarkOutcome.Marked))
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return outcomes;
    }

    private sealed record Decision(string TriageDisposition);
}
