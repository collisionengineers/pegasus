namespace Pegasus.Core.Intake;

/// <summary>
/// The document a reading was read from: one of the receipt's own assets. The
/// Mileage source list names a figure by its document's file name (operator,
/// 7 December 2026), and a figure read twice from one document is one line.
/// </summary>
/// <remarks>
/// The reader labels a reading's fragment with its document's label, then
/// where in the document (<c>, page 2</c>, <c>, table 1 row 3 column 2</c>).
/// Every attached file's asset records that same document label, and the
/// uploaded source's fragments are labelled <c>uploaded {file}</c> after the
/// source asset's file name. So the document is the asset whose label the
/// reading's label begins with, the longest when a message nests another, and
/// its name is the asset's own: a file name containing ", page " or
/// ", attachment " is never cut at it.
/// </remarks>
public static class IntakeSourceLabels
{
    private const string UploadedPrefix = "uploaded ";

    /// <summary>
    /// The asset a reading was read from, or null when it came from no file
    /// (the e-mail's body or subject, its sender, a Principal's declaration, a
    /// person) or its label names none of the receipt's assets.
    /// </summary>
    public static IntakeAssetRecord? DocumentOf(
        IReadOnlyList<IntakeAssetRecord> assets,
        IntakeEvidenceSource source,
        string? label)
    {
        ArgumentNullException.ThrowIfNull(assets);
        if (string.IsNullOrWhiteSpace(label)
            || source is not (IntakeEvidenceSource.PdfContent or IntakeEvidenceSource.DocumentContent
                or IntakeEvidenceSource.ImageContent or IntakeEvidenceSource.FileName))
        {
            return null;
        }

        IntakeAssetRecord? document = null;
        var longest = 0;
        foreach (var asset in assets)
        {
            // A picture cut out of a page belongs to the page's document. The
            // uploaded source's label is made from its file name as the
            // reader makes it.
            if (asset.Kind == IntakeAssetKind.EmbeddedImage)
            {
                continue;
            }

            var documentLabel = asset.Kind == IntakeAssetKind.Source
                ? UploadedPrefix + Path.GetFileName(asset.FileName)
                : asset.SourceLabel;
            if (documentLabel.Length > longest
                && label.StartsWith(documentLabel, StringComparison.Ordinal)
                && (label.Length == documentLabel.Length
                    || label.AsSpan(documentLabel.Length).StartsWith(", ", StringComparison.Ordinal)))
            {
                document = asset;
                longest = documentLabel.Length;
            }
        }

        return document;
    }

    /// <summary>The file name of the document a reading was read from, as its asset records it, or null.</summary>
    public static string? FileName(
        IReadOnlyList<IntakeAssetRecord> assets,
        IntakeEvidenceSource source,
        string? label) =>
        DocumentOf(assets, source, label)?.FileName;
}
