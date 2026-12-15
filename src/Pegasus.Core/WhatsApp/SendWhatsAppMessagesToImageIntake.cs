using System.Globalization;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>What sending one chosen message to Image Intake did.</summary>
public enum WhatsAppSendOutcome
{
    /// <summary>The picture is claimed into a set that the Worker files.</summary>
    Sent,

    /// <summary>The message was sent by Collision Engineers.</summary>
    FromCollisionEngineers,

    /// <summary>The message is not a JPEG or PNG picture.</summary>
    NotAPicture,

    /// <summary>The message was deleted by its sender.</summary>
    Revoked,

    /// <summary>The picture is already in a set or an Image Intake receipt, so it is never filed twice.</summary>
    AlreadyInImageIntake,

    /// <summary>The message stands linked to a Case, so File to Case is its route.</summary>
    StandsLinked,

    /// <summary>Pegasus does not hold the file and the office PC has none to give.</summary>
    FileNotAvailable,

    /// <summary>The message is not one of the chat.</summary>
    NotFound
}

/// <summary>One message's outcome, and for a sent one the set (counted from 1) it went into.</summary>
public sealed record WhatsAppSentMessage(Guid MessageId, WhatsAppSendOutcome Outcome, int? Set = null);

/// <summary>Staff send the selected pictures of one chat to Image Intake.</summary>
public sealed record WhatsAppSendToImageIntake(
    ActionActor Actor,
    Guid ChatId,
    IReadOnlyList<Guid> MessageIds,
    string OperationKey);

/// <summary>What the policy reads of one message.</summary>
public sealed record WhatsAppChosenMessage(
    Guid Id,
    DateTimeOffset TimestampUtc,
    bool FromMe,
    bool IsCollisionEngineersSender,
    bool Revoked,
    string? MediaBurstKey,
    Guid? IntakeReceiptId,
    bool StandsLinked,
    string? MimeType,
    string MessageType,
    string? StagedBlobKey,
    string? FileHash,
    bool IsMediaLocallyCachedOnHost,
    long? FileSize);

/// <summary>
/// The durable claim of a staff-chosen set. It writes the same claim a
/// settled burst does (<see cref="IWhatsAppBurstStore.ClaimAsync"/>) with no
/// declared Case, so the Worker's minute step submits it and a retry or a
/// second click never files a message twice.
/// </summary>
public interface IWhatsAppChosenBurstStore
{
    /// <summary>
    /// Under the messages' own locks, classifies each with
    /// <see cref="WhatsAppChosenImages.Classify"/>, claims the pictures it
    /// sends as <see cref="WhatsAppChosenImages.Sets"/> (one set unless the
    /// files' sizes pass what a submission may hold), writes one history entry
    /// for each message sent naming the actor, and reports every message in
    /// the order given.
    /// </summary>
    Task<IReadOnlyList<WhatsAppSentMessage>> ClaimChosenAsync(
        ActionActor actor,
        string operationKey,
        Guid chatId,
        IReadOnlyList<Guid> messageIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// Which chosen pictures go to Image Intake, and how they are cut into sets.
/// The set is identified as any other burst is (<see cref="WhatsAppBurstIntake.WaitingReason"/>).
/// </summary>
public static class WhatsAppChosenImages
{
    /// <summary>
    /// The outcome for a message that is not sent, or null for a picture that
    /// is. A picture whose file Pegasus does not hold is sent when the office
    /// PC has it cached: the claim names the file and the reader is asked for it.
    /// </summary>
    public static WhatsAppSendOutcome? Classify(WhatsAppChosenMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Revoked)
        {
            return WhatsAppSendOutcome.Revoked;
        }

        if (message.FromMe || message.IsCollisionEngineersSender)
        {
            return WhatsAppSendOutcome.FromCollisionEngineers;
        }

        var jpegOrPng = string.Equals(message.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.MimeType, "image/png", StringComparison.OrdinalIgnoreCase);
        if (!jpegOrPng || string.Equals(message.MessageType, "sticker", StringComparison.OrdinalIgnoreCase))
        {
            return WhatsAppSendOutcome.NotAPicture;
        }

        // A picture the automatic route left alone because Pegasus already holds
        // it can still be sent by hand: only the automatic route is stopped.
        if ((message.MediaBurstKey is not null
                && !string.Equals(message.MediaBurstKey, WhatsAppBurstIntake.AlreadyHeldKey, StringComparison.Ordinal))
            || message.IntakeReceiptId is not null)
        {
            return WhatsAppSendOutcome.AlreadyInImageIntake;
        }

        if (message.StandsLinked)
        {
            return WhatsAppSendOutcome.StandsLinked;
        }

        return FileKey(message) is null ? WhatsAppSendOutcome.FileNotAvailable : null;
    }

    /// <summary>
    /// The staging key the claim freezes for the message's file: the one it is
    /// staged under, or the one it will be staged under when the reader puts
    /// it (the key is the file's own hash). Null when there is neither.
    /// </summary>
    public static string? FileKey(WhatsAppChosenMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.FileSize is > StageWhatsAppMedia.MaximumBytes)
        {
            return null;
        }

        if (message.StagedBlobKey is not null)
        {
            return message.StagedBlobKey;
        }

        if (message.FileHash is null || !message.IsMediaLocallyCachedOnHost)
        {
            return null;
        }

        var hash = new byte[32];
        return Convert.TryFromBase64String(message.FileHash, hash, out var written) && written == hash.Length
            ? WhatsAppMediaKeys.KeyOf(Convert.ToHexString(hash))
            : null;
    }

