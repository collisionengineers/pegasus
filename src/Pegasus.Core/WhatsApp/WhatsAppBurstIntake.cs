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

    /// <summary>How long a send stays quiet before its filing sets can settle.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(90);

    /// <summary>The gap that separates sends for their file-wait clocks; vehicle grouping remains unchanged.</summary>
    public static readonly TimeSpan FileWaitSendGap = TimeSpan.FromMinutes(2);

    /// <summary>How long after a send's file-wait start a cached, unstaged file can hold its filing sets.</summary>
    public static readonly TimeSpan FileWait = TimeSpan.FromHours(1);

    /// <summary>The minimum time from retention before a filing set settles without an unstaged file, whether cached on the office PC or not.</summary>
    public static readonly TimeSpan UncachedFileWait = TimeSpan.FromMinutes(5);

    /// <summary>The cached-file wait starts at the later of the message and the send's first file arrival.</summary>
    public static DateTimeOffset FileWaitBaseUtc(DateTimeOffset messageTimestampUtc, DateTimeOffset? firstFileArrivalUtc) =>
        LaterOf(messageTimestampUtc, firstFileArrivalUtc);

    /// <summary>The quiet wait starts at the later of the send's last message and newest file arrival.</summary>
    public static DateTimeOffset QuietBaseUtc(DateTimeOffset lastMessageTimestampUtc, DateTimeOffset? newestFileArrivalUtc) =>
        LaterOf(lastMessageTimestampUtc, newestFileArrivalUtc);

    /// <summary>
    /// Groups pictures into sends for file-wait clocks only. It does not change
    /// the sets <see cref="WhatsAppVehicleGrouping.Split"/> makes for filing.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<WhatsAppGroupingPicture>> SendGroups(
        IReadOnlyList<WhatsAppGroupingPicture> pictures)
    {
        ArgumentNullException.ThrowIfNull(pictures);
        if (pictures.Count == 0)
        {
            return [];
        }

        var ordered = WhatsAppVehicleGrouping.Order(pictures, item => item.TimestampUtc, item => item.RowId, item => item.MessageId).ToArray();
        var parents = Enumerable.Range(0, ordered.Length).ToArray();

        int Root(int index)
        {
            while (parents[index] != index)
            {
                parents[index] = parents[parents[index]];
                index = parents[index];
            }

            return index;
        }

        void Join(int left, int right)
        {
            var leftRoot = Root(left);
            var rightRoot = Root(right);
            if (leftRoot != rightRoot)
            {
                parents[rightRoot] = leftRoot;
            }
        }

        var lastBySender = new Dictionary<(Guid ChatId, string SenderKey), int>();
        var firstByAlbum = new Dictionary<(Guid ChatId, string SenderKey, string AlbumKey), int>();
        for (var index = 0; index < ordered.Length; index++)
        {
            var picture = ordered[index];
            var sender = (picture.ChatId, picture.SenderKey);
            if (lastBySender.TryGetValue(sender, out var previous))
            {
                var prior = ordered[previous];
                if (picture.TimestampUtc - prior.TimestampUtc <= FileWaitSendGap
                    || (picture.AlbumKey is not null && picture.AlbumKey == prior.AlbumKey))
                {
                    Join(previous, index);
                }
            }

            if (picture.AlbumKey is not null)
            {
                var album = (picture.ChatId, picture.SenderKey, picture.AlbumKey);
                if (firstByAlbum.TryGetValue(album, out var albumFirst))
                {
                    Join(albumFirst, index);
                }
                else
                {
                    firstByAlbum.Add(album, index);
                }
            }

            lastBySender[sender] = index;
        }

        var groups = new Dictionary<int, List<WhatsAppGroupingPicture>>();
        for (var index = 0; index < ordered.Length; index++)
        {
            var root = Root(index);
            if (!groups.TryGetValue(root, out var group))
            {
                group = [];
                groups.Add(root, group);
            }

            group.Add(ordered[index]);
        }

        return [.. WhatsAppVehicleGrouping.Order(groups.Values,
            group => group[0].TimestampUtc, group => group[0].RowId, group => group[0].MessageId)];
    }

    private static DateTimeOffset LaterOf(DateTimeOffset baselineUtc, DateTimeOffset? candidateUtc) =>
        candidateUtc is { } candidate && candidate > baselineUtc ? candidate : baselineUtc;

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
