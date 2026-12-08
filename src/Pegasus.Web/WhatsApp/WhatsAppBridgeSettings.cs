using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.WhatsApp;

internal sealed record WhatsAppBridgeReaderCredential(string ReaderId, byte[] TokenHash);

/// <summary>
/// Whether this deployment takes WhatsApp from one or more configured office PC
/// readers. Configured readers under <c>WhatsApp:Readers:&lt;id&gt;:Token</c>
/// are the switch: with none configured the endpoints answer 404, no WhatsApp
/// rows appear in Service health and the retention setting is not shown.
/// </summary>
public sealed class WhatsAppBridgeSettings
{
    public const string ReadersKey = "WhatsApp:Readers";
    public const string TokenSubKey = "Token";
    public const string OwnNumbersKey = "WhatsApp:OwnNumbers";

    public WhatsAppBridgeSettings(
        IEnumerable<KeyValuePair<string, string?>>? readers = null,
        IEnumerable<string?>? ownNumbers = null)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenTokenHashes = new HashSet<string>(StringComparer.Ordinal);
        var credentials = new List<WhatsAppBridgeReaderCredential>();

        if (readers is not null)
        {
            foreach (var entry in readers)
            {
                if (!WhatsAppReaderIds.IsValid(entry.Key))
                {
                    throw new InvalidOperationException(
                        $"Configured WhatsApp reader id '{entry.Key}' is invalid. Use 1 to 32 lowercase ASCII letters, digits, hyphens or underscores, starting with a letter or digit.");
                }

                var readerId = WhatsAppReaderIds.Normalize(entry.Key);
                if (!seenIds.Add(readerId))
                {
                    throw new InvalidOperationException(
                        $"Duplicate WhatsApp reader configuration for '{readerId}'.");
                }

                var token = entry.Value?.Trim();
                if (string.IsNullOrEmpty(token))
                {
                    throw new InvalidOperationException(
                        $"WhatsApp reader '{readerId}' must configure a non-empty {TokenSubKey}.");
                }

                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
                if (!seenTokenHashes.Add(Convert.ToHexString(hash)))
                {
                    throw new InvalidOperationException(
                        "Each configured WhatsApp reader must have a distinct bridge token.");
                }

                credentials.Add(new(readerId, hash));
            }
        }

        credentials.Sort((left, right) => string.CompareOrdinal(left.ReaderId, right.ReaderId));
        Credentials = credentials;
        Directory = new WhatsAppReaderDirectory(credentials.Select(item => item.ReaderId));
        OwnNumbers = new WhatsAppOwnNumbers(ownNumbers ?? []);
    }

    public bool IsConfigured => Credentials.Count > 0;

    /// <summary>The configured readers, ordered by reader id.</summary>
    public WhatsAppReaderDirectory Directory { get; }

    /// <summary>Pre-hashed reader credentials, ordered by reader id.</summary>
    internal IReadOnlyList<WhatsAppBridgeReaderCredential> Credentials { get; }

    /// <summary>Collision Engineers' own numbers, which make a message theirs wherever it was sent from.</summary>
    public WhatsAppOwnNumbers OwnNumbers { get; }

    /// <summary>
    /// The settings from configuration. Readers are configured under
    /// <c>WhatsApp:Readers:&lt;id&gt;:Token</c>. Own numbers may be a list
    /// (<c>WhatsApp:OwnNumbers:0</c>, <c>:1</c>) or one value with the
    /// numbers separated by commas or semicolons.
    /// </summary>
    public static WhatsAppBridgeSettings From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var readersSection = configuration.GetSection(ReadersKey);
        var readers = readersSection.GetChildren()
            .Select(child => new KeyValuePair<string, string?>(child.Key, child[TokenSubKey]));
        var own = configuration.GetSection(OwnNumbersKey);
        return new(
            readers,
            own.GetChildren().Select(child => child.Value).Append(own.Value));
    }
}
