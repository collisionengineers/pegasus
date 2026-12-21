using Pegasus.Core.Cases;

namespace Pegasus.Core.ImageIntake;

/// <summary>An active Principal a record's source points at.</summary>
public sealed record ImageIntakePrincipal(Guid Id, string Code);

/// <summary>
/// A contact the chat behind a record's photographs is confirmed to: the
/// directory contact, its role, and the active Principals that stand behind
/// it (a Principal's own, or the Principals a Claim Source or Repairer is
/// linked to), plus its formatted directory address when held.
/// </summary>
public sealed record ImageIntakeSourceContact(
    Guid OrganizationId,
    string Name,
    ContactRole Role,
    IReadOnlyList<ImageIntakePrincipal> Principals,
    string? Address = null);

/// <summary>
/// A WhatsApp message in the burst's chat within the correspondence intervals
/// (<see cref="ImageIntakeSource.CorrespondenceIntervals"/>) that names one or
/// more UK vehicle registrations in its text.
/// </summary>
public sealed record ImageIntakeChatRegistrationMessage(
    Guid MessageId,
    DateTimeOffset TimestampUtc,
    string Sender,
    string Text,
    IReadOnlyList<string> Registrations);

/// <summary>One stretch of a chat a record's photographs take, both ends included.</summary>
public sealed record ImageIntakeChatInterval(DateTimeOffset From, DateTimeOffset Through);

/// <summary>
/// What the chat behind a record's photographs tells Pegasus, read and never
/// stored (operator, 7 December 2026: the Image Source is shown from
/// evidence): the chat, who sent in it, the chat's confirmed contacts (at
/// most one per role), and any chat messages within the correspondence
/// intervals that name a vehicle registration. A chat with no confirmed contact
/// gives an empty list, and a chat linked again later changes what an old
/// record shows.
/// </summary>
public sealed record ImageIntakeSource(
    string ChatName,
    IReadOnlyList<string> Senders,
    IReadOnlyList<ImageIntakeSourceContact> Contacts)
{
    /// <summary>
    /// How far before and after each of a record's photographs its chat counts
    /// as the record's correspondence (operator, 15 December 2026: within 15
    /// minutes before or after each picture of the set).
    /// </summary>
    public static readonly TimeSpan CorrespondenceWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The one definition of the chat a set of photographs takes: within
    /// <see cref="CorrespondenceWindow"/> before or after each photograph, both
    /// ends included, overlapping stretches joined, oldest first. Photographs
    /// sent far apart take the chat near each and nothing between them.
    /// </summary>
    public static IReadOnlyList<ImageIntakeChatInterval> CorrespondenceIntervals(IEnumerable<DateTimeOffset> photographTimes)
    {
        ArgumentNullException.ThrowIfNull(photographTimes);
        var intervals = new List<ImageIntakeChatInterval>();
        foreach (var sent in photographTimes.Order())
        {
            var from = sent - CorrespondenceWindow;
            var through = sent + CorrespondenceWindow;
            if (intervals.Count > 0 && from <= intervals[^1].Through)
            {
                // In time order, a later photograph's stretch never ends sooner.
                intervals[^1] = intervals[^1] with { Through = through };
            }
            else
            {
                intervals.Add(new(from, through));
            }
        }
        return intervals;
    }

    /// <summary>Retained messages in the correspondence intervals, when the record asks for its tab count.</summary>
    public int MessageCount { get; init; }

    /// <summary>
    /// Messages in the burst's chat within the correspondence intervals
    /// (<see cref="CorrespondenceIntervals"/>) that name one or more UK vehicle
    /// registrations.
    /// </summary>
    public IReadOnlyList<ImageIntakeChatRegistrationMessage> RegistrationMessages { get; init; } = [];

    /// <summary>
    /// The distinct UK registrations named by <see cref="RegistrationMessages"/>,
    /// in order of first appearance.
    /// </summary>
    public IReadOnlyList<string> ChatRegistrations =>
        [.. RegistrationMessages
            .SelectMany(message => message.Registrations)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The single UK registration named by the chat within the correspondence intervals,
    /// or null when the chat named none or more than one.
    /// </summary>
    public string? SingleChatRegistration => ChatRegistrations is [var only] ? only : null;

    /// <summary>
    /// The Principals suggested for the record: the active Principals behind
    /// the confirmed contacts, each once, in code order.
    /// </summary>
    public IReadOnlyList<ImageIntakePrincipal> SuggestedPrincipals =>
        [.. Contacts
            .SelectMany(contact => contact.Principals)
            .DistinctBy(principal => principal.Id)
            .OrderBy(principal => principal.Code, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The Principal to record as the record's known Principal: the one
    /// active Principal behind the chat's confirmed Principal contact. Null
    /// when the chat has no Principal contact, or when that organisation has
    /// none or several; a Claim Source or Repairer chat records nothing.
    /// </summary>
    public ImageIntakePrincipal? PrincipalToRecord =>
        Contacts.Where(contact => contact.Role == ContactRole.Principal)
            .SelectMany(contact => contact.Principals)
            .DistinctBy(principal => principal.Id)
            .ToArray() is [var only] ? only : null;
}

/// <summary>
/// Reads the source behind a record's photographs from the tokens its receipts
/// were submitted under. A member token names its chat through the first
/// message it names by its id (<see cref="WhatsApp.WhatsAppBurstIntake.TryReadFirstMessageId"/>),
/// kept and unrevoked, whether or not the running sweep has marked the burst;
/// the burst's other marked messages count only beside that first message.
/// </summary>
public interface IImageIntakeSourceReads
{
    /// <summary>
    /// Distinct registrations of unarchived Cases with a standing message
    /// link in the claimed burst's chat at identification. This does not
    /// select a Case or restrict the subsequent pairing.
    /// </summary>
    Task<IReadOnlyList<string>> ReadLinkedRegistrationsAsync(
        string submissionToken, DateTimeOffset identifiedAtUtc, CancellationToken cancellationToken);

    /// <summary>
    /// What the claim of the group <paramref name="submissionToken"/> names about
    /// the run it was cut from when a byte budget cut that run into several
    /// parts; null for any other group. See <see cref="ImageIntakeSplitRun"/>.
    /// </summary>
    Task<ImageIntakeSplitRun?> ReadSplitRunAsync(string submissionToken, CancellationToken cancellationToken);

    /// <summary>
    /// The source of the photographs submitted under <paramref name="memberTokens"/>,
    /// or null when the first message a token names is gone or revoked, so no
    /// chat can be read and the record pairs as an unlinked chat would. Set
    /// <paramref name="includeRegistrationMessages"/> to also read chat messages
    /// within <see cref="ImageIntakeSource.CorrespondenceIntervals"/> of the
    /// burst's photographs that name a UK vehicle registration.
    /// </summary>
    Task<ImageIntakeSource?> ReadAsync(
        IReadOnlyCollection<string> memberTokens,
        CancellationToken cancellationToken,
        bool includeRegistrationMessages = false,
        bool includeMessageCount = false);
}

/// <summary>
/// A part of a run of one vehicle that was cut by size: the plate the whole run
/// read (a part whose own pictures show no readable plate files for it), or
/// <paramref name="Unresolved"/> when a plate read of the run failed, so the
/// vehicles are not known and the part goes to staff as the whole run would.
/// </summary>
public sealed record ImageIntakeSplitRun(string? InheritedPlate, bool Unresolved)
{
    /// <summary>Stored pre-claim reads of the whole run, when it was cut by size.</summary>
    public IReadOnlyList<ImageIntakeGroupMemberRecognition>? RunRecognitions { get; init; }
}
