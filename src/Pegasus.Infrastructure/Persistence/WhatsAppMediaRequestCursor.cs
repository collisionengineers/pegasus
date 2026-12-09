using System.Collections.Concurrent;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

internal sealed record WhatsAppLinkedMediaPosition(DateTimeOffset TimestampUtc, Guid MessageId);

internal sealed record WhatsAppRecoveryMediaPosition(Guid FirstMessageId, int MemberOrdinal, bool AtEndOfGroup);

/// <summary>Per-reader Web paging positions for WhatsApp media instructions.</summary>
internal sealed class WhatsAppMediaRequestCursor
{
    private readonly ConcurrentDictionary<string, ReaderPosition> readers = new(StringComparer.Ordinal);

    public async ValueTask<Lease> AcquireAsync(string readerId, CancellationToken cancellationToken)
    {
        var normalizedReaderId = WhatsAppReaderIds.Normalize(readerId);
        var position = readers.GetOrAdd(normalizedReaderId, static _ => new ReaderPosition());
        await position.Gate.WaitAsync(cancellationToken);
        return new Lease(position);
    }

    internal sealed class ReaderPosition
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public WhatsAppLinkedMediaPosition? LinkedAfter { get; set; }
        public WhatsAppRecoveryMediaPosition? RecoveryAfter { get; set; }
    }

    internal sealed class Lease : IAsyncDisposable
    {
        private readonly ReaderPosition position;
        private ReaderPosition? held;

        internal Lease(ReaderPosition position)
        {
            this.position = position;
            held = position;
        }

        public WhatsAppLinkedMediaPosition? LinkedAfter
        {
            get => position.LinkedAfter;
            set => position.LinkedAfter = value;
        }

        public WhatsAppRecoveryMediaPosition? RecoveryAfter
        {
            get => position.RecoveryAfter;
            set => position.RecoveryAfter = value;
        }

        public ValueTask DisposeAsync()
        {
            var release = Interlocked.Exchange(ref held, null);
            if (release is not null)
            {
                release.Gate.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
