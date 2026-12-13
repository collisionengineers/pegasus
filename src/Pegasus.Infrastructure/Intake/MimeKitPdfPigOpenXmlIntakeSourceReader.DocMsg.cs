using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Intake.DocumentExtraction;
using Pegasus.Infrastructure.Intake.DocumentExtraction.Msg;
using Pegasus.Infrastructure.Intake.DocumentExtraction.Word;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// The legacy Word (<c>.doc</c>) and Outlook item (<c>.msg</c>) branches of the
/// intake reader, backed by the CollisionDocNet-derived compound-file readers
/// integrated here. Extraction is passive: no macro, OLE, script, or
/// external content is ever opened, and an unreadable container falls back to
/// the retained-for-review outcome instead of failing intake.
/// </summary>
public sealed partial class MimeKitPdfPigOpenXmlIntakeSourceReader
{
    private static readonly XNamespace OdfManifestNs = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
    private static readonly XNamespace OdfOfficeNs = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static readonly XNamespace OdfStyleNs = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
    private static readonly XNamespace OdfTableNs = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static readonly XNamespace OdfTextNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace OdfDrawNs = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace OdfXLinkNs = "http://www.w3.org/1999/xlink";

    private static readonly XmlReaderSettings OdfXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaximumDocxXmlPartBytes,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    private static ReadOnlySpan<byte> OdfTextMimetypeBytes => "application/vnd.oasis.opendocument.text"u8;

