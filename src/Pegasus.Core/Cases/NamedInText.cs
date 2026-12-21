namespace Pegasus.Core.Cases;

/// <summary>
/// The one rule for whether a text names a name, in the key its caller
/// chooses. The fill of a new Case's Claim Source and Repairer from the one
/// linked contact its instruction's text names reads it: the Repairer fill in
/// <see cref="Compact"/>, where capitals and spaces are ignored, so "Car
/// Claims" names the contact "CarClaims"; the Claim Source fill in
/// <see cref="NameKey"/>, which also ignores punctuation, "&amp;"/"and" and
/// Ltd/Limited. An e-mail or web address in the text names nothing, so a
/// contact's name inside a sender's domain is not the text naming it. Report
/// sending rules do not read the instruction's text.
/// </summary>
public static class NamedInText
{
    /// <summary>
    /// The policy identity a contact filled from the instruction's text
    /// records on the Case.
    /// </summary>
    public const string PolicyKey = "intake-contact-named-in-text";

    /// <summary>
    /// The version of <see cref="PolicyKey"/>: 2 since the Claim Source fill
    /// compares in <see cref="NameKey"/>, 3 since addresses in the text name
    /// nothing.
    /// </summary>
    public const int PolicyVersion = 3;

    /// <summary>
    /// <paramref name="value"/> without its whitespace and in capitals: the
    /// form the Repairer fill compares a text and a name in.
    /// </summary>
    public static string Compact(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return string.Concat(value.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();
    }

    /// <summary>
    /// <paramref name="value"/> as the Claim Source fill compares names
    /// in capitals, "&amp;" read as "AND", cut into its runs of letters and
    /// digits, without the words "LTD" and "LIMITED", and joined.
    /// So "M.a Bodyshop Ltd", "M A Bodyshop" and "MA BODYSHOP LIMITED" are one
    /// name, as are "Smith &amp; Sons" and "Smith and Sons".
    /// </summary>
    public static string NameKey(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var spaced = value.ToUpperInvariant()
            .Replace("&", " AND ", StringComparison.Ordinal)
            .Select(character => char.IsLetterOrDigit(character) ? character : ' ')
            .ToArray();
        return string.Concat(new string(spaced)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word is not ("LTD" or "LIMITED")));
    }

    /// <summary>
    /// Whether <paramref name="keyedText"/>, already in <paramref name="key"/>,
    /// names <paramref name="name"/>. A name with nothing left in the key
    /// names nothing.
    /// </summary>
    public static bool Names(string keyedText, string name, Func<string, string> key)
    {
        ArgumentNullException.ThrowIfNull(keyedText);
        ArgumentNullException.ThrowIfNull(key);
        var needle = key(name);
        return needle.Length > 0 && keyedText.Contains(needle, StringComparison.Ordinal);
    }

    /// <summary>
    /// The one contact of <paramref name="activeContacts"/> linked to the
    /// Principal with <paramref name="principalCode"/> that
    /// <paramref name="text"/> names, compared in <paramref name="key"/>
    /// (<see cref="Compact"/> or <see cref="NameKey"/>), or null when it names
    /// none of them or two or more.
    /// </summary>
    public static ContactChoice? LinkedContact(
        string? text,
        string? principalCode,
        IReadOnlyList<ContactChoice> activeContacts,
        Func<string, string> key)
    {
        ArgumentNullException.ThrowIfNull(activeContacts);
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(principalCode))
        {
            return null;
        }

        var keyedText = key(WithoutAddresses(text));
        var named = activeContacts
            .Where(contact => contact.IsLinkedTo(principalCode) && Names(keyedText, contact.Name, key))
            .Take(2)
            .ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    /// <summary>
    /// <paramref name="text"/> without its e-mail and web addresses: each
    /// whitespace-separated word that holds an "@" or begins "http://",
    /// "https://" or "www." (after any opening bracket or quote) is left out.
    /// A signature's "jo@ensurance-claims.co.uk" keys to the name Ensurance
    /// Claims, but it is where the mail came from, not a contact the text names.
    /// </summary>
    private static string WithoutAddresses(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(word => !IsAddress(word)));

    private static bool IsAddress(string word)
    {
        if (word.Contains('@', StringComparison.Ordinal))
        {
            return true;
        }

        var start = word.TrimStart('<', '(', '[', '"', '\'');
        return start.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || start.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || start.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }
}
