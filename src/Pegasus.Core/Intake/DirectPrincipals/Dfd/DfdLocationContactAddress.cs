using Pegasus.Core.Cases;

namespace Pegasus.Core.Intake;

/// <summary>
/// DFD's form usually gives only a name as its Vehicle location, such as
/// "SMC" or "Car2Go". Where that name is, by
/// <see cref="NamedInText.NameKey"/>, the name of exactly one active contact,
/// and that contact has an address, the Case's inspection address is that
/// contact's address (operator, 17 December 2026: "yes", to taking the
/// contact's address when the name matches exactly one contact). Two
/// matches, none, or a contact with no address leave the form's own text.
/// The value still comes from the form; the contact supplied its address.
/// </summary>
public static class DfdLocationContactAddress
{
    public const string PolicyKey = "dfd-location-contact-address";
    public const int PolicyVersion = 1;

    /// <summary>Whether the rule applies to an instruction read by this extraction policy.</summary>
    public static bool Applies(string? extractionPolicyKey) =>
        string.Equals(extractionPolicyKey, DfdInstructionExtractionPolicy.Key, StringComparison.Ordinal);

    /// <summary>
    /// The address of the one active contact <paramref name="location"/>
    /// names in full, or null when none or several do, or the one that does
    /// has no address.
    /// </summary>
    /// <param name="activeContacts">Each active contact's name and its address as one line.</param>
    public static string? Resolve(string? location, IEnumerable<(string Name, string? Address)> activeContacts)
    {
        ArgumentNullException.ThrowIfNull(activeContacts);
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        var key = NamedInText.NameKey(location);
        if (key.Length == 0)
        {
            return null;
        }

        var named = activeContacts
            .Where(contact => string.Equals(NamedInText.NameKey(contact.Name), key, StringComparison.Ordinal))
            .Take(2)
            .ToArray();
        return named.Length == 1 && !string.IsNullOrWhiteSpace(named[0].Address)
            ? named[0].Address!.Trim()
            : null;
    }
}