    /// <summary>
    /// The sent pictures in time order as one set. A set is not defined by a
    /// number of pictures (operator, 15 December 2026); it is cut only where
    /// the files a submission may hold would be passed (sizes are the messages'
    /// own, where known), as the automatic burst is.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<WhatsAppChosenMessage>> Sets(IEnumerable<WhatsAppChosenMessage> sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        var budget = IntakeEnvelopeLimits.MaximumBatchContentLength - IntakeEnvelopeLimits.MultipartOverhead;
        var sets = new List<List<WhatsAppChosenMessage>>();
        long total = 0;
        foreach (var message in sent.OrderBy(item => item.TimestampUtc).ThenBy(item => item.Id))
        {
            var size = message.FileSize ?? 0;
            if (sets.Count == 0 || total + size > budget)
            {
                sets.Add([]);
                total = 0;
            }

            sets[^1].Add(message);
            total += size;
        }

        return [.. sets.Select(set => (IReadOnlyList<WhatsAppChosenMessage>)set)];
    }
}

/// <summary>
/// Staff send selected received pictures of a chat to Image Intake as one set,
/// whether or not the chat's
/// files are wanted. It adds no submission path: it makes the claim the
/// Worker's burst step already files.
/// </summary>
public sealed class SendWhatsAppMessagesToImageIntake(IWhatsAppChosenBurstStore store, TimeProvider timeProvider)
{
    public const int MaximumMessages = 100;

    public async Task<IReadOnlyList<WhatsAppSentMessage>> ExecuteAsync(
        WhatsAppSendToImageIntake request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        var messageIds = request.MessageIds.Distinct().ToList();
        var operationKey = request.OperationKey?.Trim();
        if (string.IsNullOrEmpty(operationKey)
            || operationKey.Length > 100
            || request.ChatId == Guid.Empty
            || messageIds.Count is 0 or > MaximumMessages
            || messageIds.Contains(Guid.Empty))
        {
            throw new ArgumentException(string.Create(
                CultureInfo.InvariantCulture,
                $"Sending to Image Intake needs a chat and 1 to {MaximumMessages} messages."));
        }

        return await store.ClaimChosenAsync(
            request.Actor,
            operationKey,
            request.ChatId,
            messageIds,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
