namespace Pegasus.Core.WhatsApp;

/// <summary>
/// One unsubmitted picture to group. <paramref name="SenderKey"/> names who sent
/// it: the author in a chat, or the message itself when a group chat's picture
/// has no author (anyone may have sent it, so it keeps company with no other).
/// </summary>
public sealed record WhatsAppGroupingPicture(
    Guid MessageId,
    Guid ChatId,
    string SenderKey,
    string? AlbumKey,
    DateTimeOffset TimestampUtc);

/// <summary>
/// A message of one sender and the one or more vehicle registrations its own
/// words name (never a quoted reply's, never a Case or claim reference).
/// </summary>
public sealed record WhatsAppTypedMessage(
    Guid ChatId,
    string SenderKey,
    DateTimeOffset TimestampUtc,
    IReadOnlyList<string> Registrations)
{
    /// <summary>
    /// The message itself, so a picture's own caption is told from another
    /// message sent at the same moment. Null when the source does not say.
    /// </summary>
    public Guid? MessageId { get; init; }
}

/// <summary>
/// Pictures that belong together, in time order, and the registration their
/// sender typed for them (null when none was typed or two were typed equally near).
/// </summary>
public sealed record WhatsAppPictureSet(
    IReadOnlyList<WhatsAppGroupingPicture> Pictures,
    string? TypedRegistration);

/// <summary>
/// What Case an automatic set files to without reading it: the Case a member
/// of staff or Automation linked every picture to, else, when the sender typed
/// a registration, the one Case every picture's links agree on that carries
/// it. The typed registration is kept only when no Case was declared.
/// </summary>
public sealed record WhatsAppSetDestination(Guid? DeclaredCaseId, string? TypedRegistration);

/// <summary>
/// The one owner of how a chat's unsubmitted pictures divide into vehicles
/// (operator, 15 December 2026): each picture goes with the registration its
/// sender typed nearest to it, before or after; pictures with none typed keep
/// the old time-and-album grouping until their plates are read. Pure: the
/// stores read the facts and ask here.
/// </summary>
public static class WhatsAppVehicleGrouping
{
    /// <summary>How far from a picture the same sender's typed registration counts.</summary>
    public static readonly TimeSpan TypedWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The registration one picture's sender typed for it: the one named by
    /// the nearest message of the same sender within <see cref="TypedWindow"/>
    /// that names exactly one (the picture's own caption is nearest of all);
    /// null when none does, or when two different registrations are named
    /// exactly as near.
    /// </summary>
    public static string? TypedRegistrationFor(
        WhatsAppGroupingPicture picture, IEnumerable<WhatsAppTypedMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(messages);
        TimeSpan? nearest = null;
        string? registration = null;
        var tied = false;
        var all = messages as IReadOnlyCollection<WhatsAppTypedMessage> ?? [.. messages];

        // The picture's own caption is nearest of all, whatever else was typed
        // at the same moment, so it is taken before any other message counts.
        foreach (var own in all)
        {
            if (own.MessageId == picture.MessageId && own.Registrations.Count == 1)
            {
                return own.Registrations[0];
            }
        }

        foreach (var message in all)
        {
            if (message.ChatId != picture.ChatId
                || !string.Equals(message.SenderKey, picture.SenderKey, StringComparison.Ordinal)
                || message.Registrations.Count != 1)
            {
                continue;
            }

            var distance = (message.TimestampUtc - picture.TimestampUtc).Duration();
            if (distance > TypedWindow)
            {
                continue;
            }

            if (nearest is null || distance < nearest)
            {
                nearest = distance;
                registration = message.Registrations[0];
                tied = false;
            }
            else if (distance == nearest
                && !string.Equals(message.Registrations[0], registration, StringComparison.Ordinal))
            {
                tied = true;
            }
        }

        return tied ? null : registration;
    }