    private static ReadOutcome ReadDoc(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        CancellationToken cancellationToken)
    {
        if (bytes.Span.StartsWith("{\\rtf"u8))
        {
            return ReadRtfDoc(bytes, sourceLabel, result, cancellationToken);
        }

        if (bytes.Span.StartsWith("PK\x03\x04"u8) && IsOpenDocumentTextZip(bytes))
        {
            return ReadOdfDoc(bytes, sourceLabel, result, isRoot: false, fromLegacyDoc: true, cancellationToken);
        }

        WordBinaryExtractionResult parsed;
        try
        {
            parsed = WordBinaryExtractor.Extract(bytes, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return AddUnreadableContainerFallback(
                "unreadable-doc-file",
                $"{sourceLabel} could not be read as a legacy Word document and is retained for review.",
                result);
        }

        switch (parsed.Outcome)
        {
            case WordBinaryOutcome.Cancelled:
                throw new OperationCanceledException(cancellationToken);
            case WordBinaryOutcome.Complete:
            case WordBinaryOutcome.Partial:
                break;
            case WordBinaryOutcome.Encrypted:
                return AddUnreadableContainerFallback(
                    "encrypted-doc-file",
                    $"{sourceLabel} is an encrypted Word document; it was not decrypted and is retained for review.",
                    result);
            case WordBinaryOutcome.ResourceLimitExceeded:
                return AddUnreadableContainerFallback(
                    "intake_limit_exceeded",
                    $"{sourceLabel} exceeds the safe legacy Word processing limits.",
                    result,
                    markIncomplete: true);
            default:
                return AddUnreadableContainerFallback(
                    "unreadable-doc-file",
                    $"{sourceLabel} could not be read as a legacy Word document and is retained for review.",
                    result);
        }

        foreach (WordStory story in parsed.Stories)
        {
            var storyText = story.Text;
            if (string.IsNullOrWhiteSpace(storyText))
            {
                continue;
            }

            if (story.Kind == WordStoryKind.Main)
            {
                result.Content.Add(new(IntakeEvidenceSource.DocumentContent, sourceLabel, storyText));
                AddWordBinaryTableCells(story.TableCells, sourceLabel, result);
                continue;
            }

            // A header, footer, footnote, text box or annotation IS decoded, and
            // it is a different thing from the body. Merged into it, a running
            // letterhead address reads as the body's address - which is how a
            // supplier comes to be recorded as the instructing party - so each
            // secondary story is its own fragment, named for the story it is.
            var role = SecondaryStoryRole(story.Kind);
            result.Content.Add(new(
                IntakeEvidenceSource.DocumentContent,
                $"{sourceLabel}, {role}",
                storyText,
                new(
                    IntakeLocatorKind.Region,
                    Region: role,
                    DocumentRole: $"word-{story.Kind.ToString().ToLowerInvariant()}-story")));
        }

        result.Issues.Add(new(
            "doc-engine",
            $"{sourceLabel} legacy Word text was read; embedded objects and macros were not opened.",
            IntakeEvidenceSource.DocumentContent));
        if (parsed.Outcome == WordBinaryOutcome.Partial)
        {
            result.IsIncomplete = true;
            result.Issues.Add(new(
                "doc-partial-extraction",
                $"{sourceLabel} contains legacy Word structures outside the supported text extraction, so some content may be missing.",
                IntakeEvidenceSource.DocumentContent));
        }

        return ReadOutcome.Readable;
    }

    private static bool IsOpenDocumentTextZip(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var stream = DocumentContentCachePublisherExtensions.StreamOf(bytes);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            return HasOpenDocumentTextMimetype(archive);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static bool HasOpenDocumentTextMimetype(ZipArchive archive)
    {
        if (archive.Entries.Count == 0)
        {
            return false;
        }

        var first = archive.Entries[0];
        if (!string.Equals(first.FullName, "mimetype", StringComparison.Ordinal)
            || first.Length is <= 0 or > 256)
        {
            return false;
        }

        using var entryStream = first.Open();
        var buffer = new byte[257];
        var totalRead = 0;
        int read;
        while ((read = entryStream.Read(buffer, totalRead, buffer.Length - totalRead)) > 0)
        {
            totalRead += read;
            if (totalRead > 256)
            {
                return false;
            }
        }

        return buffer.AsSpan(0, totalRead).SequenceEqual(OdfTextMimetypeBytes);
    }

    private static ReadOutcome ReadOdfDoc(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        bool isRoot,
        bool fromLegacyDoc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var stream = DocumentContentCachePublisherExtensions.StreamOf(bytes);
            ValidateDocxPackage(stream);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (!HasOpenDocumentTextMimetype(archive))
            {
                throw new InvalidDataException("The ZIP package is not an OpenDocument Text document.");
            }

            var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                if (NormalizeOdfEntryPath(entry.FullName, out var normalizedPath))
                {
                    entriesByPath.TryAdd(normalizedPath, entry);
                }
            }

            if (!entriesByPath.TryGetValue("content.xml", out var contentEntry))
            {
                throw new InvalidDataException("The OpenDocument package does not contain content.xml.");
            }

            var manifestTypes = ReadOdfManifestMediaTypes(entriesByPath);
            var contentDoc = LoadOdfXml(contentEntry);
            var textRoot = contentDoc.Root?
                .Element(OdfOfficeNs + "body")?
                .Element(OdfOfficeNs + "text")
                ?? throw new InvalidDataException("The OpenDocument content.xml does not contain an office:text body.");

            var contentRoots = new List<XElement> { textRoot };
            var placements = new List<(string NormalizedPath, bool InHeaderOrFooter)>();
            CollectOdfImagePlacements(contentDoc, inHeaderOrFooter: false, placements);
            if (entriesByPath.TryGetValue("styles.xml", out var stylesEntry))
            {
                var stylesDoc = LoadOdfXml(stylesEntry);
                CollectOdfHeaderFooterRoots(stylesDoc, contentRoots);
                CollectOdfImagePlacements(stylesDoc, inHeaderOrFooter: true, placements);
            }

            var documentText = ExtractOdfText(contentRoots);
            if (!string.IsNullOrWhiteSpace(documentText))
            {
                result.Content.Add(new(IntakeEvidenceSource.DocumentContent, sourceLabel, SanitizeText(documentText)));
            }

            AddOdfTableCells(contentRoots, sourceLabel, result);

            long totalImageBytes = 0;
            var imageContentByEntry = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
            var seenPlacements = new HashSet<(string Path, bool InHeaderOrFooter)>();
            var placementNumber = 0;
            foreach (var (normalizedPath, inHeaderOrFooter) in placements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entriesByPath.TryGetValue(normalizedPath, out var mediaEntry))
                {
                    continue;
                }

                if (!seenPlacements.Add((normalizedPath, inHeaderOrFooter)))
                {
                    continue;
                }

                if (!imageContentByEntry.TryGetValue(normalizedPath, out var content))
                {
                    var remaining = MaximumDocxImageBytes - totalImageBytes;
                    if (mediaEntry.Length > remaining)
                    {
                        throw new DocxLimitExceededException();
                    }

                    content = ReadBoundedZipEntry(mediaEntry, remaining);
                    totalImageBytes += content.Length;
                    if (totalImageBytes > MaximumDocxImageBytes)
                    {
                        throw new DocxLimitExceededException();
                    }

                    imageContentByEntry.Add(normalizedPath, content);
                }

                var fileName = Path.GetFileName(mediaEntry.FullName);
                var mediaType = ResolveOdfImageMediaType(normalizedPath, manifestTypes);
                placementNumber++;
                result.Assets.Add(new(
                    $"{sourceLabel}, embedded image {placementNumber}",
                    string.IsNullOrWhiteSpace(fileName) ? $"embedded-image-{placementNumber}" : fileName,
                    mediaType,
                    content,
                    IntakeAssetKind.EmbeddedImage,
                    IntakeAssetDisposition.Embedded,
                    InHeaderOrFooter: inHeaderOrFooter));
            }

            result.Issues.Add(new(
                "doc-odf-engine",
                $"{sourceLabel} OpenDocument text and internal images were read; external links were not opened.",
                IntakeEvidenceSource.DocumentContent));
            return ReadOutcome.Readable;
        }
        catch (Exception exception) when (exception is DocxLimitExceededException or DecodedLimitExceededException)
        {
            if (isRoot && !fromLegacyDoc)
            {
                result.FailureCode = "intake_limit_exceeded";
                result.FailureReason = "The file is larger or more deeply nested than the processing limit allows.";
                return ReadOutcome.Unsupported;
            }

            return AddUnreadableContainerFallback(
                "intake_limit_exceeded",
                fromLegacyDoc
                    ? $"{sourceLabel} exceeds the safe legacy Word processing limits."
                    : "The file is larger or more deeply nested than the processing limit allows.",
                result,
                markIncomplete: true);
        }
        catch (Exception exception) when (
            exception is InvalidDataException
                or XmlException
                or NotSupportedException
                or IOException)
        {
            if (isRoot && !fromLegacyDoc)
            {
                result.FailureCode = "source_read_failure";
                result.FailureReason = $"{sourceLabel} is corrupt or otherwise unreadable.";
                return ReadOutcome.Unsupported;
            }

            return AddUnreadableContainerFallback(
                fromLegacyDoc ? "unreadable-doc-file" : "unreadable-odf-file",
                fromLegacyDoc
                    ? $"{sourceLabel} could not be read as a legacy Word document and is retained for review."
                    : $"{sourceLabel} is corrupt or otherwise unreadable.",
                result);
        }
    }

    private static Dictionary<string, string> ReadOdfManifestMediaTypes(
        Dictionary<string, ZipArchiveEntry> entriesByPath)
    {
        var mediaTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!entriesByPath.TryGetValue("META-INF/manifest.xml", out var manifestEntry))
        {
            return mediaTypes;
        }

        var manifest = LoadOdfXml(manifestEntry);
        foreach (var fileEntry in manifest.Descendants(OdfManifestNs + "file-entry"))
        {
            var fullPath = fileEntry.Attribute(OdfManifestNs + "full-path")?.Value;
            var mediaType = fileEntry.Attribute(OdfManifestNs + "media-type")?.Value;
            if (!string.IsNullOrWhiteSpace(fullPath)
                && !string.IsNullOrWhiteSpace(mediaType)
                && NormalizeOdfEntryPath(fullPath, out var normalized))
            {
                mediaTypes[normalized] = mediaType.Trim();
            }
        }

        return mediaTypes;
    }

    private static XDocument LoadOdfXml(ZipArchiveEntry entry)
    {
        var bytes = ReadBoundedZipEntry(entry, MaximumDocxXmlPartBytes);
        using var stream = DocumentContentCachePublisherExtensions.StreamOf(bytes);
        using var reader = XmlReader.Create(stream, OdfXmlSettings);
        return XDocument.Load(reader);
    }

    private static ReadOnlyMemory<byte> ReadBoundedZipEntry(ZipArchiveEntry entry, long maximumBytes)
    {
        if (entry.Length > maximumBytes)
        {
            throw new DocxLimitExceededException();
        }

        int? capacity = entry.Length >= 0 && entry.Length <= int.MaxValue ? (int)entry.Length : null;
        using var buffer = new BoundedMemoryStream(capacity ?? 0, maximumBytes);
        using var entryStream = entry.Open();
        entryStream.CopyTo(buffer);
        return ContentOf(buffer, capacity);
    }

    private static void CollectOdfHeaderFooterRoots(XDocument stylesDoc, List<XElement> contentRoots)
    {
        var masterStyles = stylesDoc.Root?.Element(OdfOfficeNs + "master-styles");
        if (masterStyles is null)
        {
            return;
        }

        foreach (var masterPage in masterStyles.Elements(OdfStyleNs + "master-page"))
        {
            foreach (var child in masterPage.Elements())
            {
                if (IsOdfHeaderOrFooter(child.Name))
                {
                    contentRoots.Add(child);
                }
            }
        }
    }

    private static bool IsOdfHeaderOrFooter(XName name) =>
        name == OdfStyleNs + "header"
        || name == OdfStyleNs + "header-left"
        || name == OdfStyleNs + "header-first"
        || name == OdfStyleNs + "footer"
        || name == OdfStyleNs + "footer-left"
        || name == OdfStyleNs + "footer-first";

    private static string ExtractOdfText(IReadOnlyList<XElement> contentRoots)
    {
        var paragraphs = new List<string>();
        var line = new StringBuilder();
        foreach (var root in contentRoots)
        {
            AppendOdfParagraphs(root, paragraphs, line);
        }

        return string.Join(Environment.NewLine, paragraphs);
    }

    private static string ExtractOdfParagraphs(XElement root)
    {
        var paragraphs = new List<string>();
        var line = new StringBuilder();
        AppendOdfParagraphs(root, paragraphs, line);
        return string.Join(Environment.NewLine, paragraphs);
    }

    private static void AppendOdfParagraphs(XElement root, List<string> paragraphs, StringBuilder line)
    {
        foreach (var element in root.Descendants())
        {
            if (element.Name != OdfTextNs + "p" && element.Name != OdfTextNs + "h")
            {
                continue;
            }

            line.Clear();
            AppendOdfInlineText(element, line);
            var text = line.ToString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                paragraphs.Add(text);
            }
        }
    }

    private static void AddOdfTableCells(
        IReadOnlyList<XElement> contentRoots,
        string sourceLabel,
        ReadAccumulator result)
    {
        var tableNumber = 0;
        var cellCount = 0;
        foreach (var contentRoot in contentRoots)
        {
            foreach (var table in contentRoot.Descendants(OdfTableNs + "table")
                .Where(table => !table.Ancestors(OdfTableNs + "table").Any()))
            {
                tableNumber++;
                var rowNumber = 0;
                foreach (var row in EnumerateOdfTableRows(table))
                {
                    rowNumber++;
                    var columnNumber = 0;
                    foreach (var cell in row.Elements())
                    {
                        if (cell.Name == OdfTableNs + "covered-table-cell")
                        {
                            columnNumber += ReadOdfRepeatCount(cell, "number-columns-repeated");
                            continue;
                        }

                        if (cell.Name != OdfTableNs + "table-cell")
                        {
                            continue;
                        }

                        var repeat = ReadOdfRepeatCount(cell, "number-columns-repeated");
                        var cellText = SanitizeText(ExtractOdfParagraphs(cell));
                        if (string.IsNullOrWhiteSpace(cellText))
                        {
                            if (!TryAddDocumentTableCell(
                                    result,
                                    sourceLabel,
                                    tableNumber,
                                    rowNumber,
                                    columnNumber + 1,
                                    string.Empty,
                                    ref cellCount))
                            {
                                return;
                            }

                            columnNumber += repeat;
                            continue;
                        }

                        for (var copy = 0; copy < repeat; copy++)
                        {
                            columnNumber++;
                            if (!TryAddDocumentTableCell(
                                    result,
                                    sourceLabel,
                                    tableNumber,
                                    rowNumber,
                                    columnNumber,
                                    cellText,
                                    ref cellCount))
                            {
                                return;
                            }
                        }
                    }
                }
            }
        }
    }

    private static IEnumerable<XElement> EnumerateOdfTableRows(XElement container)
    {
        foreach (var child in container.Elements())
        {
            if (child.Name == OdfTableNs + "table-row")
            {
                yield return child;
            }
            else if (child.Name == OdfTableNs + "table-header-rows"
                || child.Name == OdfTableNs + "table-rows"
                || child.Name == OdfTableNs + "table-row-group")
            {
                foreach (var row in EnumerateOdfTableRows(child))
                {
                    yield return row;
                }
            }
        }
    }

    private static int ReadOdfRepeatCount(XElement element, string localName)
    {
        var value = element.Attribute(OdfTableNs + localName)?.Value;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 1, 1024)
            : 1;
    }

    private static void AppendOdfInlineText(XElement element, StringBuilder builder)
    {
        foreach (var node in element.Nodes())
        {
            if (node is XText textNode)
            {
                builder.Append(textNode.Value);
            }
            else if (node is XElement child)
            {
                if (child.Name == OdfTextNs + "p" || child.Name == OdfTextNs + "h")
                {
                    continue;
                }

                if (child.Name == OdfTextNs + "s")
                {
                    var countAttr = child.Attribute(OdfTextNs + "c")?.Value;
                    var count = int.TryParse(countAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        ? Math.Clamp(parsed, 1, 1024)
                        : 1;
                    builder.Append(' ', count);
                }
                else if (child.Name == OdfTextNs + "tab")
                {
                    builder.Append('\t');
                }
                else if (child.Name == OdfTextNs + "line-break")
                {
                    builder.Append('\n');
                }
                else
                {
                    AppendOdfInlineText(child, builder);
                }
            }
        }
    }

    private static void CollectOdfImagePlacements(
        XDocument document,
        bool inHeaderOrFooter,
        List<(string NormalizedPath, bool InHeaderOrFooter)> placements)
    {
        foreach (var image in document.Descendants(OdfDrawNs + "image"))
        {
            var href = image.Attribute(OdfXLinkNs + "href")?.Value;
            if (!string.IsNullOrWhiteSpace(href) && NormalizeOdfEntryPath(href, out var normalized))
            {
                placements.Add((normalized, inHeaderOrFooter));
            }
        }
    }

    private static bool NormalizeOdfEntryPath(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        var trimmed = rawPath.Trim();
        if (trimmed.Length == 0
            || trimmed.Contains(':', StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(trimmed);
        }
        catch (UriFormatException)
        {
            return false;
        }

        var slashed = unescaped.Replace('\\', '/');
        var parts = slashed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                return false;
            }

            clean.Add(part);
        }

        if (clean.Count == 0)
        {
            return false;
        }

        normalized = string.Join('/', clean);
        return true;
    }

    private static string ResolveOdfImageMediaType(
        string normalizedPath,
        Dictionary<string, string> manifestTypes)
    {
        if (manifestTypes.TryGetValue(normalizedPath, out var declared)
            && !string.IsNullOrWhiteSpace(declared))
        {
            return declared;
        }

        if (IntakeUploadFilePolicy.MediaTypeFor(normalizedPath) is { } known)
        {
            return known;
        }

        return Path.GetExtension(normalizedPath).ToLowerInvariant() switch
        {
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".tif" or ".tiff" => "image/tiff",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
    }

    private static string SecondaryStoryRole(WordStoryKind kind) => kind switch
    {
        WordStoryKind.Footnote => "footnote text",
        WordStoryKind.Header => "header and footer text",
        WordStoryKind.Macro => "macro story text",
        WordStoryKind.Annotation => "annotation text",
        WordStoryKind.Endnote => "endnote text",
        WordStoryKind.Textbox => "text box text",
        WordStoryKind.HeaderTextbox => "header text box text",
        _ => "secondary story text",
    };

    /// <summary>
    /// The cells of a legacy Word table, beside the flattened text rather than
    /// instead of it - the same addition the RTF branch makes. A paired
    /// label/value layout only keeps its party if the value stays attached to
    /// the column it was printed in; flattened neighbouring text cannot say
    /// which column a value came from.
    /// </summary>
    private static void AddWordBinaryTableCells(
        ImmutableArray<WordTableCell> cells,
        string sourceLabel,
        ReadAccumulator result)
    {
        foreach (WordTableCell cell in cells)
        {
            result.Content.Add(new(
                IntakeEvidenceSource.DocumentContent,
                $"{sourceLabel}, table {cell.Table} row {cell.Row} column {cell.Column}",
                cell.Text,
                IntakeSourceLocator.ForCell(cell.Table, cell.Row, cell.Column)));
        }
    }

    private static ReadOutcome ReadRtfDoc(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        CancellationToken cancellationToken)
    {
        var issues = new List<MsgIssue>();
        string text;
        try
        {
            text = PassiveRtfText.Extract(
                bytes.Span, issues, preserveTableControls: true, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return AddUnreadableContainerFallback(
                "unreadable-doc-file",
                $"{sourceLabel} could not be read as an RTF Word document and is retained for review.",
                result);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return AddUnreadableContainerFallback(
                "unreadable-doc-file",
                $"{sourceLabel} contains no readable RTF document text and is retained for review.",
                result);
        }

        var readableText = text
            .Replace(PassiveRtfText.TableRowStart.ToString(), string.Empty, StringComparison.Ordinal)
            .Replace(PassiveRtfText.TableCellBoundary, '\t')
            .Replace(PassiveRtfText.TableRowEnd.ToString(), Environment.NewLine, StringComparison.Ordinal);
        result.Content.Add(new(IntakeEvidenceSource.DocumentContent, sourceLabel, readableText));
        AddRtfTableCells(text, sourceLabel, result);
        result.Issues.Add(new(
            "doc-rtf-engine",
            $"{sourceLabel} RTF text was read passively; embedded objects and scripts were not opened.",
            IntakeEvidenceSource.DocumentContent));
        if (issues.Any(issue => string.Equals(
                issue.Code, "MSG_RTF_RESERVED_STRUCTURE_TEXT", StringComparison.Ordinal)))
        {
            result.IsIncomplete = true;
            result.Issues.Add(new(
                "doc-rtf-reserved-structure-text",
                $"{sourceLabel} contains textual values reserved for RTF structure parsing and requires review.",
                IntakeEvidenceSource.DocumentContent));
        }
        if (issues.Any(issue => string.Equals(issue.Code, "MSG_RTF_GROUP_INVALID", StringComparison.Ordinal)))
        {
            result.IsIncomplete = true;
            result.Issues.Add(new(
                "doc-rtf-partial-extraction",
                $"{sourceLabel} contains malformed or skipped RTF structures, so some content may be missing.",
                IntakeEvidenceSource.DocumentContent));
        }

        return ReadOutcome.Readable;
    }

    private static void AddRtfTableCells(string text, string sourceLabel, ReadAccumulator result)
    {
        var row = 0;
        var cursor = 0;
        while (cursor < text.Length)
        {
            var start = text.IndexOf(PassiveRtfText.TableRowStart, cursor);
            if (start < 0)
                break;
            var end = text.IndexOf(PassiveRtfText.TableRowEnd, start + 1);
            if (end < 0)
                break;
            cursor = end + 1;
            var encodedRow = text[(start + 1)..end];
            if (!encodedRow.Contains(PassiveRtfText.TableCellBoundary))
                continue;
            row++;
            var cells = encodedRow.Split(PassiveRtfText.TableCellBoundary);
            for (var column = 0; column < cells.Length; column++)
            {
                var value = cells[column].Trim();
                if (value.Length == 0)
                    continue;
                result.Content.Add(new(
                    IntakeEvidenceSource.DocumentContent,
                    $"{sourceLabel}, table 1 row {row} column {column + 1}",
                    value,
                    IntakeSourceLocator.ForCell(1, row, column + 1)));
            }
        }
    }

    private static async Task<ReadOutcome> ReadMsgAsync(
        ReadOnlyMemory<byte> bytes,
        string sourceLabel,
        ReadAccumulator result,
        IntakeSenderIdentityKind? senderIdentityKind,
        CancellationToken cancellationToken)
    {
        MsgDocument parsed;
        try
        {
            parsed = MsgReader.Read(bytes, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return AddUnreadableContainerFallback(
                "unreadable-msg-file",
                $"{sourceLabel} could not be read as an Outlook message and is retained for review.",
                result);
        }

        switch (parsed.Outcome)
        {
            case MsgReadOutcome.Cancelled:
                throw new OperationCanceledException(cancellationToken);
            case MsgReadOutcome.Complete:
            case MsgReadOutcome.Partial:
                break;
            case MsgReadOutcome.Encrypted:
                return AddUnreadableContainerFallback(
                    "protected-msg-file",
                    $"{sourceLabel} is a protected message; it was not decrypted and is retained for review.",
                    result);
            case MsgReadOutcome.ResourceLimitExceeded:
                return AddUnreadableContainerFallback(
                    "intake_limit_exceeded",
                    $"{sourceLabel} exceeds the safe Outlook message processing limits.",
                    result,
                    markIncomplete: true);
            default:
                return AddUnreadableContainerFallback(
                    "unreadable-msg-file",
                    $"{sourceLabel} could not be read as an Outlook message and is retained for review.",
                    result);
        }

        await MapMsgDocumentAsync(parsed, sourceLabel, result, senderIdentityKind, 0, cancellationToken);
        result.Issues.Add(new(
            "msg-engine",
            $"{sourceLabel} message text and attachments were read; embedded objects were not opened.",
            IntakeEvidenceSource.EmailBody));
        return ReadOutcome.Readable;
    }

    private static async Task MapMsgDocumentAsync(
        MsgDocument message,
        string sourceLabel,
        ReadAccumulator result,
        IntakeSenderIdentityKind? senderIdentityKind,
        int nestedDepth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (senderIdentityKind is { } identityKind)
        {
            if (message.Projection.Fields.TryGetValue("senderAddress", out var senderAddress)
                && !string.IsNullOrWhiteSpace(senderAddress))
            {
                var sanitizedSenderAddress = SanitizeText(senderAddress);
                if (TryGetMailboxDomain(sanitizedSenderAddress, out _))
                {
                    AddSenderTransportEvidence(sanitizedSenderAddress, identityKind, sourceLabel, result);
                }
            }

            if (identityKind == IntakeSenderIdentityKind.Transport
                && message.Projection.Fields.TryGetValue("subject", out var subject)
                && !string.IsNullOrWhiteSpace(subject))
            {
                result.Transport.Add(new(
                    IntakeEvidenceSource.Subject,
                    SanitizeText(subject),
                    SourceLabel: sourceLabel));
            }
        }

        if (!string.IsNullOrWhiteSpace(message.Bodies.CanonicalText))
        {
            AddMessageBodyFragments(
                SanitizeText(message.Bodies.CanonicalText),
                sourceLabel,
                result);
        }

        var limits = result.MimeLimits ??= new MimeLimitState();
        var allowAttachedOriginal = senderIdentityKind == IntakeSenderIdentityKind.Transport;
        foreach (var attachment in message.Attachments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attachment.EmbeddedMessage is not null)
            {
                if (nestedDepth >= MaximumNestedEmailDepth)
                {
                    limits.AddExceededIssueOnce(result, "The message nesting depth exceeds 8; deeper attached messages were not opened.");
                    continue;
                }

                var nestedLabel = $"{sourceLabel}, attached message {++limits.NestedMessageCount}";
                await MapMsgDocumentAsync(
                    attachment.EmbeddedMessage,
                    nestedLabel,
                    result,
                    allowAttachedOriginal && nestedDepth == 0
                        ? IntakeSenderIdentityKind.AttachedOriginal
                        : null,
                    nestedDepth + 1,
                    cancellationToken);
                continue;
            }

            if (attachment.Content.IsDefaultOrEmpty)
            {
                result.Issues.Add(new(
                    "msg-attachment-not-materialised",
                    $"{sourceLabel} contains an attachment that is only a reference or embedded object, so it stays with the retained original for review.",
                    IntakeEvidenceSource.FileName));
                continue;
            }

            var fileName = SanitizeText(
                attachment.FileName
                ?? attachment.DisplayName
                ?? $"attachment-{attachment.SourceOrder.ToString(CultureInfo.InvariantCulture)}");
            var mediaType = attachment.MediaType ?? "application/octet-stream";
            var format = DetectFormat(fileName, mediaType);
            if (format == SourceFormat.Unsupported)
            {
                NamePassedOver(result, PassedOverAttachments.FileTypeNotRead(fileName));
                continue;
            }

            // The attachment's own bytes: nothing writes to an asset payload.
            // The Outlook reader has materialised them under its own whole-
            // message bound, so the length here is the file's exact one.
            var payload = attachment.Content.AsMemory();
            if (IsKeptWhole(format) && payload.Length > MaximumKeptFileBytes)
            {
                NamePassedOver(result, OverCapLine(format, fileName));
                continue;
            }

            var isInlineImage = format == SourceFormat.Image
                && (attachment.IsInline || !string.IsNullOrWhiteSpace(attachment.ContentId));
            var attachmentNumber = ++limits.AttachmentCount;
            var attachmentLabel = $"{sourceLabel}, attachment {attachmentNumber}: {fileName}";

            try
            {
                await ReadKeptAttachmentAsync(
                    payload,
                    fileName,
                    mediaType,
                    attachmentLabel,
                    format,
                    isInlineImage,
                    allowAttachedOriginal && nestedDepth == 0
                        ? IntakeSenderIdentityKind.AttachedOriginal
                        : null,
                    result,
                    limits,
                    cancellationToken);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                result.IsIncomplete = true;
                result.Issues.Add(new(
                    "attachment-processing-failure",
                    $"{attachmentLabel} could not be completely processed and requires manual sorting.",
                    IntakeEvidenceSource.FileName));
            }
        }
    }

    private static ReadOutcome AddUnreadableContainerFallback(
        string code,
        string reason,
        ReadAccumulator result,
        bool markIncomplete = false)
    {
        if (markIncomplete)
        {
            result.IsIncomplete = true;
        }

        result.Issues.Add(new(code, reason, IntakeEvidenceSource.DocumentContent));
        return ReadOutcome.Readable;
    }

    private static string SanitizeText(string value) =>
        TextSanitation.ReplaceLoneSurrogates(value, out _);
}
