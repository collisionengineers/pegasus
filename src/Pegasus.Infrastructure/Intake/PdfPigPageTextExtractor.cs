using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Reports;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// Page text of a PDF for an MCP client, read with the same PdfPig extractor
/// the intake reader uses, within a character budget. Claude's hosted
/// connector cannot take a PDF as binary content, so its text is what reaches
/// the model; a page with too little readable text is marked for the adapter's
/// scanned-page image path and keeps its text line when it cannot be drawn.
/// </summary>
internal sealed class PdfPigPageTextExtractor : IExtractPdfPageText
{
    /// <summary>The intake reader's readable-text floor for a text page.</summary>
    private const int MinimumReadableCharacters = 80;

    public Task<PdfTextExtraction?> ExtractAsync(
        ReadOnlyMemory<byte> content,
        int maximumCharacters,
        CancellationToken cancellationToken,
        Func<string, bool>? stopAfterPage = null,
        int fromPage = 1)
    {
        if (content.IsEmpty || maximumCharacters <= 0)
        {
            return Task.FromResult<PdfTextExtraction?>(null);
        }

        try
        {
            using var document = PdfDocument.Open(content);
            var pages = new List<PdfPageText>();
            var remaining = maximumCharacters;
            for (var number = fromPage; number <= document.NumberOfPages && remaining > 0; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = document.GetPage(number);
                var text = ContentOrderTextExtractor.GetText(page) ?? string.Empty;
                var needsOcr = !HasReadableCharacters(text);
                var truncated = text.Length > remaining;
                if (truncated)
                {
                    text = text[..remaining];
                }
                remaining -= text.Length;
                pages.Add(new PdfPageText(number, text, needsOcr, truncated));
                if (stopAfterPage?.Invoke(text) == true)
                {
                    break;
                }
            }

            return Task.FromResult<PdfTextExtraction?>(
                new PdfTextExtraction(document.NumberOfPages, pages));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Task.FromResult<PdfTextExtraction?>(null);
        }
    }

    public Task<ReadOnlyMemory<byte>?> RenderPageAsync(
        ReadOnlyMemory<byte> content,
        int pageNumber,
        int longestEdge,
        CancellationToken cancellationToken)
    {
        if (content.IsEmpty || pageNumber < 1 || longestEdge < 1)
        {
            return Task.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = PdfDocument.Open(content);
            if (pageNumber > document.NumberOfPages)
            {
                return Task.FromResult<ReadOnlyMemory<byte>?>(null);
            }

            var page = document.GetPage(pageNumber);
            var longestSide = Math.Max(page.Width, page.Height);
            if (longestSide <= 0)
            {
                return Task.FromResult<ReadOnlyMemory<byte>?>(null);
            }

            var scale = Math.Min(1d, longestEdge / longestSide);
            var width = Math.Max(1, (int)Math.Round(page.Width * scale));
            var height = Math.Max(1, (int)Math.Round(page.Height * scale));
            var jpeg = PdfPageRasteriser.RenderJpeg(
                content,
                pageNumber - 1,
                width,
                height,
                ReportPhotoPreparation.PhotoJpegQuality);
            cancellationToken.ThrowIfCancellationRequested();
            // The cast matters: a bare null here converts to an empty ReadOnlyMemory (through its
            // conversion from an array), which would read as a drawn page with no bytes.
            return Task.FromResult(
                jpeg is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(jpeg));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Task.FromResult<ReadOnlyMemory<byte>?>(null);
        }
    }

    /// <summary>
    /// Whether the page text holds the readable-text floor, counted by a plain
    /// loop that stops at the floor: no enumerator and no delegate per character.
    /// </summary>
    private static bool HasReadableCharacters(string text)
    {
        var readable = 0;
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character) && ++readable >= MinimumReadableCharacters)
            {
                return true;
            }
        }

        return false;
    }
}
