using System.Security.Cryptography;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// Takes one chunk from the reader: stores its directory, messages, receipts
/// and cached-file flags, records the reader's report as accepted, and
/// answers with what Pegasus wants next. A chunk sent twice stores once.
/// </summary>
public sealed class IngestWhatsAppBatch(
    IWhatsAppStore store,
    IWhatsAppBridgeStates bridgeStates,
    WhatsAppOwnNumbers ownNumbers,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppIngestAnswer> ExecuteAsync(
        string readerId,
        WhatsAppIngestBatch batch,
        CancellationToken cancellationToken)
    {
        var normalizedReaderId = WhatsAppReaderIds.Normalize(readerId);
        WhatsAppIngestPolicy.Validate(batch);
        if (batch.Health is null)
        {
            throw new ArgumentException("The batch needs the reader's health report.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var applied = await store.ApplyBatchAsync(normalizedReaderId, batch, ownNumbers, nowUtc, cancellationToken);
        await bridgeStates.RecordAsync(
            normalizedReaderId,
            batch.Health.ToReport(),
            batchAccepted: true,
            nowUtc,
            cancellationToken);
        var instructions = await store.GetInstructionsAsync(normalizedReaderId, cancellationToken);
        return new(
            applied.AcceptedMessages,
            applied.UpdatedMessages,
            instructions.RetentionDays,
            instructions.MediaEligibleChatJids,
            instructions.RequestedMedia);
    }
}

/// <summary>
/// Records the reader's idle report, so Service health stays current when no
/// batch is due, and answers with what Pegasus wants next.
/// </summary>
public sealed class RecordWhatsAppHeartbeat(
    IWhatsAppStore store,
    IWhatsAppBridgeStates bridgeStates,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppBridgeInstructions> ExecuteAsync(
        string readerId,
        WhatsAppHealthInput? health,
        CancellationToken cancellationToken)
    {
        var normalizedReaderId = WhatsAppReaderIds.Normalize(readerId);
        if (health is null)
        {
            throw new ArgumentException("The heartbeat needs the reader's health report.");
        }

        await bridgeStates.RecordAsync(
            normalizedReaderId,
            health.ToReport(),
            batchAccepted: false,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return await store.GetInstructionsAsync(normalizedReaderId, cancellationToken);
    }
}

public enum WhatsAppMediaOutcome
{
    Stored,
    UnknownMessage,
    NotWanted,
    UnsupportedType,
    HashMismatch
}

public sealed record WhatsAppMediaResult(WhatsAppMediaOutcome Outcome, string? StorageKey = null);

/// <summary>
/// Keeps one file the reader sends for a message: only a kind of file staff
/// can view, only for a chat whose files are wanted or a message that stands
/// linked to a Case, and only when its content is the content the reader named.
/// </summary>
public sealed class StageWhatsAppMedia(
    IWhatsAppStore store,
    IWhatsAppMediaStaging staging,
    TimeProvider timeProvider)
{
    public const long MaximumBytes = 25L * 1024 * 1024;

    /// <summary>The kinds of file Pegasus takes.</summary>
    public static IReadOnlyList<string> AllowedTypes { get; } =
        ["image/jpeg", "image/png", "image/webp", "application/pdf"];

    /// <summary>
    /// <paramref name="fileHash"/> is the file hash WhatsApp gave the message,
    /// base64 of the SHA-256; <paramref name="contentSha256"/> is the same
    /// digest in hex and may be missing.
    /// </summary>
    public async Task<WhatsAppMediaResult> ExecuteAsync(
        string readerId,
        string providerMessageId,
        string? contentType,
        string? fileHash,
        string? contentSha256,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var normalizedReaderId = WhatsAppReaderIds.Normalize(readerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);
        var type = TypeOf(contentType);
        if (!AllowedTypes.Contains(type, StringComparer.Ordinal))
        {
            return new(WhatsAppMediaOutcome.UnsupportedType);
        }

        var target = await store.FindMediaTargetAsync(providerMessageId, cancellationToken);
        if (target is null)
        {
            return new(WhatsAppMediaOutcome.UnknownMessage);
        }

        var digest = SHA256.HashData(content.Span);
        var hex = Convert.ToHexString(digest);
        var expected = Convert.ToBase64String(digest);
        var storageKey = WhatsAppMediaKeys.KeyOf(hex);
        var isFrozenRecovery = target.FrozenStagedBlobKey is not null
            && string.Equals(storageKey, target.FrozenStagedBlobKey, StringComparison.Ordinal)
            && string.Equals(expected, target.FrozenFileHash, StringComparison.Ordinal);
        var ordinaryEligible = target.ChatWantsMedia || target.LinkedToCase;
        var ordinaryHashMatches = target.FileHash is null
            || string.Equals(target.FileHash, expected, StringComparison.Ordinal);
        if (!ordinaryEligible && !isFrozenRecovery)
        {
            return new(target.FrozenStagedBlobKey is null
                ? WhatsAppMediaOutcome.NotWanted
                : WhatsAppMediaOutcome.HashMismatch);
        }

        if (content.IsEmpty
            || !string.Equals(fileHash, expected, StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(contentSha256)
                && !string.Equals(contentSha256, hex, StringComparison.OrdinalIgnoreCase))
            || (ordinaryEligible && !ordinaryHashMatches && !isFrozenRecovery)
            || (!ordinaryEligible && !isFrozenRecovery))
        {
            return new(WhatsAppMediaOutcome.HashMismatch);
        }

        await using var lease = await store.AcquireMediaLeaseAsync(storageKey, cancellationToken);
        var key = await staging.StoreAsync(hex, content, type, cancellationToken);
        var recorded = await store.RecordStagedMediaAsync(
            normalizedReaderId,
            providerMessageId,
            key,
            hex,
            content.Length,
            timeProvider.GetUtcNow(),
            cancellationToken,
            isFrozenRecovery ? target.FrozenStagedBlobKey : null,
            validateTargetAtPublication: true);
        if (recorded)
        {
            return new(WhatsAppMediaOutcome.Stored, key);
        }

        // The PUT lost its target after lookup. The lease still covers both
        // the reference check and deletion, so a concurrent publisher cannot
        // have this shared object removed underneath it.
        if (!await store.IsMediaReferencedAsync(key, cancellationToken))
        {
            await staging.DeleteAsync(key, cancellationToken);
        }

        return new(WhatsAppMediaOutcome.UnknownMessage);
    }

    /// <summary>The media type without its parameters, lower case.</summary>
    private static string TypeOf(string? contentType)
    {
        var type = (contentType ?? string.Empty).Split(';')[0].Trim();
        return type.ToLowerInvariant();
    }
}

public sealed record WhatsAppPurgeSummary(int DeletedMessages, int DeletedFiles);

/// <summary>
/// The hourly purge: deletes up to 500 messages older than the retention
/// days, or of a kind Pegasus does not keep, that no Case link and no Image
/// Intake item names, then the staged files no remaining message names.
/// </summary>
public sealed class PurgeExpiredWhatsAppData(
    IWhatsAppStore store,
    IWhatsAppMediaStaging staging,
    TimeProvider timeProvider)
{
    public const int BatchSize = 500;

    public async Task<WhatsAppPurgeSummary> ExecuteAsync(CancellationToken cancellationToken)
    {
        var days = await store.GetRetentionDaysAsync(cancellationToken);
        var cutoffUtc = timeProvider.GetUtcNow() - TimeSpan.FromDays(days);
        var purged = await store.PurgeExpiredAsync(cutoffUtc, BatchSize, cancellationToken);
        var deletedFiles = 0;
        foreach (var key in purged.UnreferencedMediaKeys)
        {
            await using var lease = await store.AcquireMediaLeaseAsync(key, cancellationToken);
            if (!await store.IsMediaReferencedAsync(key, cancellationToken))
            {
                await staging.DeleteAsync(key, cancellationToken);
                deletedFiles++;
            }
        }

        return new(purged.DeletedMessages, deletedFiles);
    }
}
