namespace Pegasus.Core.Intake;

/// <summary>
/// Reads the file a reading came from out of the label the intake reader gave
/// its fragment: <c>uploaded {file}</c> for the file read, and
/// <c>{parent}, attachment {n}: {file}</c> for a file attached to an e-mail,
/// either followed by where in the file (<c>, page 2</c>, <c>, table 1 row 3
/// column 2</c>, <c>, form field Mileage</c>). The Mileage source list names
/// a figure by its document's file name (operator, 7 December 2026).
/// </summary>
public static class IntakeSourceLabels
{
    private const string AttachmentMarker = ", attachment ";
    private const string UploadedPrefix = "uploaded ";

    // Where in a file a fragment was read: never part of the file's name.
    private static readonly string[] PlaceSuffixes =
    [
        ", page ",
        ", table ",
        ", form field ",
        ", embedded image ",
        ", attached message ",
        ", message body",
        ", quoted history",
        ", inline forwarded-message header"
    ];

    /// <summary>
    /// The file name behind a reading, or null when the reading came from no
    /// file (the e-mail's body or subject, its sender, a Principal's
    /// declaration, a person) or its label has no shape this reads.
    /// </summary>
    public static string? FileName(IntakeEvidenceSource source, string? label)
    {
        if (string.IsNullOrWhiteSpace(label)
            || source is not (IntakeEvidenceSource.PdfContent or IntakeEvidenceSource.DocumentContent
                or IntakeEvidenceSource.ImageContent or IntakeEvidenceSource.FileName))
        {
            return null;
        }

        string rest;
        var attachment = label.LastIndexOf(AttachmentMarker, StringComparison.Ordinal);
        if (attachment >= 0)
        {
            rest = label[(attachment + AttachmentMarker.Length)..];
            var colon = rest.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0 || !rest[..colon].All(char.IsAsciiDigit))
            {
                return null;
            }
            rest = rest[(colon + 2)..];
        }
        else if (label.StartsWith(UploadedPrefix, StringComparison.Ordinal))
        {
            rest = label[UploadedPrefix.Length..];
        }
        else
        {
            return null;
        }

        var end = rest.Length;
        foreach (var suffix in PlaceSuffixes)
        {
            var at = rest.IndexOf(suffix, StringComparison.Ordinal);
            if (at >= 0 && at < end)
            {
                end = at;
            }
        }

        var name = rest[..end].Trim();
        return name.Length == 0 ? null : name;
    }
}
