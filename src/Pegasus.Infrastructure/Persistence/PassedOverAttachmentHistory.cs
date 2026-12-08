using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Names a receipt's passed-over files on the history of the Case its files
/// were filed on: one line for each, in the words the reader recorded, and
/// once for a receipt on a Case however many ways its filing is replayed. The
/// lines are system work, so a member of staff editing the Case keeps their
/// lease. A Triage Case has no Case history and names nothing here.
/// </summary>
internal static class PassedOverAttachmentHistory
{
    private const string PolicyVersion = "passed-over-attachment-v1";

    public static async Task RecordAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid receiptId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(workflow);
        var prefix = OperationKeyPrefix(workflow.CaseId, receiptId);
        var alreadyNamed = await context.CaseWorkflowEvents.AsNoTracking()
            .AnyAsync(item => item.CaseId == workflow.CaseId
                && item.EventType == PassedOverAttachments.HistoryEventType
                && item.OperationKey.StartsWith(prefix), cancellationToken);
        if (alreadyNamed)
        {
            return;
        }

        var evidenceJson = await context.IntakeReceipts.AsNoTracking()
            .Where(receipt => receipt.Id == receiptId)
            .Select(receipt => receipt.EvidenceJson)
            .SingleOrDefaultAsync(cancellationToken);
        if (evidenceJson is null)
        {
            return;
        }

        IntakeEvidence[] evidence;
        try
        {
            evidence = EfIntakeReceiptStore.DeserializeEvidence(evidenceJson);
        }
        catch (JsonException)
        {
            // A receipt whose evidence cannot be read names nothing, as the
            // Inbox still shows its file name and decision.
            return;
        }

        var lines = PassedOverAttachments.Lines(evidence);
        for (var index = 0; index < lines.Count; index++)
        {
            // Each line is its own step of the Case's version: the history's
            // version index admits one row of a kind per version.
            var beforeVersion = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            var operationKey = prefix + (index + 1).ToString(CultureInfo.InvariantCulture);
            CaseMutationHistory.Add(
                context,
                workflow,
                ActionActor.SystemWorker("intake-processing"),
                operationKey,
                lines[index],
                PassedOverAttachments.HistoryEventType,
                CaseOperationReplay.Hash(operationKey),
                beforeVersion,
                workflow.Version,
                "{}",
                "{}",
                PolicyVersion,
                now);
        }
    }

    /// <summary>
    /// The key every line of one receipt on one Case begins with: the Case,
    /// the receipt, and then the line's own number.
    /// </summary>
    private static string OperationKeyPrefix(Guid caseId, Guid receiptId) =>
        $"not-kept:{caseId:N}:{receiptId}:";
}
