using Pegasus.Core.ImageIntake;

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
    DateTimeOffset TimestampUtc)
{
    public long? RowId { get; init; }
}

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

/// <summary>A picture of a run to be cut by its plates, and the read taken of it.</summary>
public sealed record WhatsAppPlatedPicture(Guid MessageId, DateTimeOffset TimestampUtc, WhatsAppStoredPlateRead Read)
{
    public string? AlbumKey { get; init; }
}

/// <summary>
/// The one owner of how a chat's unsubmitted pictures divide into vehicles
/// (operator, 15 December 2026): each picture goes with the registration its
/// sender typed nearest to it, before or after; pictures with none typed keep
/// the old time-and-album grouping until their plates are read. Pure: the
/// stores read the facts and ask here.
/// </summary>
public static class WhatsAppVehicleGrouping
{
    /// <summary>A stable order within a timestamp; a row id is not a cross-reader sequence.</summary>
    public static IOrderedEnumerable<T> Order<T>(IEnumerable<T> pictures,
        Func<T, DateTimeOffset> timestamp, Func<T, long?> rowId, Func<T, Guid> messageId) =>
        pictures.OrderBy(timestamp).ThenBy(item => rowId(item) ?? long.MaxValue).ThenBy(messageId);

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
    /// a different typed registration starts a new set. A set has no limit on
    /// its pictures; only the size of one submission cuts it, later.
    /// </summary>
    public static IReadOnlyList<WhatsAppPictureSet> Split(
        IReadOnlyList<WhatsAppGroupingPicture> pictures,
        IEnumerable<WhatsAppTypedMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(pictures);
        ArgumentNullException.ThrowIfNull(messages);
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
                joins = string.Equals(typed, currentTyped, StringComparison.Ordinal)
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
    /// Cuts a run of pictures with no typed registration and no staff or
    /// Automation link, oldest first, by the plates they read: consecutive
    /// pictures of one vehicle are one set, a picture without an accepted plate
    /// goes with the nearest accepted plate (an exact tie with the earlier one),
    /// and a later album whose reads are all unaccepted stays with the open set
    /// when one matches its one accepted registration, whatever is nearer in
    /// time, and starts a set of its own when none does. A read
    /// that failed or was unavailable on any picture keeps the run whole, so
    /// the group reports it. An unsure read takes the confirmed registration
    /// the chat's linked Cases share, as it does when the group is routed.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Guid>> SplitByPlates(
        IReadOnlyList<WhatsAppPlatedPicture> pictures, IReadOnlyList<string>? linkedRegistrations)
    {
        ArgumentNullException.ThrowIfNull(pictures);
        IReadOnlyList<IReadOnlyList<Guid>> Whole() => [[.. pictures.Select(picture => picture.MessageId)]];
        if (pictures.Count < 2
            || pictures.Any(picture => picture.Read.Outcome is VrmRecognitionOutcomeKind.TechnicalFailure
                or VrmRecognitionOutcomeKind.Unavailable))
        {
            return Whole();
        }

        var members = pictures
            .Select(picture => new ImageIntakeGroupMemberRecognition(
                picture.MessageId,
                true,
                picture.Read.Outcome,
                picture.Read.Registration,
                picture.Read.Confidence))
            .ToArray();

        // Album pictures form one unit even when interleaved. Loose pictures
        // remain individual units and keep the existing plate-cut behaviour.
        var units = new List<List<int>>();
        var albums = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < pictures.Count; index++)
        {
            if (pictures[index].AlbumKey is not { } album)
            {
                units.Add([index]);
                continue;
            }
            if (!albums.TryGetValue(album, out var unit))
            {
                unit = [];
                albums.Add(album, unit);
                units.Add(unit);
            }
            unit.Add(index);
        }

        var vehicles = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(members, linkedRegistrations);
        if (vehicles.Length == 0)
        {
            return Whole();
        }

        // The vehicle each picture shows: its own accepted plate, or the
        // longer plate a truncated read is part of.
        var vehicleOf = new string?[pictures.Count];
        for (var index = 0; index < pictures.Count; index++)
        {
            var own = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(
                new[] { members[index] }, linkedRegistrations);
            vehicleOf[index] = own is [var plate]
                ? vehicles.FirstOrDefault(vehicle => vehicle.Contains(plate, StringComparison.Ordinal))
                : null;
        }

        var plated = Enumerable.Range(0, pictures.Count).Where(index => vehicleOf[index] is not null).ToArray();
        var assigned = new string[pictures.Count];
        for (var index = 0; index < pictures.Count; index++)
        {
            if (vehicleOf[index] is { } own)
            {
                assigned[index] = own;
                continue;
            }

            var before = plated.LastOrDefault(other => other < index, -1);
            var after = plated.FirstOrDefault(other => other > index, -1);
            var pick = (before, after) switch
            {
                (-1, var next) => next,
                (var previous, -1) => previous,
                var (previous, next) =>
                    pictures[next].TimestampUtc - pictures[index].TimestampUtc
                        < pictures[index].TimestampUtc - pictures[previous].TimestampUtc
                        ? next
                        : previous
            };
            assigned[index] = vehicleOf[pick]!;
        }

