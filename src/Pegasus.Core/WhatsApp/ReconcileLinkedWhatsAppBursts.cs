using Pegasus.Core.Custody;
using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>The sweep's candidate is a hint. The write proves the frozen members' links again.</summary>
public sealed record LinkedWhatsAppBurst(
    Guid FirstMessageId, Guid GroupId, Guid CaseId, Guid? ImageIntakeId, long RecordVersion);

public interface ILinkedWhatsAppBurstStore
{
    Task<IReadOnlyList<LinkedWhatsAppBurst>> ListLinkedBurstsAsync(int maximumItems, CancellationToken cancellationToken);

    /// <summary>Links the receipts held by the record. Returns any committed fold ready to dispatch.</summary>
    Task<Guid?> LinkBurstAsync(LinkedWhatsAppBurst burst, CancellationToken cancellationToken);
}

/// <summary>
/// Every writer leaves standing links. Revisit them independently of plate pairing and
/// the link request, including links made before this pass existed.
/// </summary>
public sealed class ReconcileLinkedWhatsAppBursts(
    ILinkedWhatsAppBurstStore store, ICommittedExternalWorkPublisher publisher)
{
    /// <summary>A refused or interrupted attempt gives other records their turn.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);

    public async Task<int> ExecuteAsync(
        int maximumItems, Action<Guid, Exception> onFailure, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        ArgumentNullException.ThrowIfNull(onFailure);
        var linked = 0;
        foreach (var burst in await store.ListLinkedBurstsAsync(maximumItems, cancellationToken))
        {
            try
            {
                var work = await store.LinkBurstAsync(burst, cancellationToken);
                linked++;
                if (work is { } id)
                {
                    await publisher.PublishAsync(id, cancellationToken);
                }
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                onFailure(burst.GroupId, exception);
            }
        }

        return linked;
    }
}
