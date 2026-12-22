using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Case a receipt stands linked to. <see cref="IsTriage"/> is read from
/// the Case's own type, so a link to a Triage Case says so whichever route
/// made it.
/// </summary>
internal sealed record CurrentIntakeAssociation(Guid CaseId, string Reference, bool IsTriage);

/// <summary>
/// A receipt's association as it stands now and, just as importantly,
/// whether one once stood and was deliberately taken away. A reversed
/// association is not the same as never having had one: the automatic
/// allocation attempt still names the case it created, so without this
/// distinction an unlinked message goes on reporting the very link the
/// operator just removed.
/// </summary>
internal sealed record IntakeAssociations(
    IReadOnlyDictionary<Guid, CurrentIntakeAssociation> Current,
    IReadOnlySet<Guid> ReversedReceiptIds)
{
    /// <summary>
    /// Whether the automatic allocation's own record of the case it created
    /// may still stand in for a missing association. It may not once that
    /// association has been reversed: the reversal is the operator saying
    /// this message is not that case's.
    /// </summary>
    public bool AllocationMayStandIn(Guid receiptId) =>
        !ReversedReceiptIds.Contains(receiptId);
}

internal static class CurrentIntakeAssociations
{
    /// <summary>
    /// The mailbox receipts of one exact mailbox conversation, the thread
    /// whose associations the mail association evidence and the Triage thread
    /// test read, as a query either can compose into its own statement.
    /// </summary>
    internal static IQueryable<IntakeReceiptEntity> ThreadReceipts(
        PegasusDbContext context,
        Guid? mailboxId,
        string conversationIdentity) =>
        context.IntakeReceipts.Where(receipt => receipt.SourceChannel == "mailbox"
            && context.RetainedMailboxMessages.Any(message => message.MailboxId == mailboxId
                && message.ConversationIdentity == conversationIdentity
                && message.ExternalReceiptToken == receipt.ExternalReceiptToken));

