using Pegasus.Core.Cases;

namespace Pegasus.Core.ImageIntake;

/// <summary>An active Principal a record's source points at.</summary>
public sealed record ImageIntakePrincipal(Guid Id, string Code);

/// <summary>
/// A contact the chat behind a record's photographs is confirmed to: the
/// directory contact, its role, and the active Principals that stand behind
/// it (a Principal's own, or the Principals a Claim Source or Repairer is
/// linked to).
/// </summary>
public sealed record ImageIntakeSourceContact(
    Guid OrganizationId,
    string Name,
    ContactRole Role,
    IReadOnlyList<ImageIntakePrincipal> Principals);

/// <summary>
/// What the chat behind a record's photographs tells Pegasus, read and never
/// stored (operator, 7 December 2026: the Image Source is shown from
/// evidence): the chat, who sent in it, and the chat's confirmed contacts, at
/// most one per role. A chat with no confirmed contact gives an empty list,
/// and a chat linked again later changes what an old record shows.
/// </summary>
public sealed record ImageIntakeSource(
    string ChatName,
    IReadOnlyList<string> Senders,
    IReadOnlyList<ImageIntakeSourceContact> Contacts)
{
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
    /// The source of the photographs submitted under <paramref name="memberTokens"/>,
    /// or null when the first message a token names is gone or revoked, so no
    /// chat can be read and the record pairs as an unlinked chat would.
    /// </summary>
    Task<ImageIntakeSource?> ReadAsync(IReadOnlyCollection<string> memberTokens, CancellationToken cancellationToken);
}