        // An album is one unit of the plate cut, even if its pictures are
        // interleaved with another album. A conflicting album is its own run;
        // the existing group routing will send it to Unidentified.
        var sets = new List<List<int>>();
        List<int>? current = null;
        string? previousVehicle = null;
        List<int>? returnSet = null;
        string? returnVehicle = null;
        foreach (var unit in units)
        {
            var unitVehicles = unit.Select(index => vehicleOf[index]).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var vehicle = unitVehicles.Length > 1 ? null : unitVehicles.FirstOrDefault() ?? assigned[unit[0]];
            var album = pictures[unit[0]].AlbumKey is not null;
            string[] albumAccepted = album
                ? VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(unit.Select(index => members[index]), linkedRegistrations)
                : [];

            // Only an accepted read can return across a separated unsure album;
            // a different accepted vehicle keeps the existing plate cut.
            if (returnSet is { } earlier && unitVehicles.Length == 1
                && string.Equals(vehicle, returnVehicle, StringComparison.Ordinal))
            {
                current = earlier;
                current.AddRange(unit);
                previousVehicle = vehicle;
                returnSet = null;
                returnVehicle = null;
                continue;
            }
            if (returnSet is { } nearest && unitVehicles.Length == 0 && !album
                && string.Equals(vehicle, returnVehicle, StringComparison.Ordinal))
            {
                nearest.AddRange(unit);
                continue;
            }
            if (unitVehicles.Length > 0)
            {
                returnSet = null;
                returnVehicle = null;
            }

            // Once an unsure album has separated, another album with an
            // unaccepted read stays with it, regardless of the nearest plate.
            // A plateless album keeps the existing behavior.
            if (returnSet is not null && current is not null && album && albumAccepted.Length == 0
                && !current.Any(index => vehicleOf[index] is not null)
                && unit.Any(index => pictures[index].Read.Outcome == VrmRecognitionOutcomeKind.Suggested
                    && !string.IsNullOrEmpty(pictures[index].Read.Registration)))
            {
                vehicle = previousVehicle;
            }

            var separateUnsureAlbum = false;
            if (current is not null && album && albumAccepted.Length == 0)
            {
                var accepted = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(
                    current.Select(index => members[index]), linkedRegistrations);
                var reads = unit.Select(index => pictures[index].Read)
                    .Where(read => read.Outcome == VrmRecognitionOutcomeKind.Suggested && !string.IsNullOrEmpty(read.Registration))
                    .Select(read => read.Registration!)
                    .ToArray();
                if (accepted is [var plate] && reads.Length > 0)
                {
                    // An unsure read of the open set's vehicle keeps the album
                    // with it, however near another vehicle is in time.
                    if (reads.Any(read => VrmRegistrationMatching.IsMatch(read, plate)))
                    {
                        vehicle = previousVehicle;
                    }
                    else
                    {
                        separateUnsureAlbum = true;
                    }
                }
            }
            if (separateUnsureAlbum)
            {
                returnSet = current;
                returnVehicle = previousVehicle;
                current = [];
                sets.Add(current);
                // The next accepted vehicle must not inherit this unsure album,
                // even when it was the nearer accepted read.
                vehicle = previousVehicle;
            }
            else if (current is null || vehicle is null || !string.Equals(vehicle, previousVehicle, StringComparison.Ordinal))
            {
                current = [];
                sets.Add(current);
            }
            current.AddRange(unit);
            previousVehicle = vehicle;
        }

        return sets.Count == 1 && vehicles.Length == 1 ? Whole()
            : [.. sets.Select(set => (IReadOnlyList<Guid>)set.Select(index => pictures[index].MessageId).ToArray())];
    }

    /// <summary>
    /// Where an automatic set files without being read. A Case every picture
    /// was linked to by staff or Automation is never overridden. Otherwise, when
    /// the sender typed a registration, links made by the system count only to a
    /// Case that carries it, so a set whose pictures a system link took to
    /// another vehicle's Case is read by its typed registration instead. With
    /// no typed registration a system link files nothing: the plates decide.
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
            // A link the system made alone does not file a set: its plates decide.
            return new(null, null);
        }

        var agreeing = WhatsAppBurstIntake.DeclaredCase(Lists(linkedCaseIds, caseId =>
            caseRegistrations is not null
            && caseRegistrations.TryGetValue(caseId, out var registration)
            && string.Equals(registration, typedRegistration, StringComparison.Ordinal)));
        return agreeing is not null ? new(agreeing, null) : new(null, typedRegistration);
    }
}