    /// <summary>
    /// The mailbox receipts of the other copies of the receipt's e-mail: every
    /// other Inbox message, in any mailbox, with a Message-ID the receipt's
    /// message is named by (<see cref="RetainedMailReplyTarget"/>: its own,
    /// and the forwarded message's for a staff forward with a proven original
    /// sender). Its own Message-ID is also read from the receipt token
    /// (<see cref="PollApprovedInbox.CopyTokens"/>), which holds before either
    /// message row is kept. Never the receipt itself; empty when it is not
    /// mailbox mail.
    /// </summary>
    internal static async Task<Guid[]> CopyReceiptIdsAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var mailbox = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox);
        var message = await (
                from receipt in context.IntakeReceipts.AsNoTracking()
                where receipt.Id == receiptId && receipt.SourceChannel == mailbox
                from retained in context.RetainedMailboxMessages
                    .Where(item => item.ExternalReceiptToken == receipt.ExternalReceiptToken)
                    .DefaultIfEmpty()
                select new
                {
                    receipt.ExternalReceiptToken,
                    retained!.CanonicalInternetMessageIdentity,
                    retained!.InReplyToIdentitiesJson,
                    retained!.SenderAddress,
                    EffectiveSenderAddress = receipt.MailRouteDecision == null
                        ? null
                        : receipt.MailRouteDecision.EffectiveSenderAddress
                })
            .FirstOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return [];
        }

        var tokens = PollApprovedInbox.CopyTokens(
                message.ExternalReceiptToken,
                await context.ApprovedMailboxes
                    .AsNoTracking()
                    .Select(item => item.Id)
                    .ToListAsync(cancellationToken))
            .ToList();
        var identities = RetainedMailReplyTarget.For(
            message.CanonicalInternetMessageIdentity,
            EfIntakeMutationStore.DeserializeReplyIdentities(message.InReplyToIdentitiesJson),
            message.SenderAddress,
            message.EffectiveSenderAddress,
            []).MessageIdentities;
        if (identities.Count > 0)
        {
            var lookup = EfIntakeMutationStore.ReplyIdentityLookup(identities);
            var inbox = EfRetainedMailboxMessageStore.ToCode(MailFolderScope.Inbox);
            tokens.AddRange(await context.RetainedMailboxMessages
                .AsNoTracking()
                .Where(item => item.FolderScope == inbox
                    && item.CanonicalInternetMessageIdentity != null
                    && lookup.Contains(item.CanonicalInternetMessageIdentity)
                    && item.ExternalReceiptToken != message.ExternalReceiptToken)
                .Select(item => item.ExternalReceiptToken)
                .ToListAsync(cancellationToken));
        }

        return tokens.Count == 0
            ? []
            : await context.IntakeReceipts
                .AsNoTracking()
                .Where(item => item.SourceChannel == mailbox
                    && item.Id != receiptId
                    && tokens.Contains(item.ExternalReceiptToken))
                .Select(item => item.Id)
                .ToArrayAsync(cancellationToken);
    }

    /// <summary>
    /// Where the other copies of the receipt's e-mail are placed, and whether
    /// one of them opened a Triage. Each copy is placed once: on the Case it
    /// stands linked to, else on the Triage Case it opened, so one copy that
    /// joined a Case and also opened its Triage places the e-mail on the Case.
    /// A copy only linked to an older Triage has opened none. Nothing for a
    /// receipt that has itself opened a Triage, so processing the first copy
    /// again is unchanged.
    /// </summary>
    internal static async Task<(Guid[] HeldCaseIds, bool TriageOpened)> CopyPlacesAsync(
        PegasusDbContext context,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var copies = await CopyReceiptIdsAsync(context, receiptId, cancellationToken);
        if (copies.Length == 0
            || await context.Triage.AsNoTracking()
                .AnyAsync(item => item.OriginReceiptId == receiptId, cancellationToken))
        {
            return ([], false);
        }

        var opened = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => copies.Contains(item.Id))
            .Select(item => new
            {
                item.Id,
                TriageCaseId = context.Triage
                    .Where(triage => triage.OriginReceiptId == item.Id)
                    .Select(triage => (Guid?)triage.CaseId)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var current = (await ReadAsync(context, copies, cancellationToken)).Current;
        var held = opened
            .Select(copy => current.TryGetValue(copy.Id, out var link) ? link.CaseId : copy.TriageCaseId)
            .OfType<Guid>()
            .Distinct()
            .Order()
            .ToArray();
        return (held, opened.Any(copy => copy.TriageCaseId is not null));
    }

    /// <summary>
    /// The receipts that stand linked to no Case, read in the order the
    /// summaries read the Case in (<c>EfRetainedMailboxMessageStore.MapSummariesAsync</c>): an active
    /// association; else an accepted link when no association row exists; else
    /// the Case the latest allocation created, unless an association was
    /// reversed; else the Triage the receipt opened. A query to compose into
    /// one statement.
    /// </summary>
    internal static IQueryable<IntakeReceiptEntity> ReceiptsHoldingNoCase(PegasusDbContext context) =>
        context.IntakeReceipts.FromSqlRaw(ReceiptsHoldingNoCaseSql(hashJoins: false));

    /// <summary>
    /// The one definition of a Principal's receipts: routed to it, or standing
    /// with one of its Cases (active manual association, accepted link with no
    /// manual row, latest allocation attempt with no reversed manual row, or
    /// Triage origin).
    /// </summary>
    internal static string PrincipalReceiptIdsSql(string principalParameter, bool hashJoins)
    {
        var inner = hashJoins ? "INNER HASH JOIN" : "INNER JOIN";
        var left = hashJoins ? "LEFT OUTER HASH JOIN" : "LEFT OUTER JOIN";
        return $"""
            SELECT [rd].[IntakeReceiptId]
            FROM [dbo].[IntakeMailRouteDecisions] AS [rd]
            WHERE [rd].[PrincipalCode] = {principalParameter}
            UNION
            SELECT [ma].[IntakeReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} [dbo].[IntakeManualAssociations] AS [ma] ON [ma].[CaseId] = [c].[Id]
            WHERE [p].[Code] = {principalParameter} AND [ma].[IsActive] = 1
            UNION
            SELECT [cil].[IntakeReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} [dbo].[CaseIntakeLinks] AS [cil] ON [cil].[CaseId] = [c].[Id]
            {left} [dbo].[IntakeManualAssociations] AS [ma] ON [ma].[IntakeReceiptId] = [cil].[IntakeReceiptId]
            WHERE [p].[Code] = {principalParameter} AND [ma].[IntakeReceiptId] IS NULL
            UNION
            SELECT [la].[IntakeReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} (
                SELECT [IntakeReceiptId], [CaseId]
                FROM (
                    SELECT [IntakeReceiptId], [CaseId],
                        ROW_NUMBER() OVER (PARTITION BY [IntakeReceiptId] ORDER BY [AttemptNumber] DESC) AS [rn]
                    FROM [dbo].[IntakeAllocationAttempts]
                ) AS [aa]
                WHERE [aa].[rn] = 1
            ) AS [la] ON [la].[CaseId] = [c].[Id]
            {left} [dbo].[IntakeManualAssociations] AS [ma]
                ON [ma].[IntakeReceiptId] = [la].[IntakeReceiptId] AND [ma].[IsActive] = 0
            WHERE [p].[Code] = {principalParameter} AND [ma].[IntakeReceiptId] IS NULL
            UNION
            SELECT [t].[OriginReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} [dbo].[Triage] AS [t] ON [t].[CaseId] = [c].[Id]
            WHERE [p].[Code] = {principalParameter}
            """;
    }

    /// <summary>The same composable receipt set used by the Inbox and other consumers.</summary>
    internal static string ReceiptsHoldingNoCaseSql(bool hashJoins)
    {
        // Inbox hash joins prevent its measured stale nested-loop scans (2.2-3.1 s / 457k reads).
        var left = hashJoins ? "LEFT OUTER HASH JOIN" : "LEFT OUTER JOIN";
        return $"""
            SELECT [r].*
            FROM [dbo].[IntakeReceipts] AS [r]
            {left} [dbo].[IntakeManualAssociations] AS [ma]
                ON [ma].[IntakeReceiptId] = [r].[Id]
            {left} [dbo].[CaseIntakeLinks] AS [cil]
                ON [cil].[IntakeReceiptId] = [r].[Id]
            {left} (
                SELECT [IntakeReceiptId], [CaseId]
                FROM (
                    SELECT [IntakeReceiptId], [CaseId],
                        ROW_NUMBER() OVER (PARTITION BY [IntakeReceiptId] ORDER BY [AttemptNumber] DESC) AS [rn]
                    FROM [dbo].[IntakeAllocationAttempts]
                ) AS [aa]
                WHERE [aa].[rn] = 1
            ) AS [la] ON [la].[IntakeReceiptId] = [r].[Id]
            {left} [dbo].[Triage] AS [t] ON [t].[OriginReceiptId] = [r].[Id]
            WHERE ([ma].[IntakeReceiptId] IS NULL OR [ma].[IsActive] = 0)
                AND ([ma].[IntakeReceiptId] IS NOT NULL OR [cil].[IntakeReceiptId] IS NULL)
                AND (([ma].[IntakeReceiptId] IS NOT NULL AND [ma].[IsActive] = 0) OR [la].[CaseId] IS NULL)
                AND [t].[OriginReceiptId] IS NULL
            """;
    }

    /// <summary>
    /// The receipts that stand linked to a Case now, read as
    /// <see cref="ReadAsync"/> reads them: an active association row, else an
    /// accepted link where no association row exists. A query to compose
    /// into one statement where only whether a link stands matters.
    /// </summary>
    internal static IQueryable<Guid> LinkedReceiptIds(PegasusDbContext context) =>
        context.IntakeReceipts
            .Where(receipt => context.IntakeManualAssociations.Any(item =>
                    item.IntakeReceiptId == receipt.Id && item.IsActive)
                || (!context.IntakeManualAssociations.Any(item => item.IntakeReceiptId == receipt.Id)
                    && context.CaseIntakeLinks.Any(item => item.IntakeReceiptId == receipt.Id)))
            .Select(receipt => receipt.Id);

    /// <summary>
    /// The receipts that stand linked to one Case now, by the rule
    /// <see cref="LinkedReceiptIds"/> reads: an active association row to that
    /// Case, else an accepted link to it where no association row exists. A
    /// query to compose into one statement.
    /// </summary>
    internal static IQueryable<Guid> ReceiptIdsLinkedTo(PegasusDbContext context, Guid caseId) =>
        LinksTo(context, context.Cases.Where(item => item.Id == caseId).Select(item => item.Id))
            .Select(link => link.IntakeReceiptId);

    internal sealed class ReceiptLink
    {
        public Guid CaseId { get; init; }
        public Guid IntakeReceiptId { get; init; }
    }

    // Start at each CaseId index. A manual row, even one staff reversed,
    // excludes the accepted link for that receipt, so the sets are disjoint.
    internal static IQueryable<ReceiptLink> LinksTo(PegasusDbContext context, IQueryable<Guid> caseIds) =>
        context.IntakeManualAssociations
            .Where(link => link.IsActive && caseIds.Contains(link.CaseId))
            .Select(link => new ReceiptLink { CaseId = link.CaseId, IntakeReceiptId = link.IntakeReceiptId })
            .Concat(context.CaseIntakeLinks.Where(link => caseIds.Contains(link.CaseId)
                    && !context.IntakeManualAssociations.Any(row => row.IntakeReceiptId == link.IntakeReceiptId))
                .Select(link => new ReceiptLink { CaseId = link.CaseId, IntakeReceiptId = link.IntakeReceiptId }));

    /// <summary>
    /// The Cases the given receipts hold, as the mail association evidence
    /// reads a thread or the messages a reply answers: the Case each receipt
    /// stands linked to now, and the Triage Case each one opened. A Triage's
    /// origin message is linked by the Triage itself, not by an association
    /// row, so both are read; a reply links to the Triage as a reply links to
    /// a Case.
    /// </summary>
    internal static async Task<Guid[]> HeldCaseIdsAsync(
        PegasusDbContext context,
        IQueryable<IntakeReceiptEntity> receipts,
        CancellationToken cancellationToken)
    {
        var held = await receipts
            .AsNoTracking()
            .Select(receipt => new
            {
                receipt.Id,
                OpenedTriageCaseId = context.Triage
                    .Where(triage => triage.OriginReceiptId == receipt.Id)
                    .Select(triage => (Guid?)triage.CaseId)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var current = await ReadAsync(
            context,
            held.Select(item => item.Id).ToArray(),
            cancellationToken);
        return current.Current.Values
            .Select(item => item.CaseId)
            .Concat(held
                .Where(item => item.OpenedTriageCaseId is not null)
                .Select(item => item.OpenedTriageCaseId!.Value))
            .Distinct()
            .Order()
            .ToArray();
    }

    internal static async Task<IntakeAssociations> ReadAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> receiptIds,
        CancellationToken cancellationToken)
    {
        if (receiptIds.Count == 0)
        {
            return new(new Dictionary<Guid, CurrentIntakeAssociation>(), new HashSet<Guid>());
        }

        var ids = receiptIds.Distinct().ToArray();
        var manual = await context.IntakeManualAssociations
            .AsNoTracking()
            .Where(item => ids.Contains(item.IntakeReceiptId))
            .Select(item => new
            {
                item.IntakeReceiptId,
                item.IsActive,
                item.CaseId,
                item.Case.Reference,
                IsTriage = item.Case.Type == CaseTypeCodes.Triage
            })
            .ToListAsync(cancellationToken);
        var manualReceiptIds = manual.Select(item => item.IntakeReceiptId).ToHashSet();
        var current = manual
            .Where(item => item.IsActive)
            .ToDictionary(
                item => item.IntakeReceiptId,
                item => new CurrentIntakeAssociation(item.CaseId, item.Reference, item.IsTriage));

        var accepted = await context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => ids.Contains(item.IntakeReceiptId)
                && !manualReceiptIds.Contains(item.IntakeReceiptId))
            .Select(item => new
            {
                item.IntakeReceiptId,
                item.CaseId,
                item.Case.Reference,
                IsTriage = item.Case.Type == CaseTypeCodes.Triage
            })
            .ToListAsync(cancellationToken);
        foreach (var item in accepted)
        {
            current[item.IntakeReceiptId] = new(item.CaseId, item.Reference, item.IsTriage);
        }

        var reversed = manual
            .Where(item => !item.IsActive)
            .Select(item => item.IntakeReceiptId)
            .Where(receiptId => !current.ContainsKey(receiptId))
            .ToHashSet();
        return new(current, reversed);
    }
}
