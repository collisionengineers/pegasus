using System.Text.RegularExpressions;

namespace Pegasus.Core.Cases;

/// <summary>
/// The one rule for whether a text names a name, in the key its caller
/// chooses. The fill of a new Case's Claim Source and Repairer from the one
/// linked contact its instruction's text names reads it: the Repairer fill in
/// <see cref="Compact"/>, where capitals and spaces are ignored, so "Car
/// Claims" names the contact "CarClaims"; the Claim Source fill in
/// <see cref="NameKey"/>, which also ignores punctuation, "&amp;"/"and" and
/// Ltd/Limited. Neither reads an e-mail address or a web address in the text
/// (<see cref="SplitAtAddresses"/>). Report sending rules do not read the
/// instruction's text.
/// </summary>
public static partial class NamedInText
{
    /// <summary>
    /// The policy identity a contact filled from the instruction's text
    /// records on the Case.
    /// </summary>
    public const string PolicyKey = "intake-contact-named-in-text";

    /// <summary>
    /// The version of <see cref="PolicyKey"/>: 2 since the Claim Source fill
    /// compares in <see cref="NameKey"/>; 3 since an e-mail address or web
    /// address in the text names no contact.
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
    /// <paramref name="text"/> cut at each e-mail address and web address it
    /// holds, which are where a business is reached and not a contact the
    /// instruction names: "ensurance-claims.co.uk" reads as the name
    /// "Ensurance Claims" once punctuation is ignored. A name is looked for in
    /// each piece alone, so the words either side of an address never join
    /// into a name. These count as an address, and nothing else does:
    /// an e-mail address (text, "@", a domain ending in 2 or more letters);
    /// a web address starting "http://", "https://" or "www."; and a bare
    /// domain, an unspaced token of dot-separated labels of letters, digits
    /// and hyphens whose last label is 2 or more letters and which is written
    /// either wholly in lower case ("quaysidemotors.com", "ensurance.ltd") or
    /// with a hyphen in it ("ENSURANCE-CLAIMS.CO.UK"). A capitalised name
    /// with a stop in it ("St.Albans Garage", "M.a Bodyshop", "A.EU", "X.COM")
    /// has neither mark, so it stays a name.
    /// </summary>
    public static IReadOnlyList<string> SplitAtAddresses(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return AddressRegex().Split(text);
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

        var keyedPieces = SplitAtAddresses(text).Select(key).ToArray();
        var named = activeContacts
            .Where(contact => contact.IsLinkedTo(principalCode)
                && keyedPieces.Any(piece => Names(piece, contact.Name, key)))
            .Take(2)
            .ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    [GeneratedRegex(
        @"[^\s@<>()\[\]""',;:]+@[^\s@<>()\[\]""',;]+\.[A-Za-z]{2,}"
            + @"|(?i:https?://|www\.)[^\s<>()\[\]""',;]+"
            + @"|(?<![\p{L}\p{N}@.\-])(?:[\p{Ll}\p{N}\-]+\.)+\p{Ll}{2,}(?![\p{L}\p{N}\-])"
            + @"|(?<![\p{L}\p{N}@.\-])(?=[\p{L}\p{N}.]*-)(?:[\p{L}\p{N}\-]+\.)+\p{L}{2,}(?![\p{L}\p{N}\-])",
        RegexOptions.CultureInvariant,
        100)]
    private static partial Regex AddressRegex();
}
