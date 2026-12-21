using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Intake;

public sealed record IntakeRecordChat(IReadOnlyList<WhatsAppMessageRow> Messages, Guid? MergedIntoCaseId);

public interface IIntakeRecordCorrespondence
{
    Task<CaseCorrespondenceEmail?> ReadMailAsync(IntakeRecord record, CancellationToken cancellationToken);

    Task<IntakeRecordChat?> ReadChatAsync(
        IntakeRecord record, WhatsAppPage page, CancellationToken cancellationToken);
}

/// <summary>The page and the Inbox check the same retained original. Sent replies belong to the Case.</summary>
public sealed class GetIntakeRecordCorrespondence(IIntakeRecordCorrespondence store)
{
    public Task<CaseCorrespondenceEmail?> ReadMailAsync(
        ActionActor actor, IntakeRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return store.ReadMailAsync(record, cancellationToken);
    }

    public Task<IntakeRecordChat?> ReadChatAsync(
        ActionActor actor, IntakeRecord record, WhatsAppPage page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(page);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return store.ReadChatAsync(record, page.Normalized(), cancellationToken);
    }
}
