using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;

namespace Pegasus.Infrastructure.Persistence;

internal sealed record ScheduledRecipientEvidence(string Source, string Address);
internal sealed record ScheduledGeneratedArtifact(Guid GenerationId, Guid VersionId);
internal sealed record ScheduledBookingEvidence(string Rules, IReadOnlyList<ScheduledRecipientEvidence> Recipients,
    IReadOnlyList<ScheduledGeneratedArtifact> GeneratedArtifacts);

internal static class EfScheduledMailEvidence
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    internal static async Task<ScheduledBookingEvidence> CaptureAsync(PegasusDbContext db,
        ScheduledMail item, CancellationToken cancellationToken)
    {
        var work = CaseWorkSelector.Current;
        if (item.Mail.Purpose == StaffMailPurpose.CaseReport)
        {
            var kind = await db.Set<CaseReportGenerationEntity>().AsNoTracking()
                .Where(generation => generation.Id == item.Mail.ContextId)
                .Select(generation => generation.Work.Kind).SingleAsync(cancellationToken);
            if (kind == CaseWorkKinds.Primary) work = CaseWorkSelector.Primary;
        }
        var facts = await EfReportRecipientSuggestionQueries.GetAsync(db, item.CaseId, work, cancellationToken)
            ?? throw new InvalidOperationException("The Case was not found.");
        var suggestions = new List<ScheduledRecipientEvidence>();
        if (item.Mail.Purpose == StaffMailPurpose.CaseReport)
        {
            suggestions.AddRange(CaseReportDeliveryPolicy.AddressBook(facts)
                .Select(candidate => new ScheduledRecipientEvidence(candidate.Source, candidate.Address)));
            var plan = ReportDispatchPolicy.Plan(facts, DateTimeOffset.UnixEpoch);
            suggestions.AddRange(plan.To.Concat(plan.Cc)
                .Select(candidate => new ScheduledRecipientEvidence(candidate.Source, candidate.Address)));
        }
        else if (item.Mail.ComposeMode is StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll
            && item.Mail.OriginalMessage is { } original)
        {
            var message = await db.Set<RetainedMailboxMessageEntity>().AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == original.RetainedMessageId && row.MailboxId == original.ApprovedMailboxId, cancellationToken);
            if (message is not null)
            {
                var effective = await (from receipt in db.IntakeReceipts.AsNoTracking()
                    join route in db.IntakeMailRouteDecisions.AsNoTracking() on receipt.Id equals route.IntakeReceiptId
                    where receipt.ExternalReceiptToken == message.ExternalReceiptToken
                    select route.EffectiveSenderAddress).FirstOrDefaultAsync(cancellationToken);
                var ownAddress = await db.ApprovedMailboxes.Where(mailbox => mailbox.Id == item.Mail.ApprovedMailboxId)
                    .Select(mailbox => mailbox.Address).SingleOrDefaultAsync(cancellationToken);
                var summary = new RetainedMailSummary(message.Id, message.MailboxId ?? Guid.Empty, message.MailboxAddress,
                    message.SenderAddress, message.SenderDisplayName, effective, message.Subject, message.BodyExcerpt,
                    message.ReceivedAtUtc, message.IsRead, 0, null, null, null, null)
                {
                    RetainedAtUtc = message.RetainedAtUtc
                };
                var detail = new RetainedMailDetail(summary,
                    JsonSerializer.Deserialize<string[]>(message.ToAddressesJson, WebJson) ?? [],
                    JsonSerializer.Deserialize<string[]>(message.CcAddressesJson, WebJson) ?? [],
                    message.ReplyToAddressesJson is null ? null : JsonSerializer.Deserialize<string[]>(message.ReplyToAddressesJson, WebJson),
                    message.BodyPlainText, [], [], EfRetainedMailboxMessageStore.ParseFolderScope(message.FolderScope), null, null,
                    message.ImmutableMessageId, message.InternetMessageIdentity, message.ConversationIdentity);
                var reply = item.Mail.ComposeMode == StaffMailComposeMode.Reply
                    ? StaffMailReplyRecipients.Reply(detail) : StaffMailReplyRecipients.ReplyAll(detail, ownAddress);
                suggestions.AddRange(reply.To.Select(recipient => new ScheduledRecipientEvidence("reply-to", recipient.Address)));
                suggestions.AddRange(reply.Cc.Select(recipient => new ScheduledRecipientEvidence("reply-cc", recipient.Address)));
            }
        }
        var selected = item.Mail.To.Concat(item.Mail.Cc).Select(recipient => recipient.Address.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = suggestions.Where(candidate => selected.Contains(candidate.Address.Trim()))
            .Select(candidate => new ScheduledRecipientEvidence(candidate.Source, candidate.Address.Trim().ToUpperInvariant()))
            .Distinct().OrderBy(candidate => candidate.Source, StringComparer.Ordinal).ThenBy(candidate => candidate.Address, StringComparer.Ordinal).ToArray();
        var generationIds = new[] { item.Report?.GenerationId, item.Second?.GenerationId }.OfType<Guid>().ToArray();
        var versionIds = item.Mail.Attachments.Where(attachment => attachment.VersionId.HasValue)
            .Select(attachment => attachment.VersionId!.Value).ToArray();
        var generated = await db.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
            .Where(artifact => generationIds.Contains(artifact.GenerationId) && artifact.VersionId != null
                && versionIds.Contains(artifact.VersionId.Value))
            .Select(artifact => new ScheduledGeneratedArtifact(artifact.GenerationId, artifact.VersionId!.Value))
            .ToArrayAsync(cancellationToken);
        return new(facts.Rules.Canonical(), matched, generated);
    }
}
