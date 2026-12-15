using System.Globalization;
using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// What the intake pipeline does for a WhatsApp burst's receipts, named here
/// once so it asks instead of re-deriving it from the channel.
/// </summary>
public static class WhatsAppBurstIntake
{
    public const string SettleActorId = "whatsapp-burst-settle";

    /// <summary>The Intake log's reason for a WhatsApp image that is identified from its photographs.</summary>
    public const string WaitingReason = "WhatsApp image: identified from its photographs; no instruction was read.";

    /// <summary>The Intake log's reason for a WhatsApp image whose set is identified by the registration its sender typed in the chat (operator, 15 December 2026).</summary>
    public const string TypedRegistrationReason = "WhatsApp image: identified from the registration typed in the chat; no instruction was read.";

    /// <summary>The History reason of the Vehicle images record a typed set registers (operator, 15 December 2026).</summary>
    public const string TypedRegistrationHistoryReason = "Automatic registration of the whole submission group from the registration typed in the chat.";

    /// <summary>The Intake log's reason for a WhatsApp image filed on the Case its message is linked to.</summary>
    public const string DeclaredDestinationReason = "Destination: the Case the WhatsApp message is linked to.";

    /// <summary>The largest gap between two images of one sender that keeps them one burst.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(WhatsAppCaseAssociationPolicy.BurstSeconds);

    /// <summary>How long a burst stays quiet before it settles.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(90);

    /// <summary>How long after the message's time a burst waits for the office PC to send a file it has cached before settling without it.</summary>
    public static readonly TimeSpan FileWait = TimeSpan.FromHours(1);

    /// <summary>The least a burst waits from when Pegasus retains a message before settling without an unstaged file, whether cached on the office PC or not.</summary>
    public static readonly TimeSpan UncachedFileWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// What a message keeps instead of a token when its image can never be filed
    /// (no file that can be read, one larger than a file may be, or a burst
    /// whose group no longer matches what it holds), so it is not listed again.
    /// </summary>
    public const string SkippedKey = "wa-skipped";

    /// <summary>
    /// The mark a message takes when every picture of its set is already held
    /// (on a Case that is not archived, or on an open Vehicle images record), so
    /// the automatic route creates nothing for it. Unlike <see cref="SkippedKey"/>
    /// (a file that can never be filed), staff can still send such a picture by
    /// hand.
    /// </summary>
    public const string AlreadyHeldKey = "wa-already-held";

    /// <summary>The submission token of one burst, named by its first message.</summary>
    public static string GroupToken(Guid firstMessageId) =>
        string.Create(CultureInfo.InvariantCulture, $"{GroupTokenPrefix}{firstMessageId:N}");

    private const string GroupTokenPrefix = "wa-";

    /// <summary>
    /// The first message a member token names, when it is a burst's: the
    /// inverse of <see cref="GroupToken"/>, so a burst published but not yet
    /// marked can be found from a receipt alone. False for any other token, a
    /// set-aside key included.
    /// </summary>
    public static bool TryReadFirstMessageId(string? memberToken, out Guid firstMessageId)
    {
        firstMessageId = Guid.Empty;
        if (memberToken is null || !memberToken.StartsWith(GroupTokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parent = GroupedIntakeMemberToken.ParentTokenCandidates(memberToken).First();
        return parent.Length == GroupTokenPrefix.Length + 32
            && Guid.TryParseExact(parent[GroupTokenPrefix.Length..], "N", out firstMessageId);
    }

    /// <summary>The token of the burst's member at <paramref name="ordinal"/>, as <see cref="GroupedIntakeMemberToken"/> shapes it.</summary>
    public static string MemberToken(Guid firstMessageId, int ordinal) =>
        GroupedIntakeMemberToken.Create(GroupToken(firstMessageId), ordinal);

    /// <summary>
    /// The Case a burst files to without reading it: the one Case common to
    /// every message's eligible standing links. A burst with a message that has no
    /// eligible link, or with no single Case common to all its messages, is read like
    /// any other.
    /// </summary>
    public static Guid? DeclaredCase(IReadOnlyCollection<IReadOnlyCollection<Guid>> linkedCaseIdsByMessage)
    {
        if (linkedCaseIdsByMessage.Count == 0 || linkedCaseIdsByMessage.Any(item => item.Count == 0))
        {
            return null;
        }

        var common = linkedCaseIdsByMessage.Skip(1).Aggregate(
            linkedCaseIdsByMessage.First().Distinct(),
            (shared, next) => shared.Intersect(next)).ToList();
        return common is [var only] ? only : null;
    }
}