    /// <summary>
    /// Divides <paramref name="pictures"/> (oldest first) into sets, one sender
    /// in one chat at a time. A picture joins its sender's open set when both
    /// carry the same typed registration, or when neither carries one and it
    /// follows within <see cref="WhatsAppBurstIntake.Gap"/> or shares an album;
    /// a different typed registration starts a new set. No set exceeds
    /// <paramref name="maximumSetSize"/>.
    /// </summary>
    public static IReadOnlyList<WhatsAppPictureSet> Split(
        IReadOnlyList<WhatsAppGroupingPicture> pictures,
        IEnumerable<WhatsAppTypedMessage> messages,
        int maximumSetSize)
    {
        ArgumentNullException.ThrowIfNull(pictures);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSetSize, 1);
        var typedMessages = messages.ToList();
        var sets = new List<(List<WhatsAppGroupingPicture> Pictures, string? Typed)>();
        var open = new Dictionary<(Guid ChatId, string SenderKey), int>();
        foreach (var picture in pictures)
        {
            var typed = TypedRegistrationFor(picture, typedMessages);
            var key = (picture.ChatId, picture.SenderKey);
            var joins = false;
            if (open.TryGetValue(key, out var index))
            {
                var (current, currentTyped) = sets[index];
                var last = current[^1];
                joins = current.Count < maximumSetSize
                    && string.Equals(typed, currentTyped, StringComparison.Ordinal)
                    && (typed is not null
                        || picture.TimestampUtc - last.TimestampUtc <= WhatsAppBurstIntake.Gap
                        || (picture.AlbumKey is not null && picture.AlbumKey == last.AlbumKey));
            }

            if (joins)
            {
                sets[open[key]].Pictures.Add(picture);
            }
            else
            {
                sets.Add(([picture], typed));
                open[key] = sets.Count - 1;
            }
        }

        return [.. sets.Select(set => new WhatsAppPictureSet(set.Pictures, set.Typed))];
    }

    /// <summary>
    /// Where an automatic set files without being read. A Case every picture
    /// was linked to by staff or Automation is never overridden. Otherwise, when
    /// the sender typed a registration, links made by the system count only to a
    /// Case that carries it, so a set whose pictures a system link took to
    /// another vehicle's Case is read by its typed registration instead.
    /// </summary>
    /// <param name="linkedCaseIds">Per picture, the Cases its eligible links name.</param>
    /// <param name="staffLinkedCaseIds">Per picture, those linked by staff or Automation.</param>
    /// <param name="caseRegistrations">The registration each linked Case carries now.</param>
    public static WhatsAppSetDestination DestinationOf(
        string? typedRegistration,
        IReadOnlyList<Guid> pictureMessageIds,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> linkedCaseIds,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>? staffLinkedCaseIds,
        IReadOnlyDictionary<Guid, string?>? caseRegistrations)
    {
        ArgumentNullException.ThrowIfNull(pictureMessageIds);
        ArgumentNullException.ThrowIfNull(linkedCaseIds);
        List<IReadOnlyCollection<Guid>> Lists(
            IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>? source, Func<Guid, bool> keep)
        {
            var lists = new List<IReadOnlyCollection<Guid>>(pictureMessageIds.Count);
            foreach (var id in pictureMessageIds)
            {
                var kept = new List<Guid>();
                if (source is not null && source.TryGetValue(id, out var cases))
                {
                    kept.AddRange(cases.Where(keep));
                }

                lists.Add(kept);
            }

            return lists;
        }

        var byStaff = WhatsAppBurstIntake.DeclaredCase(Lists(staffLinkedCaseIds, _ => true));
        if (byStaff is not null)
        {
            return new(byStaff, null);
        }

        if (typedRegistration is null)
        {
            return new(WhatsAppBurstIntake.DeclaredCase(Lists(linkedCaseIds, _ => true)), null);
        }

        var agreeing = WhatsAppBurstIntake.DeclaredCase(Lists(linkedCaseIds, caseId =>
            caseRegistrations is not null
            && caseRegistrations.TryGetValue(caseId, out var registration)
            && string.Equals(registration, typedRegistration, StringComparison.Ordinal)));
        return agreeing is not null ? new(agreeing, null) : new(null, typedRegistration);
    }
}
